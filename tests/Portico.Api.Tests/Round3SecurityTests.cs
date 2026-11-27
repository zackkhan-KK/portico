// W2.2 + 011 round 3, security (docs/reviews/W2.2-round3.md item 7) and the IPv6 note of item 2.
//   2 (ip)   ip_hash hashes an IPv6 address at its /64: an address a visitor can change at will within a /64 must not make a fresh quota every time.
//   7.2      the ZIP central directory must END exactly where the end record begins (offset + size == recordAt): no hidden bytes between them.
//   7.4      a body deadline wherever a body is declared (ContentLength != 0, or Transfer-Encoding present), whatever the method.
//   7.6      the storage root's owner is checked on a probe FILE this process creates, not only on the directory.
//   7.7      the reconcile pass is capped per run.
//   7.8      docx hyperlinks to http(s) pages are allowed (they open nothing by themselves); every other external target is not.
//   7.1      the cap is 256 KB on EVERY request; only [RequestSizeLimit] on the form page raises it.
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round3SecurityTests(PorticoFixture fx) : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "portico-r3-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }

    private const string Secret = "0123456789abcdef0123456789abcdef";

    // ---- the IPv6 /64 ----------------------------------------------------------------

    [Fact]
    public void Two_addresses_in_one_IPv6_slash_64_hash_the_same_and_another_slash_64_does_not()
    {
        var tenant = Guid.NewGuid();
        var a = IpHasher.Hash(Secret, tenant, "2001:db8:1:2:aaaa:bbbb:cccc:dddd");
        var b = IpHasher.Hash(Secret, tenant, "2001:db8:1:2:1111:2222:3333:4444");
        var otherNet = IpHasher.Hash(Secret, tenant, "2001:db8:1:3:aaaa:bbbb:cccc:dddd");

        Assert.Equal(a, b);
        Assert.NotEqual(a, otherNet);
    }

    [Fact]
    public void An_IPv4_address_is_hashed_whole()
    {
        var tenant = Guid.NewGuid();
        Assert.NotEqual(IpHasher.Hash(Secret, tenant, "203.0.113.7"), IpHasher.Hash(Secret, tenant, "203.0.113.8"));
        Assert.Equal(IpHasher.Hash(Secret, tenant, "203.0.113.7"), IpHasher.Hash(Secret, tenant, "203.0.113.7"));
    }

    // ---- the ZIP directory ends where the end record begins ----------------------------------------------------------------

    [Fact]
    public void A_zip_with_bytes_between_the_directory_and_the_end_record_is_not_vouched_for()
    {
        // One honest header, then 40 bytes of anything, then an end record that names the header and is otherwise sound: the directory does not
        // END at the record, so there is a hole the walk never looked at.
        var header = new byte[46];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x02014B50);
        var gap = new byte[40];
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), 0);
        var bytes = header.Concat(gap).Concat(eocd).ToArray();

        Assert.False(ZipCentralDirectory.TryReadEntryCount(new MemoryStream(bytes), out _));
    }

    // ---- docx hyperlinks ----------------------------------------------------------------

    private static byte[] Docx(string relationship)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text) { using var s = zip.CreateEntry(name).Open(); s.Write(Encoding.UTF8.GetBytes(text)); }
            Add("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
            Add("word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>");
            Add("word/_rels/document.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" + relationship + "</Relationships>");
        }
        return ms.ToArray();
    }

    private const string Docx2 = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    [Theory]
    [InlineData("http://www.example.com/page")]
    [InlineData("https://example.com/a?b=c#d")]
    public void A_hyperlink_to_a_web_page_is_allowed_in_a_docx(string target)
    {
        var rel = $"<Relationship Id=\"r1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink\" Target=\"{target}\" TargetMode=\"External\"/>";

        Assert.Equal(Docx2, FileSniffer.Sniff(new MemoryStream(Docx(rel))));
    }

    [Theory]
    [InlineData("hyperlink", "file:///etc/passwd")]
    [InlineData("hyperlink", "javascript:alert(1)")]
    [InlineData("hyperlink", "\\\\attacker\\share\\x")]
    [InlineData("hyperlink", "ftp://example.com/x")]
    [InlineData("attachedTemplate", "https://example.com/t.dotm")]       // a TEMPLATE fetched from the web is never allowed, however it is spelled
    [InlineData("oleObject", "https://example.com/x")]
    [InlineData("hyperlink", "mailto:a@example.com")]
    public void Every_other_external_target_is_still_refused(string kind, string target)
    {
        var rel = $"<Relationship Id=\"r1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/{kind}\" Target=\"{System.Net.WebUtility.HtmlEncode(target)}\" TargetMode=\"External\"/>";

        Assert.Null(FileSniffer.Sniff(new MemoryStream(Docx(rel))));
    }

    // ---- the cap on every request ----------------------------------------------------------------

    private sealed class Limit(long? value) : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly { get; set; }
        public long? MaxRequestBodySize { get; set; } = value;
    }

    [Theory]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("application/json")]
    [InlineData(null)]
    public void Every_request_is_capped_at_256_KB_multipart_included(string? contentType)
    {
        var context = new DefaultHttpContext();
        if (contentType is not null) context.Request.ContentType = contentType;
        var feature = new Limit(30_000_000);
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(feature);

        PublicIntakePipeline.LimitEveryBody(context);

        Assert.Equal(256L * 1024, feature.MaxRequestBodySize);
    }

    // ---- the body deadline wherever a body is declared ----------------------------------------------------------------

    private sealed class Stalled : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static DefaultHttpContext Request(string method, long? contentLength, bool chunked)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/api/staff/anything";
        context.Request.Body = new Stalled();
        context.Request.ContentLength = contentLength;
        if (chunked) context.Request.Headers.TransferEncoding = "chunked";
        context.Response.Body = new MemoryStream();
        var services = new ServiceCollection();
        services.AddSingleton(DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        services.AddLogging();
        context.RequestServices = services.BuildServiceProvider();
        return context;
    }

    [Theory]
    [InlineData("POST", 100L, false)]
    [InlineData("PUT", 100L, false)]
    [InlineData("PATCH", 100L, false)]
    [InlineData("DELETE", 100L, false)]
    [InlineData("GET", 100L, false)]
    [InlineData("DELETE", null, true)]
    [InlineData("GET", null, true)]
    public async Task A_stalled_body_is_cut_at_the_deadline_whatever_the_method_when_a_body_is_declared(string method, long? length, bool chunked)
    {
        var context = Request(method, length, chunked);
        var started = DateTime.UtcNow;

        await PublicIntakePipeline.AnswerTooLargeAsync(context, async () =>
        {
            try { await context.Request.Body.ReadAsync(new byte[8], context.RequestAborted); }
            catch (Exception) { context.Response.StatusCode = 400; }
        }, bodyDeadline: TimeSpan.FromMilliseconds(150));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
    }

    [Fact]
    public async Task A_request_that_declares_no_body_is_left_alone()
    {
        var context = Request("GET", 0, false);

        await PublicIntakePipeline.AnswerTooLargeAsync(context, () => { context.Response.StatusCode = 200; return Task.CompletedTask; }, bodyDeadline: TimeSpan.FromMilliseconds(50));

        Assert.IsType<Stalled>(context.Request.Body);               // not wrapped: nothing was declared
        Assert.Equal(200, context.Response.StatusCode);
    }

    // ---- the probe file ----------------------------------------------------------------

    [Fact]
    public void A_probe_file_this_process_creates_must_be_owned_by_it_or_startup_stops()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_tmp, "root"));
        File.SetUnixFileMode(Path.Combine(_tmp, "root"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // The directory says "mine" (1000) but a file made in it is reported as somebody else's (4242): the owner check that only looked at the
        // directory would have passed; the probe does not.
        var ex = Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore(Path.Combine(_tmp, "root"), Path.Combine(_tmp, "app"),
            ownerOf: path => Path.GetFileName(path).StartsWith(".probe-", StringComparison.Ordinal) ? 4242u : 1000u, effectiveUser: () => 1000u));

        Assert.Contains("probe", ex.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_tmp, "root"), ".probe-*"));        // and it cleaned up after itself
    }

    [Fact]
    public void The_probe_file_leaves_nothing_behind_when_all_is_well()
    {
        if (OperatingSystem.IsWindows()) return;
        _ = new LocalDiskAttachmentStore(Path.Combine(_tmp, "ok"), Path.Combine(_tmp, "app"));
        Assert.Empty(Directory.GetFiles(Path.Combine(_tmp, "ok"), ".probe-*"));
    }

    // ---- the reconcile cap ----------------------------------------------------------------

    [Fact]
    public async Task One_reconcile_run_looks_at_no_more_files_than_its_cap_and_the_next_run_goes_on()
    {
        // Its own store and sweep (a temporary root), so no other test's old files use up the cap.
        var store = new LocalDiskAttachmentStore(Path.Combine(_tmp, "capstore"), Path.Combine(_tmp, "app"));
        var sweep = new UploadSweep(fx.Factory.Services.GetRequiredService<Portico.Api.Infrastructure.Db.ScannerDbFactory>(), store, Microsoft.Extensions.Logging.Abstractions.NullLogger<UploadSweep>.Instance) { ReconcileFileLimit = 3 };
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Cap Town') returning id", new { slug = $"cap-{Guid.NewGuid():N}"[..14] });
        var paths = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
            var path = store.PathFor(tenant, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, AttachmentUnitTests.PdfBytes());
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(5));
            paths.Add(path);
        }

        var first = await sweep.RunOnceAsync(default);

        Assert.Equal(4, paths.Count(File.Exists));                       // three of seven went
        Assert.Equal(3, first.OrphanFilesDeleted);
        await sweep.RunOnceAsync(default);
        await sweep.RunOnceAsync(default);
        Assert.Empty(paths.Where(File.Exists));                          // later runs finish the job
    }
}
