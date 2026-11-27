// Gap 21f (supervisor decision, 27 Nov): a password-protected PDF is refused, failing closed (ClamAV cannot scan inside it, so it could never be released), and the applicant
// is told so plainly ON THE FILE FIELD, with what to do. Nothing of it is stored: no row, no intent, no file.
using System.Net;
using System.Text;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class EncryptedPdfTests(PorticoFixture fx)
{
    private const string Message = "This PDF is password-protected. Upload a copy without a password.";

    /// <summary>The shape of a standard-security-handler PDF where it matters here: an /Encrypt entry in the trailer (the file is otherwise well formed).</summary>
    private static byte[] Encrypted(string trailerTail = "/Encrypt 5 0 R /ID [<00><00>]") =>
        Encoding.ASCII.GetBytes($"%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\n5 0 obj\n<< /Filter /Standard /V 4 /R 4 /O (x) /U (y) /P -1 >>\nendobj\ntrailer\n<< /Root 1 0 R {trailerTail} >>\n%%EOF\n");

    private static FormField FileField() =>
        FormSchema.Parse("""{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":5,"max_bytes":1048576}]}]}""").Find("proof")!;

    private static AttachmentCheck Check(params byte[][] files) =>
        AttachmentChecker.Check(FileField(), [.. files.Select((b, i) => new IncomingFile($"doc{i}.pdf", b.Length, () => new MemoryStream(b)))]);

    [Fact]
    public void An_encrypted_PDF_is_refused_on_the_file_field_with_the_plain_message_and_nothing_is_accepted()
    {
        var check = Check(Encrypted());

        Assert.Empty(check.Accepted);
        var error = Assert.Single(check.Errors);
        Assert.Equal("proof", error.FieldKey);
        Assert.Contains(Message, error.Message);
        Assert.Contains("doc0.pdf", error.Message);                        // which file
    }

    [Theory]
    [InlineData("/Encrypt<< /Filter /Standard >>")]
    [InlineData("/Encrypt\n5 0 R")]
    [InlineData("/Encrypt[5 0 R]")]
    public void The_Encrypt_entry_is_found_however_it_is_followed(string tail) =>
        Assert.Contains(Message, Assert.Single(Check(Encrypted(tail)).Errors).Message);

    // ---- W2.7: a PDF name may be spelled with #xx escapes ("/Encr#79pt" IS /Encrypt to a reader), in any hex case --------------------------------------------------

    [Theory]
    [InlineData("/Encr#79pt 5 0 R")]                                  // one letter escaped
    [InlineData("/#45ncrypt 5 0 R")]                                  // the first letter escaped
    [InlineData("/Encryp#74 5 0 R")]                                  // the last letter escaped, then a space ends the name
    [InlineData("/E#6Ecrypt 5 0 R")]                                  // hex digits in upper case
    [InlineData("/E#6ecrypt 5 0 R")]                                  // the same escape in lower case
    [InlineData("/#45#6e#63#72#79#70#74 5 0 R")]                      // every letter escaped, lower case
    [InlineData("/#45#6E#63#72#79#70#74 5 0 R")]                      // every letter escaped, upper case
    [InlineData("/#45#6e#63#72#79#70#74>>")]                          // a delimiter ends the name
    [InlineData("/Encr#79pt<< /Filter /Standard >>")]
    [InlineData("/Encr#79pt\n5 0 R")]
    [InlineData("/Encrypt")]                                          // the name is the last thing in the file (the end of the file ends it)
    public void An_escaped_spelling_of_the_Encrypt_name_is_found_too(string tail)
    {
        var bytes = Encrypted(tail);
        if (tail == "/Encrypt") bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<< /Root 1 0 R " + tail);   // no byte after the name
        using var stream = new MemoryStream(bytes);

        Assert.True(FileSniffer.IsEncryptedPdf(stream), tail);
        Assert.Contains(Message, Assert.Single(Check(bytes).Errors).Message);
    }

    [Theory]
    [InlineData("/Encrypt#4Detadata false")]                          // decodes to /EncryptMetadata, another key
    [InlineData("/Encr#79ptMetadata false")]
    [InlineData("/Encrypt#20 5 0 R")]                                 // decodes to "Encrypt " (a name with a space in it), not /Encrypt
    [InlineData("/#45ncrypt#4d")]
    [InlineData("/Encr#7 5 0 R")]                                     // an escape cut short is not an escape: the name is what is written
    [InlineData("/Encr#zypt 5 0 R")]                                  // nor is a '#' with no two hex digits after it
    [InlineData("/Encrypts 5 0 R")]
    [InlineData("/Encryp#74s 5 0 R")]
    [InlineData("/Encryp 5 0 R")]
    public void A_name_that_decodes_to_something_other_than_Encrypt_is_not_it(string tail)
    {
        using var stream = new MemoryStream(Encrypted(tail));

        Assert.False(FileSniffer.IsEncryptedPdf(stream), tail);
        Assert.Single(Check(Encrypted(tail)).Accepted);
    }

    [Fact]
    public void An_escaped_Encrypt_name_is_found_wherever_it_falls_including_across_a_64_KB_read_boundary()
    {
        const string name = "/#45#6e#63#72#79#70#74";                   // 22 bytes: it can be cut at any of 21 places by a block edge
        for (var padding = 65500; padding < 65560; padding++)
        {
            var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n" + new string('x', padding) + "\ntrailer\n<< " + name + " 5 0 R >>\n%%EOF\n");
            using var stream = new MemoryStream(bytes);
            Assert.True(FileSniffer.IsEncryptedPdf(stream), $"missed at padding {padding}");
            Assert.Equal(0, stream.Position);
        }
    }

    [Fact]
    public void The_Encrypt_entry_is_found_wherever_it_falls_in_a_large_file_including_across_a_64_KB_read_boundary()
    {
        for (var padding = 65500; padding < 65560; padding++)      // the key's position sweeps across the first block boundary, whole or split
        {
            var bytes = Encoding.ASCII.GetBytes("%PDF-1.7\n" + new string('x', padding) + "\ntrailer\n<< /Encrypt 5 0 R >>\n%%EOF\n");
            using var stream = new MemoryStream(bytes);
            Assert.True(FileSniffer.IsEncryptedPdf(stream), $"missed at padding {padding}");
            Assert.Equal(0, stream.Position);                       // and the position is put back
        }
    }

    [Fact]
    public void A_PDF_that_is_not_encrypted_is_still_accepted_even_when_it_mentions_a_longer_key_that_starts_the_same_way()
    {
        var plain = AttachmentUnitTests.PdfBytes();
        var lookalike = Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog /EncryptMetadata false >>\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF\n");

        Assert.Single(Check(plain).Accepted);
        Assert.Single(Check(lookalike).Accepted);                          // /EncryptMetadata alone is not encryption
    }

    // ---- W2.8: a file that cannot be READ cannot be shown to be unencrypted, so it is refused (fail closed), never waved through ------------------------------------------------

    /// <summary>A seekable stream whose reads fail: the first <paramref name="healthyReads"/> reads work (the type sniff reads the header), the rest throw.</summary>
    private sealed class FailingStream(byte[] content, Func<Exception> failure, int healthyReads = 0, bool positionSetterFails = false, bool positionGetterFails = false) : Stream
    {
        private readonly MemoryStream _inner = new(content);
        private int _reads;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => positionGetterFails ? throw failure() : _inner.Position;
            set { if (positionSetterFails && _reads > healthyReads) throw failure(); _inner.Position = value; }
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { if (++_reads > healthyReads) throw failure(); return _inner.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { if (++_reads > healthyReads) throw failure(); return _inner.Read(buffer); }
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static TheoryData<string> ReadFailures => new() { "io", "not-supported", "disposed", "unauthorized", "invalid-operation", "argument" };

    private static Exception Failure(string kind) => kind switch
    {
        "io" => new IOException("the disk went away"),
        "not-supported" => new NotSupportedException(),
        "disposed" => new ObjectDisposedException("stream"),
        "unauthorized" => new UnauthorizedAccessException(),
        "invalid-operation" => new InvalidOperationException(),
        _ => new ArgumentException("bad read"),
    };

    [Theory]
    [MemberData(nameof(ReadFailures))]
    public void A_stream_that_cannot_be_read_is_taken_for_encrypted_not_for_clean(string kind)
    {
        using var stream = new FailingStream(AttachmentUnitTests.PdfBytes(), () => Failure(kind));

        Assert.True(FileSniffer.IsEncryptedPdf(stream));
    }

    [Theory]
    [MemberData(nameof(ReadFailures))]
    public void And_a_failure_to_put_the_position_back_afterwards_does_not_turn_that_into_an_exception_or_a_pass(string kind)
    {
        using var stream = new FailingStream(AttachmentUnitTests.PdfBytes(), () => Failure(kind), positionSetterFails: true);

        Assert.True(FileSniffer.IsEncryptedPdf(stream));
    }

    [Fact]
    public void A_stream_whose_position_cannot_even_be_read_is_taken_for_encrypted_too()
    {
        using var stream = new FailingStream(AttachmentUnitTests.PdfBytes(), () => new IOException("no position"), positionGetterFails: true);

        Assert.True(FileSniffer.IsEncryptedPdf(stream));
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " | exception: " + exception.Message)));
    }

    private const string UnreadableMessage = "We could not read this file. Try attaching it again.";

    [Fact]
    public void Through_the_checker_a_PDF_whose_second_read_fails_is_refused_as_unreadable_not_as_password_protected_and_not_accepted()
    {
        var bytes = AttachmentUnitTests.PdfBytes();
        var opens = 0;                                                      // the type sniff opens the file first (a healthy read), the encryption check opens it again (a failing one)
        Stream Open() => ++opens == 1 ? new MemoryStream(bytes) : new FailingStream(bytes, () => new IOException("the disk went away"));

        var check = AttachmentChecker.Check(FileField(), [new IncomingFile("doc.pdf", bytes.Length, Open)]);

        Assert.Empty(check.Accepted);
        var error = Assert.Single(check.Errors);
        Assert.Equal("proof", error.FieldKey);
        Assert.Contains(UnreadableMessage, error.Message);
        Assert.DoesNotContain("password", error.Message);                  // the visitor is not told something false about a file that was never read
    }

    [Fact]
    public void An_unreadable_file_is_logged_as_a_warning_that_names_no_file_and_carries_no_exception_text()
    {
        var bytes = AttachmentUnitTests.PdfBytes();
        var opens = 0;
        Stream Open() => ++opens == 1 ? new MemoryStream(bytes) : new FailingStream(bytes, () => new IOException("C:\\uploads\\jane-doe-tax-return.tmp is locked"));
        var log = new ListLogger();

        AttachmentChecker.Check(FileField(), [new IncomingFile("jane-doe-tax-return.pdf", bytes.Length, Open)], log);

        var line = Assert.Single(log.Lines);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, line.Level);
        Assert.DoesNotContain("jane", line.Message);                       // no file name
        Assert.DoesNotContain("tax", line.Message);
        Assert.DoesNotContain("locked", line.Message);                     // no exception message (it can carry a path)
        Assert.Contains("proof", line.Message);                            // the field, which is the form's own key and no one's data
        Assert.Contains("IOException", line.Message);                      // the kind of failure
    }

    [Fact]
    public void A_readable_file_logs_nothing_whether_or_not_it_is_encrypted()
    {
        var log = new ListLogger();

        AttachmentChecker.Check(FileField(), [new IncomingFile("a.pdf", 10, () => new MemoryStream(Encrypted()))], log);
        AttachmentChecker.Check(FileField(), [new IncomingFile("b.pdf", 10, () => new MemoryStream(AttachmentUnitTests.PdfBytes()))], log);

        Assert.Empty(log.Lines);
    }

    [Fact]
    public void CheckPdfEncryption_tells_a_password_from_a_read_failure_from_neither()
    {
        using var plain = new MemoryStream(AttachmentUnitTests.PdfBytes());
        using var encrypted = new MemoryStream(Encrypted());
        using var failing = new FailingStream(AttachmentUnitTests.PdfBytes(), () => new IOException("the disk went away"));

        Assert.Equal(FileSniffer.PdfEncryption.None, FileSniffer.CheckPdfEncryption(plain));
        Assert.Equal(FileSniffer.PdfEncryption.Encrypted, FileSniffer.CheckPdfEncryption(encrypted));
        Assert.Equal(FileSniffer.PdfEncryption.Unreadable, FileSniffer.CheckPdfEncryption(failing));
    }

    [Fact]
    public async Task Through_the_public_form_an_encrypted_PDF_is_a_400_with_the_message_on_the_file_field_and_nothing_is_stored()
    {
        var slug = $"enc-{Guid.NewGuid():N}"[..14];
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Town of Locks') returning id", new { slug });
            await db.ExecuteAsync("insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'docs', 1, 'Docs', true, @schema::jsonb)", new
            {
                tenant,
                schema = """{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":5,"max_bytes":1048576}]}]}""",
            });
        }
        var client = fx.ClientFor(slug);
        client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "198.51.100.99");
        var page = await RenderedForm.GetAsync(client, "/register/docs");

        var response = await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = "Locked Out" }, [new UploadPart("f.proof", "secret.pdf", Encrypted())]);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(Message, html);
        Assert.Contains("field-proof-error", html);                        // on the file field itself, not only in the summary
        await using var admin = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await admin.ExecuteScalarAsync<long>("select count(*) from submission where tenant_id = @tenant", new { tenant }));
        Assert.Equal(0, await admin.ExecuteScalarAsync<long>("select count(*) from submission_document where tenant_id = @tenant", new { tenant }));
        Assert.Equal(0, await admin.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant", new { tenant }));
        Assert.Empty(fx.Factory.Services.GetRequiredService<IAttachmentStore>().EnumerateTenantFiles(tenant));
    }
}
