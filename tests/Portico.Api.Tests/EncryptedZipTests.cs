// W2.9: a Word document is a zip, and a zip can carry encrypted entries (general-purpose flag bit 0). The application refuses them at upload, from the central directory, so it
// does not depend on clamd's configuration (the scanner's archive canary checks that too): the visitor is told plainly, on the file field, that the file is password-protected, and
// nothing is stored. A plain Word document is still accepted.
// W2.9.1: the central directory is not the only place a zip says whether a part is encrypted: each part has a LOCAL header with its own flag, and a reader that goes by the local header
// (a scanner's, an extractor's) can disagree with the walk. So the walk follows every entry to its local header, and a part whose local bit 0 differs from the central directory's is
// refused as encrypted (a crafted file), and a local header that is not there is a zip the walk does not vouch for.
// W2.9.1: a part that is itself a zip (starts with PK\x03\x04) is refused: the scanner's archive limits and the application's walk look at the outer file only. This breaks no legitimate
// document: the one place a Word document keeps a zip (word/embeddings/) is already refused (FileSniffer.IsEmbeddedObjectPath), so every nested archive is refused either way.
using System.IO.Compression;
using System.Text;
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;

namespace Portico.Api.Tests;

public sealed class EncryptedZipTests
{
    private const string Message = "This file is password-protected. Upload a copy without a password.";

    private static readonly byte[] DocumentXml = Encoding.UTF8.GetBytes(
        "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>hello</w:t></w:r></w:p></w:body></w:document>");

    private static byte[] Docx(params ZipPart[] extra) =>
        ZipCryptoZip.Build([new("[Content_Types].xml", Encoding.UTF8.GetBytes(DocxFixtures.ContentTypesXml), false), new("word/document.xml", DocumentXml, false), .. extra]);


    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    /// <summary>The index of the LOCAL header of the named part (the signature, then 26 more bytes, then the name).</summary>
    private static int LocalHeaderOf(byte[] zip, string name)
    {
        var bytes = Encoding.ASCII.GetBytes(name);
        for (var i = 0; i + 30 + bytes.Length <= zip.Length; i++)
            if (zip[i] == 0x50 && zip[i + 1] == 0x4B && zip[i + 2] == 3 && zip[i + 3] == 4 && zip.AsSpan(i + 30, bytes.Length).SequenceEqual(bytes)) return i;
        throw new InvalidOperationException($"no local header for {name}");
    }

    /// <summary>A copy with bit 0 of the part's LOCAL general-purpose flag set or cleared; the central directory is left as it was.</summary>
    private static byte[] WithLocalEncryptedBit(byte[] zip, string name, bool on)
    {
        var copy = (byte[])zip.Clone();
        var at = LocalHeaderOf(copy, name) + 6;
        copy[at] = on ? (byte)(copy[at] | 1) : (byte)(copy[at] & ~1);
        return copy;
    }

    private static FormField FileField() =>
        FormSchema.Parse("""{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/vnd.openxmlformats-officedocument.wordprocessingml.document"],"max_files":5,"max_bytes":1048576}]}]}""").Find("proof")!;

    private static AttachmentCheck Check(byte[] file) =>
        AttachmentChecker.Check(FileField(), [new IncomingFile("letter.docx", file.Length, () => new MemoryStream(file))]);

    [Fact]
    public void The_builder_writes_a_plain_zip_the_framework_reads_and_the_sniffer_takes_for_a_Word_document()
    {
        var bytes = Docx();

        using var stream = new MemoryStream(bytes);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            Assert.Equal(2, zip.Entries.Count);
            Assert.All(zip.Entries, e => Assert.False(e.IsEncrypted));
            using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
            Assert.Contains("hello", reader.ReadToEnd());                 // stored content round-trips
        }
        Assert.Equal(FileSniffer.Docx, FileSniffer.Sniff(stream));
        Assert.Single(Check(bytes).Accepted);
    }

    [Fact]
    public void A_Word_document_with_one_encrypted_part_is_read_as_encrypted_by_the_central_directory_and_the_framework()
    {
        var bytes = Docx(new ZipPart("word/secret.txt", Encoding.ASCII.GetBytes("a secret part"), true));

        using var stream = new MemoryStream(bytes);
        Assert.True(ZipCentralDirectory.TryReadEntryCount(stream, out var count, out var anyEncrypted));
        Assert.Equal(3, count);
        Assert.True(anyEncrypted);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        Assert.Single(zip.Entries, e => e.IsEncrypted);
    }

    [Fact]
    public void A_zip_with_no_encrypted_entry_is_read_as_not_encrypted()
    {
        using var stream = new MemoryStream(Docx());

        Assert.True(ZipCentralDirectory.TryReadEntryCount(stream, out _, out var anyEncrypted));
        Assert.False(anyEncrypted);
    }

    [Fact]
    public void A_Word_document_with_an_encrypted_part_is_not_a_Word_document_to_the_sniffer()
    {
        using var stream = new MemoryStream(Docx(new ZipPart("word/secret.txt", Encoding.ASCII.GetBytes("a secret part"), true)));

        Assert.Null(FileSniffer.Sniff(stream));
        Assert.True(FileSniffer.HasEncryptedZipEntry(stream));
        Assert.Equal(0, stream.Position);                                 // and the position is put back
    }

    [Fact]
    public void An_encrypted_body_part_is_refused_too_not_only_an_extra_part()
    {
        var bytes = ZipCryptoZip.Build([new("[Content_Types].xml", Encoding.UTF8.GetBytes(DocxFixtures.ContentTypesXml), false), new("word/document.xml", DocumentXml, true)]);

        var check = Check(bytes);

        Assert.Empty(check.Accepted);
        Assert.Contains(Message, Assert.Single(check.Errors).Message);
    }

    [Fact]
    public void Through_the_checker_the_visitor_is_told_the_file_is_password_protected_on_the_file_field_and_nothing_is_accepted()
    {
        var check = Check(Docx(new ZipPart("word/secret.txt", Encoding.ASCII.GetBytes("a secret part"), true)));

        Assert.Empty(check.Accepted);
        var error = Assert.Single(check.Errors);
        Assert.Equal("proof", error.FieldKey);
        Assert.Contains(Message, error.Message);
        Assert.Contains("letter.docx", error.Message);
    }

    [Fact]
    public void A_file_that_is_not_a_zip_at_all_still_gets_the_plain_type_message_not_the_password_one()
    {
        var check = Check(Encoding.ASCII.GetBytes("just some text, not any kind of document we take"));

        var error = Assert.Single(check.Errors);
        Assert.DoesNotContain("password", error.Message);
        Assert.Contains("not a type we accept", error.Message);
    }

    // ---- W2.9.1: the local header's flag ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_part_whose_local_header_says_encrypted_while_the_central_directory_says_it_is_not_is_read_as_encrypted()
    {
        var bytes = WithLocalEncryptedBit(Docx(new ZipPart("word/media/x.png", PngBytes, false)), "word/media/x.png", on: true);

        using var stream = new MemoryStream(bytes);
        Assert.True(ZipCentralDirectory.TryReadEntryCount(stream, out var count, out var anyEncrypted));
        Assert.Equal(3, count);
        Assert.True(anyEncrypted);
        Assert.Null(FileSniffer.Sniff(stream));
        Assert.True(FileSniffer.HasEncryptedZipEntry(stream));
    }

    [Fact]
    public void Through_the_checker_that_file_is_refused_as_password_protected_and_nothing_is_accepted()
    {
        var check = Check(WithLocalEncryptedBit(Docx(new ZipPart("word/media/x.png", PngBytes, false)), "word/media/x.png", on: true));

        Assert.Empty(check.Accepted);
        Assert.Contains(Message, Assert.Single(check.Errors).Message);
    }

    [Fact]
    public void A_part_the_central_directory_says_is_encrypted_while_its_local_header_says_it_is_not_is_still_refused()
    {
        var bytes = WithLocalEncryptedBit(Docx(new ZipPart("word/secret.txt", Encoding.ASCII.GetBytes("a secret part"), true)), "word/secret.txt", on: false);

        using var stream = new MemoryStream(bytes);
        Assert.True(ZipCentralDirectory.TryReadEntryCount(stream, out _, out var anyEncrypted));
        Assert.True(anyEncrypted);
        Assert.Null(FileSniffer.Sniff(stream));
    }

    [Fact]
    public void A_local_header_that_is_not_where_the_central_directory_says_makes_the_zip_one_the_walk_does_not_vouch_for()
    {
        var bytes = Docx(new ZipPart("word/media/x.png", PngBytes, false));
        var at = LocalHeaderOf(bytes, "word/media/x.png");
        bytes[at] = 0;                                                            // the signature of that local header is gone

        using var stream = new MemoryStream(bytes);
        Assert.False(ZipCentralDirectory.TryReadEntryCount(stream, out _, out _));
        Assert.Null(FileSniffer.Sniff(stream));
    }

    [Fact]
    public void Where_every_local_header_agrees_with_the_central_directory_the_same_part_is_accepted()
    {
        var bytes = Docx(new ZipPart("word/media/x.png", PngBytes, false));

        using var stream = new MemoryStream(bytes);
        Assert.True(ZipCentralDirectory.TryReadEntryCount(stream, out _, out var anyEncrypted));
        Assert.False(anyEncrypted);
        Assert.Equal(FileSniffer.Docx, FileSniffer.Sniff(stream));
        Assert.Single(Check(bytes).Accepted);
    }

    // ---- W2.9.1: a zip inside a Word document -------------------------------------------------------------------------------------------

    [Fact]
    public void A_part_that_is_itself_a_zip_makes_the_file_not_a_Word_document_wherever_it_sits_and_whatever_it_is_called()
    {
        var inner = Docx();                                                       // starts with PK\x03\x04
        foreach (var name in new[] { "word/media/x.png", "customXml/item1.xml", "word/fonts/font1.odttf" })
        {
            using var stream = new MemoryStream(Docx(new ZipPart(name, inner, false)));
            Assert.Null(FileSniffer.Sniff(stream));
        }
    }

    [Fact]
    public void Through_the_checker_a_Word_document_carrying_a_zip_is_refused_with_the_plain_type_message_and_not_the_password_one()
    {
        var check = Check(Docx(new ZipPart("word/media/x.png", Docx(), false)));

        Assert.Empty(check.Accepted);
        var error = Assert.Single(check.Errors);
        Assert.Contains("not a type we accept", error.Message);
        Assert.DoesNotContain("password", error.Message);
    }

    [Fact]
    public void A_part_that_merely_contains_the_letters_PK_or_starts_with_a_PNG_signature_is_not_taken_for_a_zip()
    {
        var bytes = Docx(new ZipPart("word/media/x.png", PngBytes, false), new ZipPart("word/media/note.txt", Encoding.ASCII.GetBytes("PK is two letters; PK\u0003 is not a header"), false));

        using var stream = new MemoryStream(bytes);
        Assert.Equal(FileSniffer.Docx, FileSniffer.Sniff(stream));
    }
}
