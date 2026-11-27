// W2.2 attachments, the checks that need no database: what a file IS (magic bytes, never the name or the
// declared type), what its name can do (nothing), the per-field rules, and the local-disk store.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class AttachmentUnitTests : IDisposable
{
    public const string Pdf = "application/pdf";
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "portico-w22-" + Guid.NewGuid().ToString("N"));
    public AttachmentUnitTests() => Directory.CreateDirectory(_tmp);
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }

    // ---- fixtures ----------------------------------------------------------------

    public static byte[] PdfBytes() => Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<</Type/Catalog>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n");
    public static byte[] PngBytes() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, 0x49, 0x48, 0x44, 0x52];
    public static byte[] JpegBytes() => [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0];
    public static byte[] ExeBytes() => Encoding.ASCII.GetBytes("MZ\x90\0\x03\0\0\0 This program cannot be run in DOS mode.");

    public static byte[] Zip(params string[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var name in entries)
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write(name == "[Content_Types].xml" ? DocxFixtures.ContentTypesXml : "<x/>");
        return ms.ToArray();
    }

    public static byte[] DocxBytes() => Zip("[Content_Types].xml", "word/document.xml", "_rels/.rels");

    private static string? Sniff(byte[] bytes)
    {
        using var s = new MemoryStream(bytes);
        return FileSniffer.Sniff(s);
    }

    private static IncomingFile Incoming(string name, byte[] bytes) => new(name, bytes.Length, () => new MemoryStream(bytes));

    private static FormField DocumentsField()
    {
        var sql = File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "db", "seed", "001_lakeforest.sql"));
        var m = Regex.Match(sql, @"'commercial_registration',\s*\d+,[^$]*?\$json\$(.*?)\$json\$", RegexOptions.Singleline);
        return FormSchema.Parse(m.Groups[1].Value).Find("documents")!;
    }

    // ---- what a file IS ----------------------------------------------------------------

    [Fact] public void A_pdf_is_a_pdf() => Assert.Equal(Pdf, Sniff(PdfBytes()));
    [Fact] public void A_png_is_a_png() => Assert.Equal("image/png", Sniff(PngBytes()));
    [Fact] public void A_jpeg_is_a_jpeg() => Assert.Equal("image/jpeg", Sniff(JpegBytes()));
    [Fact] public void A_word_document_is_one() => Assert.Equal(Docx, Sniff(DocxBytes()));

    [Fact] public void A_renamed_executable_is_nothing_we_accept() => Assert.Null(Sniff(ExeBytes()));
    [Fact] public void An_empty_file_is_nothing() => Assert.Null(Sniff([]));
    [Fact] public void Html_is_nothing_whatever_it_is_called() => Assert.Null(Sniff(Encoding.ASCII.GetBytes("<html><script>alert(1)</script>")));
    [Fact] public void A_pdf_header_after_leading_bytes_is_not_a_pdf() => Assert.Null(Sniff([.. Encoding.ASCII.GetBytes("  \n"), .. PdfBytes()]));
    [Fact] public void A_truncated_png_signature_is_not_a_png() => Assert.Null(Sniff(PngBytes()[..5]));
    [Fact] public void A_zip_that_is_not_a_word_document_is_nothing() => Assert.Null(Sniff(Zip("xl/workbook.xml", "[Content_Types].xml")));
    [Fact] public void A_zip_with_no_content_types_part_is_nothing() => Assert.Null(Sniff(Zip("word/document.xml")));
    [Fact] public void Bytes_that_only_start_like_a_zip_are_nothing() => Assert.Null(Sniff([0x50, 0x4B, 0x03, 0x04, 1, 2, 3]));

    [Fact]
    public void Sniffing_leaves_the_stream_where_it_found_it()
    {
        using var s = new MemoryStream(PdfBytes());

        FileSniffer.Sniff(s);

        Assert.Equal(0, s.Position);
    }

    // ---- what a name can do: nothing ----------------------------------------------------------------

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\windows\\system32\\evil.pdf", "evil.pdf")]
    [InlineData("C:\\Users\\me\\lease.pdf", "lease.pdf")]
    [InlineData("/var/www/shell.php", "shell.php")]
    [InlineData("a/b/c/d.pdf", "d.pdf")]
    [InlineData("lease.pdf", "lease.pdf")]
    [InlineData("  spaced name .pdf ", "spaced name .pdf")]
    public void A_file_name_is_reduced_to_its_last_path_segment(string raw, string expected) =>
        Assert.Equal(expected, FileNames.Sanitize(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/")]
    public void A_name_with_nothing_usable_in_it_becomes_a_plain_placeholder(string? raw) =>
        Assert.Equal("file", FileNames.Sanitize(raw));

    [Fact]
    public void Control_bidi_and_zero_width_characters_are_removed_from_a_name()
    {
        var raw = "le\u0000as\u202Ee\u200B.pdf\r\n";

        Assert.Equal("lease.pdf", FileNames.Sanitize(raw));
    }

    [Fact]
    public void A_very_long_name_is_cut_but_keeps_its_extension()
    {
        var name = FileNames.Sanitize(new string('a', 400) + ".pdf");

        Assert.True(name.Length <= 100);
        Assert.EndsWith(".pdf", name);
    }

    // ---- the rules of the field ----------------------------------------------------------------

    [Fact]
    public void The_seeded_field_gives_five_files_ten_megabytes_and_four_types()
    {
        var rules = AttachmentRules.For(DocumentsField());

        Assert.Equal(5, rules.MaxFiles);
        Assert.Equal(10 * 1024 * 1024, rules.MaxBytes);
        Assert.Equal(4, rules.Accept.Count);
    }

    [Fact]
    public void A_schema_cannot_raise_the_size_limit_past_the_database_limit_or_add_a_type_the_server_refuses()
    {
        var field = DocumentsField() with { MaxBytes = 99L * 1024 * 1024, Accept = [Pdf, "application/x-msdownload"] };

        var rules = AttachmentRules.For(field);

        Assert.Equal(AttachmentRules.HardMaxBytes, rules.MaxBytes);
        Assert.Equal([Pdf], rules.Accept);
    }

    [Fact]
    public void The_hint_tells_a_visitor_the_types_the_count_and_the_size()
    {
        var hint = AttachmentRules.For(DocumentsField()).Describe();

        Assert.Contains("PDF", hint);
        Assert.Contains("JPEG", hint);
        Assert.Contains("PNG", hint);
        Assert.Contains("Word", hint);
        Assert.Contains("5 files", hint);
        Assert.Contains("10 MB", hint);
    }

    [Fact]
    public void Valid_files_of_each_kind_are_accepted_with_their_sniffed_type()
    {
        var check = AttachmentChecker.Check(DocumentsField(), [Incoming("lease.pdf", PdfBytes()), Incoming("front.png", PngBytes()), Incoming("t.docx", DocxBytes())]);

        Assert.Empty(check.Errors);
        Assert.Equal([Pdf, "image/png", Docx], check.Accepted.Select(a => a.ContentType));
        Assert.Equal(["lease.pdf", "front.png", "t.docx"], check.Accepted.Select(a => a.DisplayName));
    }

    [Fact]
    public void A_file_over_the_size_limit_is_refused_by_name_with_the_limit()
    {
        var big = new IncomingFile("huge.pdf", 10 * 1024 * 1024 + 1, () => new MemoryStream(PdfBytes()));

        var check = AttachmentChecker.Check(DocumentsField(), [big]);

        Assert.Empty(check.Accepted);
        var error = Assert.Single(check.Errors);
        Assert.Equal("documents", error.FieldKey);
        Assert.Contains("huge.pdf", error.Message);
        Assert.Contains("10 MB", error.Message);
    }

    [Fact]
    public void A_file_of_exactly_the_limit_is_accepted()
    {
        var edge = new IncomingFile("edge.pdf", 10 * 1024 * 1024, () => new MemoryStream(PdfBytes()));

        Assert.Single(AttachmentChecker.Check(DocumentsField(), [edge]).Accepted);
    }

    [Fact]
    public void A_zero_byte_file_is_refused()
    {
        var check = AttachmentChecker.Check(DocumentsField(), [Incoming("empty.pdf", [])]);

        Assert.Empty(check.Accepted);
        Assert.Contains("empty", Assert.Single(check.Errors).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_executable_named_dot_pdf_is_refused_whatever_it_claims_to_be()
    {
        var check = AttachmentChecker.Check(DocumentsField(), [Incoming("invoice.pdf", ExeBytes())]);

        Assert.Empty(check.Accepted);
        var error = Assert.Single(check.Errors);
        Assert.Contains("invoice.pdf", error.Message);
        Assert.Contains("PDF", error.Message);          // says what IS allowed
    }

    [Fact]
    public void A_real_png_is_refused_when_the_field_does_not_list_png()
    {
        var field = DocumentsField() with { Accept = [Pdf] };

        var check = AttachmentChecker.Check(field, [Incoming("photo.png", PngBytes())]);

        Assert.Empty(check.Accepted);
        Assert.Single(check.Errors);
    }

    [Fact]
    public void More_files_than_the_field_allows_is_one_error_and_none_are_accepted()
    {
        var files = Enumerable.Range(0, 6).Select(i => Incoming($"f{i}.pdf", PdfBytes())).ToList();

        var check = AttachmentChecker.Check(DocumentsField(), files);

        Assert.Empty(check.Accepted);
        Assert.Contains("5 files", Assert.Single(check.Errors).Message);
    }

    [Fact]
    public void One_bad_file_among_good_ones_fails_the_set_so_nothing_is_half_stored()
    {
        var check = AttachmentChecker.Check(DocumentsField(), [Incoming("good.pdf", PdfBytes()), Incoming("bad.pdf", ExeBytes())]);

        Assert.Empty(check.Accepted);
        Assert.Single(check.Errors);
    }

    [Fact]
    public void The_display_name_of_an_accepted_file_is_sanitised()
    {
        var check = AttachmentChecker.Check(DocumentsField(), [Incoming("../../../evil.pdf", PdfBytes())]);

        Assert.Equal("evil.pdf", Assert.Single(check.Accepted).DisplayName);
    }

    // ---- the store ----------------------------------------------------------------

    private LocalDiskAttachmentStore Store(string? contentRoot = null) =>
        new(Path.Combine(_tmp, "store"), contentRoot ?? Path.Combine(_tmp, "app"));

    private static string Key() => $"{Guid.NewGuid()}/{Guid.NewGuid()}";

    [Fact]
    public async Task A_staged_file_has_its_length_and_sha256_and_a_random_name_inside_the_root()
    {
        var store = Store();
        var bytes = PdfBytes();

        var staged = await store.StageAsync(new MemoryStream(bytes), default);

        Assert.Equal(bytes.Length, staged.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), staged.Sha256);
        Assert.Matches("^[0-9a-f]{32}$", staged.Id);
        Assert.Single(Directory.EnumerateFiles(store.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Two_stagings_of_the_same_bytes_never_share_a_name()
    {
        var store = Store();

        var a = await store.StageAsync(new MemoryStream(PdfBytes()), default);
        var b = await store.StageAsync(new MemoryStream(PdfBytes()), default);

        Assert.NotEqual(a.Id, b.Id);
    }

    [Fact]
    public async Task Committing_moves_the_file_under_the_tenant_and_the_issued_key_and_keeps_its_bytes()
    {
        var store = Store();
        var tenant = Guid.NewGuid();
        var key = Key();
        var staged = await store.StageAsync(new MemoryStream(PdfBytes()), default);

        await store.CommitAsync(staged, tenant, key, default);

        var path = store.PathFor(tenant, key);
        Assert.StartsWith(Path.GetFullPath(store.Root) + Path.DirectorySeparatorChar, path);
        Assert.Contains(tenant.ToString(), path);
        Assert.Equal(PdfBytes(), await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.EnumerateFiles(store.Root, "*", SearchOption.AllDirectories));   // staging copy is gone
    }

    [Fact]
    public async Task Discarding_a_staged_file_removes_it()
    {
        var store = Store();
        var staged = await store.StageAsync(new MemoryStream(PdfBytes()), default);

        await store.DiscardAsync(staged);

        Assert.Empty(Directory.EnumerateFiles(store.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Deleting_a_committed_file_removes_it_and_deleting_it_again_is_not_an_error()
    {
        var store = Store();
        var tenant = Guid.NewGuid();
        var key = Key();
        await store.CommitAsync(await store.StageAsync(new MemoryStream(PdfBytes()), default), tenant, key, default);

        await store.DeleteAsync(tenant, key);
        await store.DeleteAsync(tenant, key);

        Assert.Empty(Directory.EnumerateFiles(store.Root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\x")]
    [InlineData("/etc/passwd")]
    [InlineData("a/b")]
    [InlineData("not-a-uuid/not-a-uuid")]
    [InlineData("")]
    public async Task A_storage_key_that_is_not_one_the_database_issues_is_refused_before_any_path_is_built(string key)
    {
        var store = Store();
        var staged = await store.StageAsync(new MemoryStream(PdfBytes()), default);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.CommitAsync(staged, Guid.NewGuid(), key, default));
        Assert.Throws<ArgumentException>(() => store.PathFor(Guid.NewGuid(), key));
    }

    [Fact]
    public async Task A_staging_id_that_is_not_one_the_store_issued_is_refused()
    {
        var store = Store();

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            store.CommitAsync(new StagedFile("../../x", 1, "00"), Guid.NewGuid(), Key(), default));
    }

    [Fact]
    public void The_root_may_not_sit_inside_the_application_content()
    {
        var app = Path.Combine(_tmp, "app");
        Directory.CreateDirectory(app);

        Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore(Path.Combine(app, "wwwroot", "uploads"), app));
        Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore(app, app));
    }

    [Fact]
    public void The_root_must_be_an_absolute_path()
    {
        Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore("relative/uploads", Path.Combine(_tmp, "app")));
    }
}
