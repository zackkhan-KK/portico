// What a file IS, decided from its first bytes and nothing else. The file name, its extension and the
// Content-Type the browser sent are attacker-controlled and are never consulted.
//
// Strict on purpose: a signature must sit at offset 0 (so " %PDF-" is not a PDF), and a Word document
// must really be a ZIP holding [Content_Types].xml and a word/ part. The entries are LISTED from the
// ZIP's central directory and never decompressed here, so a zip bomb costs nothing. This identifies a
// format; it does not make the file safe. Nothing in this slice scans, which is why scan_status stays
// 'pending'.
using System.IO.Compression;

namespace Portico.Api.Features.Public.Attachments;

public static class FileSniffer
{
    public const string Pdf = "application/pdf";
    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private const int MaxZipEntries = 2000;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The stream must be seekable. Its position is restored before returning.</summary>
    public static string? Sniff(Stream s)
    {
        if (!s.CanSeek) throw new ArgumentException("A seekable stream is required.", nameof(s));
        var origin = s.Position;
        try
        {
            s.Position = 0;
            Span<byte> head = stackalloc byte[8];
            var n = 0;
            while (n < head.Length)
            {
                var read = s.Read(head[n..]);
                if (read == 0) break;
                n += read;
            }
            head = head[..n];

            if (head.StartsWith("%PDF-"u8)) return Pdf;
            if (head.StartsWith(PngSignature)) return Png;
            if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return Jpeg;
            if (head.StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 })) return IsWordDocument(s) ? Docx : null;
            return null;
        }
        finally { s.Position = origin; }
    }

    private static bool IsWordDocument(Stream s)
    {
        try
        {
            s.Position = 0;
            using var zip = new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is 0 or > MaxZipEntries) return false;
            var names = zip.Entries.Select(e => e.FullName).ToList();
            return names.Contains("[Content_Types].xml", StringComparer.Ordinal)
                   && names.Any(n => n.StartsWith("word/", StringComparison.Ordinal));
        }
        catch (InvalidDataException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}
