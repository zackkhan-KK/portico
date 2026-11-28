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
//  - the package must declare word/document.xml as the MAIN part of a plain document (application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml),
//    which a macro-enabled document or a template does not;
//  - every relationship is read from the XML (attributes in the empty namespace only, a second spelling refuses the part) and judged by its TYPE: oleObject, package,
//    control, vbaProject, attachedTemplate and frame are refused whatever they point at and whatever the part is called; an external relationship is refused unless it
//    is a web hyperlink in the document, header, footer or footnote relationships, the only parts where a reader clicks one;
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
    private const int MaxTextPartBytes = 50 * 1024 * 1024;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// True when a PDF carries an /Encrypt entry (the trailer, or the cross-reference stream's dictionary): it is password-protected, and nothing can look inside it, so it can never be
    /// scanned and never be released. The key is read the way a PDF reader reads a name: from the '/' to the next white space or delimiter, with every "#xx" (two hex
    /// digits, either case) standing for the byte it names. So "/Encr#79pt" and "/#45ncrypt" are /Encrypt, while "/EncryptMetadata" and "/Encrypt#20" (a name with a space in it)
    /// are other keys. The end of the file ends a name. The stream must be seekable; its position is restored. A scan of the file's bytes, bounded by the size the form allows.
    /// An owner-password-only PDF (it opens without a prompt) has /Encrypt too and is refused with the rest: docs/RUN-THE-BUILD.md names it as accepted.
    /// </summary>
    public static bool IsEncryptedPdf(Stream s)
    {
        return CheckPdfEncryption(s) != PdfEncryption.None;      // FAIL CLOSED: a file that could not be read is not shown to be unencrypted
    }

    /// <summary>What looking for /Encrypt found: nothing; a password; or that the file could not be READ (so nothing can be said, and it is still refused, but not as password-protected).</summary>
    public enum PdfEncryption { None, Encrypted, Unreadable }

    /// <summary>The same scan as <see cref="IsEncryptedPdf"/>, with a read failure told apart from a password. Fails closed either way: only <see cref="PdfEncryption.None"/> lets a file through.</summary>
    public static PdfEncryption CheckPdfEncryption(Stream s) => CheckPdfEncryption(s, out _);

    /// <summary>The same, and for <see cref="PdfEncryption.Unreadable"/> the TYPE NAME of what failed (never its message, which can carry a path): for a log line that names no one's data.</summary>
    public static PdfEncryption CheckPdfEncryption(Stream s, out string? failureKind)
    {
        failureKind = null;
        long origin;
        try { origin = s.Position; }
        catch (Exception e) when (IsReadFailure(e)) { failureKind = e.GetType().Name; return PdfEncryption.Unreadable; }
        try
        {
            s.Position = 0;
            var buffer = new byte[64 * 1024 + CarriedBytes];
            var carried = 0;                                    // bytes kept from the previous block, so a name split across two blocks is still read whole
            int read;
            while ((read = s.Read(buffer, carried, buffer.Length - carried)) > 0)
            {
                var span = new ReadOnlySpan<byte>(buffer, 0, carried + read);
                if (HasEncryptName(span, atEnd: false)) return PdfEncryption.Encrypted;
                carried = Math.Min(span.Length, CarriedBytes);
                span[^carried..].CopyTo(buffer);
            }
            return HasEncryptName(new ReadOnlySpan<byte>(buffer, 0, carried), atEnd: true)      // what was held back: the file is over, so a name there is complete
                ? PdfEncryption.Encrypted : PdfEncryption.None;
        }
        // FAIL CLOSED: a file that cannot be read cannot be shown to be unencrypted, so it is never waved through.
        catch (Exception e) when (IsReadFailure(e)) { failureKind = e.GetType().Name; return PdfEncryption.Unreadable; }
        finally
        {
            try { s.Position = origin; }
            catch (Exception e) when (IsReadFailure(e)) { }            // the position is a courtesy; the verdict was already reached (and a failure here must not replace it)
        }
    }

    /// <summary>
    /// True when any entry of this zip (a Word document is one) is encrypted: general-purpose flag bit 0 in a central directory header, read by the application's own walk of the directory
    /// (ZipCentralDirectory), so the refusal does not depend on what clamd is configured to do. False for a stream that is not a zip the walk vouches for (that is "not this type" already).
    /// The position is restored.
    /// </summary>
    public static bool HasEncryptedZipEntry(Stream s)
    {
        try { return ZipCentralDirectory.TryReadEntryCount(s, out _, out var anyEncrypted) && anyEncrypted; }
        catch (Exception e) when (IsReadFailure(e)) { return false; }
    }

    /// <summary>What a failing read or seek of an upload's stream can throw. Anything else (an out-of-memory, a bug) is not swallowed here.</summary>
    internal static bool IsReadFailure(Exception e) =>
        e is IOException or NotSupportedException or ObjectDisposedException or UnauthorizedAccessException or InvalidOperationException or ArgumentException;

    /// <summary>The most raw bytes /Encrypt can take when every letter is escaped: '/' + 7 x "#xx" + the byte that ends it (23), rounded up. A block keeps this many from its tail.</summary>
    private const int CarriedBytes = 32;

    private static readonly byte[] EncryptName = "Encrypt"u8.ToArray();

    private static bool HasEncryptName(ReadOnlySpan<byte> span, bool atEnd)
    {
        for (var start = 0; start < span.Length; start++)
        {
            var slash = span[start..].IndexOf((byte)'/');
            if (slash < 0) return false;
            start += slash;
            if (NameReadsAsEncrypt(span, start + 1, atEnd)) return true;
        }
        return false;
    }

    /// <summary>
    /// Reads the name that starts at <paramref name="at"/> (just after its '/') and says whether it is "Encrypt". A name that runs to the end of the block while the file goes on is
    /// not judged here: its bytes are carried into the next block, where it is read again from its '/'.
    /// </summary>
    private static bool NameReadsAsEncrypt(ReadOnlySpan<byte> span, int at, bool atEnd)
    {
        var matched = 0;
        var i = at;
        while (true)
        {
            if (i >= span.Length) return atEnd && matched == EncryptName.Length;
            var b = span[i];
            if (IsNameEnd(b)) return matched == EncryptName.Length;
            var decoded = b;
            var used = 1;
            if (b == (byte)'#')
            {
                // An escape cut by the block's edge is read as a plain '#' here (so not "Encrypt"); the name is read again, whole, from its '/' in the next block.
                if (i + 2 < span.Length && HexValue(span[i + 1]) is >= 0 and var high && HexValue(span[i + 2]) is >= 0 and var low)
                {
                    decoded = (byte)(high * 16 + low);
                    used = 3;
                }
                // not two hex digits: a '#' that is not an escape is just a character of the name (which then is not "Encrypt")
            }
            if (matched >= EncryptName.Length || decoded != EncryptName[matched]) return false;
            matched++;
            i += used;
        }
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };

    /// <summary>A byte that ends a PDF name: white space or a delimiter (a regular character would make it a longer name).</summary>
    private static bool IsNameEnd(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f' or 0 or (byte)'/' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'(' or (byte)')' or (byte)'{' or (byte)'}' or (byte)'%';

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
        if (!ZipCentralDirectory.TryReadEntryCount(s, out var declared, out var anyEncrypted) || declared is 0 or > MaxZipEntries) return false;
        // An encrypted entry (general-purpose flag bit 0) can never be scanned or read by anyone but the sender: not a document we vouch for. (The upload check says so in plain words.)
        if (anyEncrypted) return false;

        try
        {
            s.Position = 0;
            using var zip = new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is 0 or > MaxZipEntries) return false;
            // What the framework built must be what the tail's walk vouched for: the same number of entries, or the two readers disagree about the file.
            if (zip.Entries.Count != declared) return false;

            var names = zip.Entries.Select(e => e.FullName).ToList();
            // Two entries with one name (compared without case, as the package format does) are a file two readers can read two ways: the application's and the scanner's.
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return false;
            if (!names.Contains("[Content_Types].xml", StringComparer.Ordinal)) return false;
            if (!names.Contains("word/document.xml", StringComparer.Ordinal)) return false;
            if (!DeclaresMainDocumentPart(zip.GetEntry("[Content_Types].xml")!)) return false;
            // A second layer, by NAME: a macro project, an embedded object or an ActiveX control has no business in a plain registration document, referenced or not.
            if (names.Any(n => n.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))) return false;
            if (names.Any(IsEmbeddedObjectPath)) return false;
            // W2.9.1: no part is itself a zip. The scanner's archive limits and this application's walk look at the OUTER file, so a zip carried inside one (a part called x.png that starts
            // PK\x03\x04, an encrypted archive among them) would be opened by no one before it is released. This breaks no legitimate Word document: the one place Word keeps a zip,
            // word/embeddings/, is refused just above, so every nested archive was already refused, and now is wherever it sits and whatever it is called.
            foreach (var entry in zip.Entries)
                if (StartsWithLocalHeaderSignature(entry)) return false;

            // What Word would LOAD or RUN is refused by relationship TYPE below, so renaming a part does not hide it.
            // A DDE field (DDE or DDEAUTO) makes Word run a command when the document is opened: refused wherever the text of the document lives.
            foreach (var part in zip.Entries.Where(e => IsTextPart(e.FullName)))
            {
                if (part.Length > MaxTextPartBytes) return false;
                using var text = part.Open();
                if (ContainsDdeField(text)) return false;
            }

            var rels = zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)).ToList();
            if (rels.Count > MaxRelationshipParts) return false;
            foreach (var entry in rels)
            {
                if (entry.Length > MaxRelationshipBytes) return false;
                using var part = entry.Open();
                var bytes = ReadBounded(part, MaxRelationshipBytes);
                if (bytes is null || !RelationshipsAreSafe(bytes, MayHoldWebHyperlink(entry.FullName))) return false;
            }
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>True when the part's first four bytes are PK\x03\x04, the signature of a zip's local header. Reads four bytes at most.</summary>
    private static bool StartsWithLocalHeaderSignature(ZipArchiveEntry entry)
    {
        if (entry.Length < 4) return false;
        using var part = entry.Open();
        Span<byte> head = stackalloc byte[4];
        var read = 0;
        while (read < head.Length)
        {
            var n = part.Read(head[read..]);
            if (n == 0) return false;
            read += n;
        }
        return head.SequenceEqual(new byte[] { 0x50, 0x4B, 0x03, 0x04 });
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

    /// <summary>Relationship types that make Word load or run something: refused wherever they point, whatever the part holding them is called.</summary>
    private static readonly HashSet<string> RefusedRelationshipTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "oleObject", "package", "control", "vbaProject", "attachedTemplate", "frame",
        // another document spliced in (aFChunk, subDocument), another workbook's data fetched or linked (externalLink), and the binary behind an ActiveX control
        "aFChunk", "subDocument", "externalLink", "activeXControlBinary",
    };

    private const string DocumentMainType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

    /// <summary>The relationship parts in which a reader can click a link: the document, its headers and footers, and its footnotes. Nothing else may point outside.</summary>
    private static bool MayHoldWebHyperlink(string partName)
    {
        var name = partName.Replace('\\', '/');
        const string prefix = "word/_rels/";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".xml.rels", StringComparison.OrdinalIgnoreCase)) return false;
        var part = name[prefix.Length..^".rels".Length];                                    // e.g. document.xml, header1.xml, footnotes.xml
        return part.Equals("document.xml", StringComparison.OrdinalIgnoreCase) || part.Equals("footnotes.xml", StringComparison.OrdinalIgnoreCase)
            || (part.StartsWith("header", StringComparison.OrdinalIgnoreCase) && part.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            || (part.StartsWith("footer", StringComparison.OrdinalIgnoreCase) && part.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when [Content_Types].xml says word/document.xml is the main part of a plain document (parsed, bounded, no DTD).</summary>
    private static bool DeclaresMainDocumentPart(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxRelationshipBytes) return false;
        try
        {
            using var part = entry.Open();
            var bytes = ReadBounded(part, MaxRelationshipBytes);
            if (bytes is null) return false;
            using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxRelationshipBytes, CloseInput = true });
            var main = 0;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || !reader.LocalName.Equals("Override", StringComparison.Ordinal)) continue;
                var partName = reader.GetAttribute("PartName");
                if (!string.Equals(partName, "/word/document.xml", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(reader.GetAttribute("ContentType"), DocumentMainType, StringComparison.Ordinal)) return false;     // declared as something else
                main++;
            }
            return main == 1;
        }
        catch (XmlException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// True when nothing in this relationships part makes Word load or run something it should not. The XML is PARSED (an XmlReader decodes the encoding, the
    /// character references, the quoting and the white space), never searched as text, and a DTD or anything not well formed refuses the part. Attributes count only
    /// in the EMPTY namespace, and a Type, Target or TargetMode in any other namespace refuses the part (it is a second spelling of one that matters).
    /// </summary>
    private static bool RelationshipsAreSafe(byte[] bytes, bool mayHoldWebHyperlink)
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
                    var name = reader.LocalName;
                    var matters = name.Equals("TargetMode", StringComparison.OrdinalIgnoreCase) || name.Equals("Type", StringComparison.OrdinalIgnoreCase) || name.Equals("Target", StringComparison.OrdinalIgnoreCase);
                    if (reader.NamespaceURI.Length != 0 || reader.Prefix.Length != 0)
                    {
                        if (matters) return false;            // x:TargetMode next to, or instead of, TargetMode: not a part we can read one way
                        continue;                              // xmlns declarations and unrelated attributes are not the relationship's own
                    }
                    if (name.Equals("TargetMode", StringComparison.OrdinalIgnoreCase)) { if (reader.Value.Trim().Equals("External", StringComparison.OrdinalIgnoreCase)) external = true; }
                    else if (name.Equals("Type", StringComparison.OrdinalIgnoreCase)) type = reader.Value.Trim();
                    else if (name.Equals("Target", StringComparison.OrdinalIgnoreCase)) target = reader.Value.Trim();
                }
                reader.MoveToElement();

                // By TYPE: what Word does with it, not what the part is called or where it points.
                if (type is not null && RefusedRelationshipTypes.Contains(TypeName(type))) return false;
                // A hyperlink to a web page opens nothing by itself (a reader clicks it), and only where a reader can: the document, headers, footers and footnotes.
                // Any other external relationship (a template, a picture or style fetched from outside) makes the document load something on open.
                if (external && !(mayHoldWebHyperlink && IsWebHyperlink(type, target))) return false;
            }
            return true;
        }
        catch (XmlException) { return false; }          // not well formed, a DTD, or past the character bound: not a document we vouch for
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>The parts of a Word document whose text can hold a field: the body, headers, footers, footnotes, endnotes and comments.</summary>
    private static bool IsTextPart(string name)
    {
        var n = name.Replace('\\', '/');
        if (!n.StartsWith("word/", StringComparison.OrdinalIgnoreCase) || n.IndexOf('/', 5) >= 0 || !n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return false;
        var leaf = n[5..];
        return leaf.Equals("document.xml", StringComparison.OrdinalIgnoreCase) || leaf.Equals("footnotes.xml", StringComparison.OrdinalIgnoreCase)
            || leaf.Equals("endnotes.xml", StringComparison.OrdinalIgnoreCase) || leaf.Equals("comments.xml", StringComparison.OrdinalIgnoreCase)
            || leaf.StartsWith("header", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("footer", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when a field instruction in this WordprocessingML starts with DDE (DDE or DDEAUTO), however it is split across runs (a field is begin, instructions, end: the
    /// instruction text is accumulated from the begin mark) or written as a simple field's w:instr. A part that is not well formed, or has a DTD, counts as containing one.
    /// </summary>
    private static bool ContainsDdeField(Stream text)
    {
        try
        {
            using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxTextPartBytes });
            var field = new StringBuilder();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.LocalName == "fldChar" && reader.GetAttribute("fldCharType", "http://schemas.openxmlformats.org/wordprocessingml/2006/main") is "begin") field.Clear();
                    else if (reader.LocalName == "fldSimple" && StartsWithDde(reader.GetAttribute("instr", "http://schemas.openxmlformats.org/wordprocessingml/2006/main"))) return true;
                    else if (reader.LocalName == "instrText" && !reader.IsEmptyElement)
                    {
                        field.Append(reader.ReadElementContentAsString());
                        if (StartsWithDde(field.ToString())) return true;
                    }
                }
            }
            return false;
        }
        catch (XmlException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    private static bool StartsWithDde(string? instruction) => instruction is not null && instruction.AsSpan().TrimStart().StartsWith("DDE", StringComparison.OrdinalIgnoreCase);

    /// <summary>The last segment of a relationship type URI: ".../relationships/oleObject" is "oleObject".</summary>
    private static string TypeName(string type)
    {
        var end = type.TrimEnd('/');
        var at = end.LastIndexOf('/');
        return at < 0 ? end : end[(at + 1)..];
    }

    private static bool IsWebHyperlink(string? type, string? target) =>
        type is not null && type.EndsWith("/hyperlink", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(target, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && uri.UserInfo.Length == 0;

    private static bool IsEmbeddedObjectPath(string name) =>
        name.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("embeddings", StringComparison.OrdinalIgnoreCase) || segment.Equals("activeX", StringComparison.OrdinalIgnoreCase));
}
