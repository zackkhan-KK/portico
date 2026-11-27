// W2.9: a Word document is a zip, and a zip can carry encrypted entries (general-purpose flag bit 0). The application refuses them at upload, from the central directory, so it
// does not depend on clamd's configuration (the scanner's archive canary checks that too): the visitor is told plainly, on the file field, that the file is password-protected, and
// nothing is stored. A plain Word document is still accepted.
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
}
