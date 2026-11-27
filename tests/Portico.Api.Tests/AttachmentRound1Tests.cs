// W2.2 round 1 (docs/reviews/W2.2-round1.md), the checks that need no database. Numbers are that file's.
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class AttachmentRound1Tests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "portico-w22r1-" + Guid.NewGuid().ToString("N"));
    public AttachmentRound1Tests() => Directory.CreateDirectory(_tmp);
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }

    private static string? Sniff(byte[] bytes)
    {
        using var s = new MemoryStream(bytes);
        return FileSniffer.Sniff(s);
    }

    private static byte[] ZipOf(IEnumerable<(string Name, string Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (name, content) in entries)
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write(name == "[Content_Types].xml" ? DocxFixtures.ContentTypesXml : content);
        return ms.ToArray();
    }

    // ---- 4: the central directory is looked at BEFORE a ZipArchive is built ----------------------------------------------------------------

    [Fact]
    public void A_zip_declaring_more_than_2000_entries_is_refused_before_any_archive_is_opened()
    {
        var many = ZipOf(Enumerable.Range(0, 2500).Select(i => ($"f{i}.txt", "x")).Append(("[Content_Types].xml", "<x/>")).Append(("word/document.xml", "<x/>")));

        Assert.Null(Sniff(many));
        Assert.True(ZipCentralDirectory.TryReadEntryCount(many, out var count));
        Assert.True(count > 2000);                                     // walked from the directory, no archive built; the walk stops one past the limit
    }

    [Fact]
    public void The_entry_count_comes_from_the_end_record_and_a_file_with_no_end_record_is_not_a_zip()
    {
        Assert.False(ZipCentralDirectory.TryReadEntryCount(Encoding.ASCII.GetBytes("PK\u0003\u0004 not really"), out _));
        Assert.False(ZipCentralDirectory.TryReadEntryCount([], out _));
    }

    [Fact]
    public void A_zip_whose_end_record_lies_about_its_count_is_still_just_not_this_type_never_an_exception()
    {
        var bytes = ZipOf([("[Content_Types].xml", "<x/>"), ("word/document.xml", "<x/>")]);
        // Corrupt the entry count in the end-of-central-directory record (the last 22 bytes, count at offset 10).
        bytes[^12] = 0xFF; bytes[^11] = 0xFF;
        bytes[^14] = 0xFF; bytes[^13] = 0xFF;

        Assert.Null(Sniff(bytes));
    }

    [Theory]
    [InlineData(1)] [InlineData(7)] [InlineData(21)] [InlineData(40)]
    public void A_truncated_docx_is_not_this_type_and_throws_nothing(int cut)
    {
        var good = ZipOf([("[Content_Types].xml", "<x/>"), ("word/document.xml", "<x/>")]);

        Assert.Null(Sniff(good[..^cut]));
    }

    [Fact]
    public void A_zip_with_a_hostile_central_directory_offset_is_not_this_type()
    {
        var bytes = ZipOf([("[Content_Types].xml", "<x/>"), ("word/document.xml", "<x/>")]);
        bytes[^6] = 0xFF; bytes[^5] = 0xFF; bytes[^4] = 0xFF; bytes[^3] = 0x7F;   // central directory "offset" far past the end

        Assert.Null(Sniff(bytes));
    }

    // ---- 5: what makes a docx a docx ----------------------------------------------------------------

    private static (string, string) ContentTypes() => ("[Content_Types].xml", "<Types/>");

    [Fact]
    public void A_real_looking_docx_needs_word_document_xml_not_just_any_word_part()
    {
        Assert.Equal(AttachmentUnitTests.Docx, Sniff(ZipOf([ContentTypes(), ("word/document.xml", "<w/>")])));
        Assert.Null(Sniff(ZipOf([ContentTypes(), ("word/styles.xml", "<w/>")])));
    }

    [Fact]
    public void A_docx_carrying_a_macro_project_is_refused()
    {
        Assert.Null(Sniff(ZipOf([ContentTypes(), ("word/document.xml", "<w/>"), ("word/vbaProject.bin", "x")])));
    }

    [Theory]
    [InlineData("word/_rels/document.xml.rels", "<Relationship Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/attachedTemplate\" Target=\"https://evil.example/t.dotm\" TargetMode=\"External\"/>")]
    [InlineData("word/_rels/settings.xml.rels", "<Relationship Target=\"http://evil.example/x\" TargetMode=\"External\"/>")]
    public void A_docx_with_an_external_relationship_is_refused(string part, string body)
    {
        Assert.Null(Sniff(ZipOf([ContentTypes(), ("word/document.xml", "<w/>"), (part, body)])));
    }

    [Fact]
    public void A_docx_with_only_internal_relationships_is_accepted()
    {
        var rels = "<Relationships><Relationship Id=\"r1\" Target=\"styles.xml\"/></Relationships>";

        Assert.Equal(AttachmentUnitTests.Docx, Sniff(ZipOf([ContentTypes(), ("word/document.xml", "<w/>"), ("word/_rels/document.xml.rels", rels)])));
    }

    // ---- 7: the stored hash of an address is keyed ----------------------------------------------------------------

    [Fact]
    public void The_ip_hash_is_an_HMAC_under_a_server_secret_not_a_bare_hash_of_the_address()
    {
        var tenant = Guid.NewGuid();
        var a = IpHasher.Hash("secret-one-secret-one-secret-one", tenant, "203.0.113.9");
        var b = IpHasher.Hash("secret-two-secret-two-secret-two", tenant, "203.0.113.9");
        var plain = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(tenant + "|203.0.113.9"))).ToLowerInvariant();

        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.NotEqual(a, b);                                         // a different secret gives a different hash: it is keyed
        Assert.NotEqual(plain, a);                                     // and it is not the old unsalted SHA-256
        Assert.Equal(a, IpHasher.Hash("secret-one-secret-one-secret-one", tenant, "203.0.113.9"));   // deterministic, so it can count
        Assert.NotEqual(a, IpHasher.Hash("secret-one-secret-one-secret-one", Guid.NewGuid(), "203.0.113.9"));   // per tenant
    }

    [Fact]
    public void A_short_secret_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => IpHasher.RequireSecret("too short"));
        Assert.Throws<InvalidOperationException>(() => IpHasher.RequireSecret(null));
        Assert.Equal("a-secret-that-is-long-enough-32-chars", IpHasher.RequireSecret("a-secret-that-is-long-enough-32-chars"));
    }

    // ---- 8: a cut file name never splits a surrogate pair ----------------------------------------------------------------

    [Fact]
    public void A_long_name_cut_across_an_emoji_stays_valid_unicode()
    {
        var name = new string('a', 98) + "\U0001F600" + new string('b', 50) + ".pdf";

        var clean = FileNames.Sanitize(name);

        new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(clean);        // throws on a lone surrogate
        Assert.True(clean.Length <= FileNames.MaxLength);
        Assert.EndsWith(".pdf", clean);
    }

    // ---- 1 and 3: the size guard depends on the content type, and an over-limit body is a 413 ----------------------------------------------------------------

    private static AuthorizationFilterContext Context(long? length, string contentType)
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        http.Request.Method = "POST";
        http.Request.Path = "/register/x";
        http.Request.ContentType = contentType;
        http.Request.ContentLength = length;
        return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
    }

    [Fact]
    public void A_5_MB_urlencoded_body_is_a_413_because_a_form_without_files_never_needs_more_than_256_KB()
    {
        var context = Context(5 * 1024 * 1024, "application/x-www-form-urlencoded");

        new RequestTooLargeGuardAttribute(FormModelLimit).OnAuthorization(context);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ContentResult>(context.Result).StatusCode);
    }

    [Fact]
    public void The_same_5_MB_as_multipart_is_allowed_because_that_is_what_files_look_like()
    {
        var context = Context(5 * 1024 * 1024, "multipart/form-data; boundary=x");

        new RequestTooLargeGuardAttribute(FormModelLimit).OnAuthorization(context);

        Assert.Null(context.Result);
    }

    [Fact]
    public void Multipart_has_its_own_ceiling_too()
    {
        var context = Context(FormModelLimit + 1, "multipart/form-data; boundary=x");

        new RequestTooLargeGuardAttribute(FormModelLimit).OnAuthorization(context);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, Assert.IsType<ContentResult>(context.Result).StatusCode);
    }

    private static long FormModelLimit => Portico.Api.Pages.Register.FormModel.PostLimitBytes;

    [Fact]
    public void The_framework_form_limits_are_tight_a_value_is_64_KB_and_there_are_few_multipart_headers()
    {
        var services = new ServiceCollection().AddOptions().AddLogging().AddDataProtection().Services;
        services.AddPorticoWeb();

        var form = services.BuildServiceProvider().GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Features.FormOptions>>().Value;

        Assert.Equal(256, form.ValueCountLimit);
        Assert.Equal(64 * 1024, form.ValueLengthLimit);
        Assert.Equal(16, form.MultipartHeadersCountLimit);
        Assert.Equal(8 * 1024, form.MultipartHeadersLengthLimit);
        Assert.Equal(128, form.MultipartBoundaryLengthLimit);
    }

    [Fact]
    public void A_request_timeout_of_five_minutes_is_configured_and_its_middleware_is_in_the_pipeline_without_touching_Program()
    {
        var services = new ServiceCollection().AddOptions().AddLogging().AddDataProtection().Services;
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Testing" });   // the pipeline reads the environment (the deadline is required outside Development and Testing)
        services.AddPorticoWeb();
        var sp = services.BuildServiceProvider();

        var timeouts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Timeouts.RequestTimeoutOptions>>().Value;

        Assert.Equal(TimeSpan.FromMinutes(5), timeouts.DefaultPolicy!.Timeout);
        Assert.Contains(sp.GetServices<IStartupFilter>(), f => f is PublicIntakePipeline);
    }

    [Fact]
    public async Task A_body_that_trips_the_servers_own_limit_mid_read_becomes_a_413_page_for_html_and_JSON_for_the_api()
    {
        foreach (var (path, expectJson) in new[] { ("/register/commercial_registration", false), ("/api/public/submissions", true) })
        {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.Response.Body = new MemoryStream();
            var services = new ServiceCollection();
            services.AddSingleton(_ => DesignTokens.LoadEmbedded());
            services.AddSingleton<SiteAssets>();
            services.AddLogging();
            context.RequestServices = services.BuildServiceProvider();

            await PublicIntakePipeline.AnswerTooLargeAsync(context, async () =>
            {
                await Task.CompletedTask;
                throw new Microsoft.AspNetCore.Http.BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
            });

            context.Response.Body.Position = 0;
            var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
            Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
            if (expectJson) Assert.Contains("payload_too_large", text); else Assert.Contains("too large", text);
        }
    }

    [Fact]
    public async Task Any_other_bad_request_exception_keeps_its_own_status_and_is_not_dressed_up_as_a_413()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();

        await PublicIntakePipeline.AnswerTooLargeAsync(context, () => throw new Microsoft.AspNetCore.Http.BadHttpRequestException("bad", StatusCodes.Status400BadRequest));

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    // ---- 6 and 19: the storage root ----------------------------------------------------------------

    [Fact]
    public void On_unix_a_root_that_is_group_or_world_accessible_stops_startup()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(_tmp, "loose");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

        var ex = Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore(root, Path.Combine(_tmp, "app")));

        Assert.Contains("0700", ex.Message);
    }

    [Fact]
    public void A_root_the_store_creates_itself_is_0700_and_one_already_0700_is_accepted()
    {
        if (OperatingSystem.IsWindows()) return;
        var fresh = new LocalDiskAttachmentStore(Path.Combine(_tmp, "fresh"), Path.Combine(_tmp, "app"));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(fresh.Root));

        var again = new LocalDiskAttachmentStore(Path.Combine(_tmp, "fresh"), Path.Combine(_tmp, "app"));
        Assert.Equal(fresh.Root, again.Root);
    }

    private static IHost Host(string environment, string? root, string? ipSecret = "an-ip-hash-secret-of-at-least-32-chars",
        string? clamd = "tcp://clamd.internal:3310", string? bodyDeadline = "300")
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions { EnvironmentName = environment });
        if (root is not null) builder.Configuration["Attachments:RootPath"] = root;
        if (ipSecret is not null) builder.Configuration["Attachments:IpHashKey"] = ipSecret;
        if (clamd is not null) builder.Configuration["Scanner:Clamd:Endpoint"] = clamd;
        if (bodyDeadline is not null) builder.Configuration["Intake:BodyDeadlineSeconds"] = bodyDeadline;
        builder.WebHost.UseUrls("http://127.0.0.1:0");                 // these hosts START: a port of their own, never the default one
        builder.Host.UseDefaultServiceProvider(o => { o.ValidateScopes = false; o.ValidateOnBuild = false; });   // Development validates the container; this one holds only what a start needs
        builder.Services.AddDataProtection();
        // The hosted worker needs data sources to be CONSTRUCTED; these never connect (the worker is off in these hosts, and its first pass is minutes away).
        builder.Services.AddSingleton(Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none"));
        builder.Configuration["ConnectionStrings:Scanner"] = "Host=127.0.0.1;Port=1;Database=none;Username=portico_scanner;Password=none";
        builder.Configuration["Scanner:Worker:Enabled"] = "false";
        builder.Services.AddPorticoScannerDataSource();
        builder.Services.AddPorticoWeb();
        return builder.Build();
    }

    [Fact]
    public async Task In_Production_with_no_storage_root_the_host_will_not_start()
    {
        using var host = Host("Production", root: null);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Attachments:RootPath", Flatten(ex));
    }

    [Fact]
    public async Task In_Production_with_no_ip_hash_secret_the_host_will_not_start()
    {
        using var host = Host("Production", Path.Combine(_tmp, "prod-a"), ipSecret: null);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Attachments:IpHashKey", Flatten(ex));
    }

    [Fact]
    public async Task In_Production_with_the_root_and_the_secret_set_it_starts()
    {
        using var host = Host("Production", Path.Combine(_tmp, "prod-b"));

        await host.StartAsync();
        await host.StopAsync();
    }

    // The two settings W6's deploy proofs found missing without a refusal: where the scanner is, and how long a body may take. A default for either is a deploy that
    // looks configured and is not (a clamd on this machine's loopback that is not there, so every file is "not checked"; a 300 s hold on every upload nobody chose).
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Outside_Development_and_Testing_a_missing_clamd_endpoint_stops_the_host_and_names_the_key(string environment)
    {
        using var host = Host(environment, Path.Combine(_tmp, $"clamd-{environment}"), clamd: null);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Scanner:Clamd:Endpoint", Flatten(ex));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Outside_Development_and_Testing_a_missing_body_deadline_stops_the_host_and_names_the_key(string environment)
    {
        using var host = Host(environment, Path.Combine(_tmp, $"deadline-{environment}"), bodyDeadline: null);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Intake:BodyDeadlineSeconds", Flatten(ex));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("  ")]
    [InlineData("3601")]            // more than an hour for one body is not a deadline
    [InlineData("86400")]
    public async Task A_body_deadline_that_is_not_a_positive_number_of_seconds_of_at_most_an_hour_stops_a_production_host_too(string value)
    {
        using var host = Host("Production", Path.Combine(_tmp, $"deadline-bad-{Math.Abs(value.GetHashCode())}"), bodyDeadline: value);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Intake:BodyDeadlineSeconds", Flatten(ex));
    }

    [Fact]
    public async Task A_body_deadline_of_exactly_an_hour_is_accepted()
    {
        using var host = Host("Production", Path.Combine(_tmp, "deadline-3600"), bodyDeadline: "3600");

        await host.StartAsync();
        await host.StopAsync();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task In_Development_and_Testing_neither_setting_is_required(string environment)
    {
        using var host = Host(environment, Path.Combine(_tmp, $"dev-{environment}"), clamd: null, bodyDeadline: null);

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task There_is_never_a_temp_directory_fallback_outside_Development_and_Testing()
    {
        foreach (var env in new[] { "Production", "Staging" })
        {
            using var host = Host(env, root: null);
            await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());
        }
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) parts.Add(e.Message);
        return string.Join(" | ", parts);
    }
}
