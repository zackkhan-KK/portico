// Reads the ZIP end-of-central-directory record (EOCD) and nothing else, so the number of entries a file DECLARES is known
// before System.IO.Compression is asked to open it. Opening a ZipArchive reads the whole central directory into memory;
// a crafted file with hundreds of thousands of entries makes that expensive, and a count check made AFTER opening is too late.
//
// Everything here is defensive: no exception for any input, and "not a zip I can vouch for" is a false return.
using System.Buffers.Binary;

namespace Portico.Api.Features.Public.Attachments;

public static class ZipCentralDirectory
{
    private const int EocdMinSize = 22;
    private const uint EocdSignature = 0x06054B50;
    private const int MaxComment = 65535;

    /// <summary>
    /// True when the bytes end in a plausible EOCD whose central directory lies inside the data. The count is what the
    /// record declares (65535 when the archive needs zip64, which this application never accepts).
    /// </summary>
    public static bool TryReadEntryCount(ReadOnlySpan<byte> bytes, out int count) => TryRead(bytes, 0, out count);

    // baseOffset is where `bytes` starts in the whole file, so the directory's absolute offset can be checked against it.
    private static bool TryRead(ReadOnlySpan<byte> bytes, long baseOffset, out int count)
    {
        count = 0;
        if (bytes.Length < EocdMinSize) return false;

        var searchStart = Math.Max(0, bytes.Length - EocdMinSize - MaxComment);
        for (var i = bytes.Length - EocdMinSize; i >= searchStart; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[i..]) != EocdSignature) continue;

            var total = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i + 10)..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i + 12)..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i + 16)..]);
            var comment = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i + 20)..]);

            if (i + EocdMinSize + comment != bytes.Length) continue;                 // the record must END the file
            if ((long)offset + size > baseOffset + i) continue;                      // the directory must lie before the record
            count = total;
            return true;
        }
        return false;
    }

    /// <summary>The same, reading only the tail of a seekable stream (at most 64 KB plus the record). Restores the position.</summary>
    public static bool TryReadEntryCount(Stream s, out int count)
    {
        count = 0;
        if (!s.CanSeek) return false;
        var origin = s.Position;
        try
        {
            var tail = (int)Math.Min(s.Length, EocdMinSize + MaxComment);
            s.Position = s.Length - tail;
            var buffer = new byte[tail];
            var read = 0;
            while (read < tail)
            {
                var n = s.Read(buffer, read, tail - read);
                if (n == 0) return false;
                read += n;
            }
            return TryRead(buffer, s.Length - tail, out count);
        }
        catch (IOException) { return false; }
        finally { s.Position = origin; }
    }
}
