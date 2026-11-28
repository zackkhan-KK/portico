// Looks at a ZIP's central directory BEFORE System.IO.Compression is asked to open it. Opening a ZipArchive reads every central
// directory header into memory; a crafted file with hundreds of thousands of them makes that expensive, and a count checked AFTER opening
// is too late.
//
// The entry count in the end-of-central-directory record (EOCD) is the sender's claim, so it is not trusted: the headers are WALKED here,
// in a bounded loop, and what was walked must equal what was declared. The rules:
//   1. The EOCD is the candidate NEAREST the end of the file (the one the framework's own reader takes). It is never skipped for a
//      friendlier one earlier: if it does not hold, the file is not vouched for.
//   2. It must end the file (its comment length is exact), and the directory it names must END exactly where the record begins (offset + size == record).
//   3. The directory may not be larger than 2000 entries of 1 KB each, so no walk is long.
//   4. Each header must carry the signature 0x02014B50 and advance by 46 + name + extra + comment; the walk stops one past the limit.
//   5. Walked == declared, and the headers must exactly fill the directory.
//   6. (W2.9.1) Each entry is followed to its LOCAL header, which must be there (signature 0x04034B50, before the directory) and whose encrypted flag must be the central one's. The
//      central directory is not the only place a zip says a part is encrypted, and a reader that goes by the local header (a scanner's, an extractor's) must not be able to read a part
//      as plain that this walk read as plain. A mismatch is reported as encrypted; a local header that is not there is a zip not vouched for.
// zip64 is never accepted by this application, and a file that could be READ as zip64 is not vouched for either: the framework's reader switches
// to a zip64 record when any of the end record's disk or count fields is 0xFFFF, or when a zip64 LOCATOR (0x07064B50) sits in the 20 bytes before
// the end record, and then takes the entry count from THAT record, not from the one walked here. So the end record must say one disk (this disk
// and the start disk both 0), the same count on this disk as in total, and there must be no locator signature before it. (Round 4, security 1: a
// 7 MB file with an honest one-entry directory and a locator hidden in its last header's comment opened as 150 000 entries, about 76 MB.)
//
// Everything is defensive: no exception for any input, and "not a zip I can vouch for" is a false return.
using System.Buffers.Binary;

namespace Portico.Api.Features.Public.Attachments;

public static class ZipCentralDirectory
{
    public const int MaxEntries = 2000;
    private const long MaxDirectoryBytes = MaxEntries * 1024L;
    private const int EocdMinSize = 22;
    private const int HeaderFixedSize = 46;
    private const uint EocdSignature = 0x06054B50;
    private const uint HeaderSignature = 0x02014B50;
    private const uint LocalSignature = 0x04034B50;
    private const int LocalFixedSize = 30;
    private const uint Zip64LocatorSignature = 0x07064B50;
    private const int LocatorSize = 20;
    private const int MaxComment = 65535;

    /// <summary>
    /// True when the bytes are a zip whose central directory was walked and matches its end record. <paramref name="count"/> is the number of
    /// headers walked, which is at most <c>MaxEntries + 1</c>: a value above <c>MaxEntries</c> means "more than this application accepts".
    /// </summary>
    public static bool TryReadEntryCount(ReadOnlySpan<byte> bytes, out int count)
    {
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        return TryReadEntryCount(stream, out count);
    }

    /// <summary>The same, for a seekable stream: reads the tail (at most 64 KB plus the record), then the directory (at most 2 MB). Restores the position.</summary>
    public static bool TryReadEntryCount(Stream s, out int count) => TryReadEntryCount(s, out count, out _);

    /// <summary>
    /// The same, and <paramref name="anyEncrypted"/> says whether ANY header walked has general-purpose flag bit 0 set (an encrypted entry: ZipCrypto, or strong encryption, which sets it
    /// too). It is read from the headers this walk already visits, so a refusal on it does not depend on the framework's reader or on a daemon's configuration.
    /// </summary>
    public static bool TryReadEntryCount(Stream s, out int count, out bool anyEncrypted)
    {
        count = 0;
        anyEncrypted = false;
        if (!s.CanSeek) return false;
        var origin = s.Position;
        try
        {
            var length = s.Length;
            if (length < EocdMinSize) return false;

            // Twenty bytes more than the longest possible end record, so the bytes before the nearest one (where a zip64 locator would be) are always in the tail.
            var tailLength = (int)Math.Min(length, EocdMinSize + MaxComment + LocatorSize);
            var tail = new byte[tailLength];
            s.Position = length - tailLength;
            if (!ReadFully(s, tail)) return false;

            // Rule 1: the nearest signature to the end. No other candidate is ever considered.
            var i = -1;
            for (var at = tailLength - EocdMinSize; at >= 0; at--)
                if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at)) == EocdSignature) { i = at; break; }
            if (i < 0) return false;

            var thisDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 4));
            var startDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 6));
            var onThisDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 8));
            var declared = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 10));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 12));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16));
            var comment = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20));
            var recordAt = length - tailLength + i;

            // Rule 2: it ends the file, the directory is before it, and this is not zip64.
            if (i + EocdMinSize + comment != tailLength) return false;
            if (declared == ushort.MaxValue || declared == 0) return false;
            if (thisDisk != 0 || startDisk != 0 || onThisDisk != declared) return false;   // one disk, and the count on it is the count in total
            if (i >= LocatorSize && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i - LocatorSize)) == Zip64LocatorSignature) return false;
            if ((long)offset + size != recordAt) return false;                 // the directory ENDS exactly where the record begins: no hole between them
            // Rule 3: no directory larger than 2000 entries could be.
            if (size > MaxDirectoryBytes || size < HeaderFixedSize) return false;

            var directory = new byte[size];
            s.Position = offset;
            if (!ReadFully(s, directory)) return false;

            // Rules 4 and 5.
            var p = 0;
            var walked = 0;
            var locals = new List<(uint At, bool Encrypted)>();
            while (p < directory.Length && walked <= MaxEntries)
            {
                if (directory.Length - p < HeaderFixedSize) return false;
                if (BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(p)) != HeaderSignature) return false;
                var centralBit = (BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(p + 8)) & 1) != 0;                // general-purpose flag, bit 0: the entry is encrypted
                if (centralBit) anyEncrypted = true;
                locals.Add((BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(p + 42)), centralBit));
                var n = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(p + 28));
                var m = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(p + 30));
                var k = BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(p + 32));
                var next = (long)p + HeaderFixedSize + n + m + k;
                if (next > directory.Length) return false;
                p = (int)next;
                walked++;
            }

            if (walked > MaxEntries)
            {
                // Too many: said so after at most 2001 headers. If the record DECLARED fewer than that, the claim is false (rule 5).
                if (declared <= MaxEntries) return false;
                count = walked;
                return true;
            }
            if (p != directory.Length || walked != declared) return false;

            // Rule 6: every entry's local header is where the directory says, and agrees about encryption. At most MaxEntries reads of 30 bytes.
            var local = new byte[LocalFixedSize];
            foreach (var (at, centralBit) in locals)
            {
                if (at == uint.MaxValue || (long)at + LocalFixedSize > offset) return false;      // zip64's marker, or not before the directory
                s.Position = at;
                if (!ReadFully(s, local)) return false;
                if (BinaryPrimitives.ReadUInt32LittleEndian(local) != LocalSignature) return false;
                var localBit = (BinaryPrimitives.ReadUInt16LittleEndian(local.AsSpan(6)) & 1) != 0;
                if (localBit != centralBit) anyEncrypted = true;                                  // the two disagree: read as encrypted, whichever says so
            }
            count = walked;
            return true;
        }
        catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException or OverflowException)
        {
            count = 0;
            anyEncrypted = false;
            return false;
        }
        finally
        {
            try { s.Position = origin; } catch (Exception) { /* a stream that cannot seek back is not ours to repair */ }
        }
    }

    private static bool ReadFully(Stream s, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = s.Read(buffer, read, buffer.Length - read);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}
