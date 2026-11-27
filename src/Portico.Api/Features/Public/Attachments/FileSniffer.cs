// What a file IS, decided from its first bytes and nothing else. The file name, its extension and the
// Content-Type the browser sent are attacker-controlled and are never consulted.
//
// Strict on purpose: a signature must sit at offset 0 (so " %PDF-" is not a PDF), and a Word document must really be a
// ZIP that holds [Content_Types].xml and word/document.xml. This identifies a format; it does not make the file safe.
// Nothing in this slice scans at upload, which is why scan_status stays 'pending' until the scanner says otherwise.
//
// ZIP handling (review items 4 and 5):
//  - the end-of-central-directory record is read FIRST, from the tail, and a file that declares more than 2000 entries, or
//    has no sound record, is "not this type" before System.IO.Compression is asked to open it;
//  - entries are LISTED and never extracted, except the small relationship parts, which are read (bounded) to refuse a
//    template or resource fetched from outside the file;
//  - a macro project (word/vbaProject.bin, anywhere) is refused;
//  - every exception is caught and means "not this type".
using System.IO.Compression;
using System.Xml;
using System.Text;

namespace Portico.Api.Features.Public.Attachments;

public static class FileSniffer
{
    public const string Pdf = "application/pdf";
    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private const int MaxZipEntries = 2000;
    private const int MaxRelationshipParts = 100;
    private const int MaxRelationshipBytes = 256 * 1024;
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
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or ArgumentException or ObjectDisposedException or OverflowException)
        {
            return null;
        }
        finally { s.Position = origin; }
    }

    private static bool IsWordDocument(Stream s)
    {
        // 1. The declared entry count, from the tail, BEFORE an archive is built.
        if (!ZipCentralDirectory.TryReadEntryCount(s, out var declared) || declared is 0 or > MaxZipEntries) return false;

        try
        {
            s.Position = 0;
            using var zip = new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is 0 or > MaxZipEntries) return false;

            var names = zip.Entries.Select(e => e.FullName).ToList();
            if (!names.Contains("[Content_Types].xml", StringComparer.Ordinal)) return false;
            if (!names.Contains("word/document.xml", StringComparer.Ordinal)) return false;
            if (names.Any(n => n.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))) return false;

            // Embedded objects and ActiveX controls are a way to carry code or another file inside the document: refused by name, at any depth.
            if (names.Any(IsEmbeddedObjectPath)) return false;

            var rels = zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rels.Count > MaxRelationshipParts) return false;
            foreach (var entry in rels)
            {
                if (entry.Length > MaxRelationshipBytes) return false;
                using var part = entry.Open();
                var bytes = ReadBounded(part, MaxRelationshipBytes);
                if (bytes is null || !RelationshipsStayInside(bytes)) return false;
            }
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>The bytes of a part, or null if it is longer than the bound (never reads past it).</summary>
    private static byte[]? ReadBounded(Stream part, int max)
    {
        var buffer = new byte[max + 1];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = part.Read(buffer, read, buffer.Length - read)) > 0) read += n;
        return read > max ? null : buffer[..read];
    }

    /// <summary>
    /// True when no relationship in this part reaches outside the file. The XML is PARSED (an XmlReader decodes the encoding, the character
    /// references, the quoting and the white space), never searched as text, and a DTD or anything not well formed refuses the part.
    /// </summary>
    private static bool RelationshipsStayInside(byte[] bytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxRelationshipBytes,
            CloseInput = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), settings);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || !reader.LocalName.Equals("Relationship", StringComparison.OrdinalIgnoreCase)) continue;
                if (!reader.HasAttributes) continue;
                string? type = null, target = null;
                var external = false;
                for (var i = 0; i < reader.AttributeCount; i++)
                {
                    reader.MoveToAttribute(i);
                    if (reader.LocalName.Equals("TargetMode", StringComparison.OrdinalIgnoreCase) && reader.Value.Trim().Equals("External", StringComparison.OrdinalIgnoreCase)) external = true;
                    else if (reader.LocalName.Equals("Type", StringComparison.OrdinalIgnoreCase)) type = reader.Value.Trim();
                    else if (reader.LocalName.Equals("Target", StringComparison.OrdinalIgnoreCase)) target = reader.Value.Trim();
                }
                reader.MoveToElement();
                // A hyperlink to a web page opens nothing by itself (a reader clicks it). Any other external relationship (a template, an OLE
                // object, a picture or style fetched from outside) makes the document load something on open, and is refused.
                if (external && !IsWebHyperlink(type, target)) return false;
            }
            return true;
        }
        catch (XmlException) { return false; }          // not well formed, a DTD, or past the character bound: not a document we vouch for
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static bool IsWebHyperlink(string? type, string? target) =>
        type is not null && type.EndsWith("/hyperlink", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(target, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.UserInfo.Length == 0;

    private static bool IsEmbeddedObjectPath(string name) =>
        name.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("embeddings", StringComparison.OrdinalIgnoreCase) || segment.Equals("activeX", StringComparison.OrdinalIgnoreCase));
}
