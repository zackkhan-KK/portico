// A tiny, deterministic zip writer with ONE job: to make a zip whose entries are encrypted with the traditional PKWARE cipher (ZipCrypto, general-purpose flag bit 0), without any
// package. It exists for the scanner's archive canary (ScanCanary.EncryptedZip: clamd must call it Heuristics.Encrypted.Zip) and for the tests that need an encrypted Word part. It
// writes STORED entries only (no compression), in the order given, with a fixed timestamp, so the same input is the same bytes every time. It is not a general zip library and nothing
// reads untrusted input with it.
//
// ZipCrypto (APPNOTE 6.1): three 32-bit keys start at 305419896, 591751049 and 878082192 and are updated with each password byte; each entry is preceded by a 12-byte header whose last byte is
// the high byte of the entry's CRC-32 (the "check byte"), and every byte after (header included) is XORed with a key stream byte while the keys absorb the PLAIN byte.
using System.Buffers.Binary;
using System.Text;

namespace Portico.Api.Features.Scanning;

/// <summary>One entry to write: its name, its bytes, and whether to encrypt it.</summary>
public sealed record ZipPart(string Name, byte[] Content, bool Encrypted);

public static class ZipCryptoZip
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint UpdateCrc(uint crc, byte b) => CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);

    /// <summary>CRC-32 of the bytes (the zip's own checksum).</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data) crc = UpdateCrc(crc, b);
        return ~crc;
    }

    private sealed class Keys
    {
        private uint _k0 = 305419896, _k1 = 591751049, _k2 = 878082192;

        public Keys(string password) { foreach (var b in Encoding.ASCII.GetBytes(password)) Update(b); }

        private void Update(byte plain)
        {
            _k0 = UpdateCrc(_k0, plain);
            _k1 = unchecked((_k1 + (_k0 & 0xFF)) * 134775813 + 1);
            _k2 = UpdateCrc(_k2, (byte)(_k1 >> 24));
        }

        public byte Encrypt(byte plain)
        {
            uint temp = (ushort)(_k2 | 2);
            var stream = (byte)((temp * (temp ^ 1)) >> 8);
            Update(plain);
            return (byte)(plain ^ stream);
        }
    }

    /// <summary>The zip: every part stored, those marked Encrypted with ZipCrypto under <paramref name="password"/>. Deterministic.</summary>
    public static byte[] Build(IReadOnlyList<ZipPart> parts, string password = "canary")
    {
        const ushort DosTime = 0, DosDate = 0x0021;                     // 1980-01-01 00:00:00: a fixed timestamp
        using var output = new MemoryStream();
        var central = new List<(ZipPart Part, uint Crc, uint Size, uint Offset)>();

        foreach (var part in parts)
        {
            var name = Encoding.UTF8.GetBytes(part.Name);
            var crc = Crc32(part.Content);
            byte[] body;
            if (part.Encrypted)
            {
                // Twelve header bytes: eleven fixed (deterministic) filler bytes and the check byte, the high byte of the CRC.
                var keys = new Keys(password);
                body = new byte[12 + part.Content.Length];
                for (var i = 0; i < 11; i++) body[i] = keys.Encrypt((byte)(0x41 + i));
                body[11] = keys.Encrypt((byte)(crc >> 24));
                for (var i = 0; i < part.Content.Length; i++) body[12 + i] = keys.Encrypt(part.Content[i]);
            }
            else body = part.Content;

            var offset = (uint)output.Position;
            central.Add((part, crc, (uint)body.Length, offset));
            Span<byte> header = stackalloc byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 0x04034B50);
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], 20);                              // version needed
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)(part.Encrypted ? 1 : 0));   // general-purpose flags: bit 0 = encrypted
            BinaryPrimitives.WriteUInt16LittleEndian(header[8..], 0);                               // method: stored
            BinaryPrimitives.WriteUInt16LittleEndian(header[10..], DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(header[12..], DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(header[14..], crc);
            BinaryPrimitives.WriteUInt32LittleEndian(header[18..], (uint)body.Length);              // compressed size (includes the 12 header bytes when encrypted)
            BinaryPrimitives.WriteUInt32LittleEndian(header[22..], (uint)part.Content.Length);      // uncompressed size
            BinaryPrimitives.WriteUInt16LittleEndian(header[26..], (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(header[28..], 0);                              // no extra field
            output.Write(header);
            output.Write(name);
            output.Write(body);
        }

        var directoryStart = (uint)output.Position;
        foreach (var (part, crc, size, offset) in central)
        {
            var name = Encoding.UTF8.GetBytes(part.Name);
            Span<byte> header = stackalloc byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 0x02014B50);
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], 20);                              // version made by
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], 20);                              // version needed
            BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)(part.Encrypted ? 1 : 0));
            BinaryPrimitives.WriteUInt16LittleEndian(header[10..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(header[12..], DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(header[14..], DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(header[16..], crc);
            BinaryPrimitives.WriteUInt32LittleEndian(header[20..], size);
            BinaryPrimitives.WriteUInt32LittleEndian(header[24..], (uint)part.Content.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(header[28..], (ushort)name.Length);
            // extra, comment, disk, internal and external attributes: zero
            BinaryPrimitives.WriteUInt32LittleEndian(header[42..], offset);
            output.Write(header);
            output.Write(name);
        }
        var directorySize = (uint)output.Position - directoryStart;

        Span<byte> end = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], (ushort)parts.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], (ushort)parts.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], directorySize);
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], directoryStart);
        output.Write(end);
        return output.ToArray();
    }
}
