// W2.8 and W2.9: the scanner's startup canaries. clamd only says FOUND for a password-protected PDF when AlertEncrypted is on (and PDF scanning, ScanPDF, is on), and for a
// password-protected zip (a Word document is one) when AlertEncrypted is on and archive scanning (ScanArchive) is on and AlertEncryptedArchive has not been turned off; otherwise it
// answers OK and the scanner would release a file nobody could read. So at start the scanner streams TWO tiny generated files, a password-protected PDF and a ZipCrypto zip, to clamd and
// refuses to start unless clamd calls each of them an encrypted document OF THE RIGHT KIND (the exact name, not any FOUND, and not any name that merely contains "Encrypted").
// The check is the same ScannerStartupCheck the process runs first (before any database connection), built here on its own.
//   * outside Development and Testing it always runs, and a setting that says otherwise relaxes nothing;
//   * in Development and Testing it runs only when asked for (Scanner:Clamd:EncryptedCanary=true), so the rigs and tests that have no real clamd still start;
//   * an unreachable clamd, an OK, an error and a size-exceeded reply all refuse, with the reason in the exception (RunAsync puts it on stderr and exits 1);
//   * the hosted services start in a fixed order: the check, then the role guard, then the worker (the worker must never run before the check has passed).
using System.Text;
using System.IO.Compression;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class ScannerCanaryTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Portico.Api";
        public string ContentRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "portico-canary-content");
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    /// <summary>Runs the scanner's startup check on its own against the endpoint; returns what it threw, or null when it let the process start.</summary>
    private static async Task<Exception?> StartAsync(string environment, string endpoint, params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["Attachments:RootPath"] = Path.Combine(Path.GetTempPath(), $"portico-canary-{Guid.NewGuid():N}"),
            ["Scanner:Clamd:Endpoint"] = endpoint,
            ["Scanner:Clamd:TimeoutSeconds"] = "3",
        };
        foreach (var (key, value) in settings) values[key] = value;
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddSingleton<IHostEnvironment>(new Env(environment));
        services.AddLogging();
        services.AddPorticoAttachmentStore();
        services.AddPorticoScanner();
        await using var provider = services.BuildServiceProvider();
        try
        {
            await new ScannerStartupCheck(provider, NullLogger<ScannerStartupCheck>.Instance).StartAsync(default);
            return null;
        }
        catch (Exception e) { return e; }
    }

    private const string PdfFound = "stream: Heuristics.Encrypted.PDF FOUND";
    private const string ZipFound = "stream: Heuristics.Encrypted.Zip FOUND";

    private static bool IsPdf(byte[] payload) => payload.AsSpan().StartsWith("%PDF-"u8);

    /// <summary>A clamd that answers the PDF canary with one text and the zip canary with another (anything else is OK).</summary>
    private static FakeClamd Clamd(string forPdf, string forZip) => new() { ReplyFor = b => IsPdf(b) ? forPdf : b.AsSpan().StartsWith("PK"u8) ? forZip : "stream: OK" };

    [Fact]
    public void The_PDF_canary_is_a_small_PDF_the_applications_own_sniffer_calls_encrypted()
    {
        var bytes = ScanCanary.EncryptedPdf();

        using var stream = new MemoryStream(bytes);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytes, 0, 5));
        Assert.True(bytes.Length < 2048);
        Assert.True(FileSniffer.IsEncryptedPdf(stream));
        Assert.Equal(FileSniffer.Pdf, FileSniffer.Sniff(stream));
        Assert.Equal(bytes, ScanCanary.EncryptedPdf());                // the same bytes every time: no run-to-run difference to explain a verdict by
    }

    [Fact]
    public void The_archive_canary_is_a_tiny_ZipCrypto_zip_that_the_framework_and_the_central_directory_both_call_encrypted()
    {
        var bytes = ScanCanary.EncryptedZip();

        Assert.NotEmpty(bytes);
        Assert.True(bytes.Length < 1024);
        Assert.Equal(bytes, ScanCanary.EncryptedZip());                // the same bytes every time
        using var stream = new MemoryStream(bytes);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        {
            var entry = Assert.Single(zip.Entries);
            Assert.True(entry.IsEncrypted);                              // general-purpose flag bit 0, as the framework reads it
        }
        Assert.True(ZipCentralDirectory.TryReadEntryCount(stream, out var count, out var anyEncrypted));
        Assert.Equal(1, count);
        Assert.True(anyEncrypted);                                       // and as the application's own walk of the directory reads it
        Assert.Null(FileSniffer.Sniff(stream));                          // it is not a document the form accepts
    }

    // ---- starting ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Outside_Development_and_Testing_the_scanner_starts_when_clamd_calls_both_canaries_encrypted_and_was_sent_exactly_those_two_files()
    {
        using var clamd = Clamd(PdfFound, ZipFound);

        var thrown = await StartAsync("Production", clamd.Endpoint);

        Assert.Null(thrown);
        Assert.Equal(2, clamd.Connections);
        Assert.Equal([ScanCanary.EncryptedPdf(), ScanCanary.EncryptedZip()], clamd.Payloads.ToArray());
    }

    [Fact]
    public async Task The_scanner_refuses_to_start_when_clamd_answers_OK_to_the_PDF_canary_and_names_the_clamd_settings_and_what_clamd_said()
    {
        using var clamd = Clamd("stream: OK", ZipFound);

        var thrown = await StartAsync("Production", clamd.Endpoint);

        var ex = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("AlertEncrypted", ex.Message);
        Assert.Contains("ScanPDF", ex.Message);
        Assert.Contains("it said: stream: OK", ex.Message);
    }

    [Fact]
    public async Task The_scanner_refuses_to_start_when_clamd_answers_OK_to_the_archive_canary_even_though_the_PDF_canary_passed()
    {
        // ScanArchive no, or AlertEncryptedArchive no: PDFs are still caught and an encrypted Word document is not.
        using var clamd = Clamd(PdfFound, "stream: OK");

        var thrown = await StartAsync("Production", clamd.Endpoint);

        var ex = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("ScanArchive", ex.Message);
        Assert.Contains("AlertEncrypted", ex.Message);
        Assert.Contains("it said: stream: OK", ex.Message);
        Assert.Equal(2, clamd.Connections);                              // the PDF canary passed, so the archive canary was asked
    }

    [Theory]
    [InlineData("stream: Eicar-Test-Signature FOUND")]               // a FOUND of another kind says nothing about the encrypted-document option
    [InlineData("stream: Win.Trojan.Encrypted FOUND")]               // a non-heuristic name that merely contains "Encrypted"
    [InlineData("stream: Doc.Dropper.Encrypted.PDF FOUND")]          // contains "Encrypted.PDF" and is not the heuristic
    [InlineData("stream: Heuristics.Encrypted.Zip FOUND")]           // the right family, the wrong kind for a PDF
    [InlineData("stream: Heuristics.Encrypted.PDF FOUND and more")]  // not the reply, exactly
    [InlineData("Heuristics.Encrypted.PDF FOUND")]                   // not an answer to INSTREAM
    [InlineData("INSTREAM size limit exceeded. ERROR")]
    [InlineData("stream: lstat() failed. ERROR")]
    [InlineData("")]
    public async Task Any_other_answer_to_the_PDF_canary_refuses_too(string reply)
    {
        using var clamd = Clamd(reply, ZipFound);

        var thrown = await StartAsync("Production", clamd.Endpoint);

        Assert.IsType<InvalidOperationException>(thrown);
    }

    [Theory]
    [InlineData("stream: Win.Trojan.Encrypted FOUND")]
    [InlineData("stream: Heuristics.Encrypted.PDF FOUND")]           // the PDF kind, for the zip canary
    [InlineData("stream: Heuristics.Encrypted.Zip FOUND and more")]
    [InlineData("stream: Eicar-Test-Signature FOUND")]
    [InlineData("INSTREAM size limit exceeded. ERROR")]
    [InlineData("")]
    public async Task Any_other_answer_to_the_archive_canary_refuses_too(string reply)
    {
        using var clamd = Clamd(PdfFound, reply);

        var thrown = await StartAsync("Production", clamd.Endpoint);

        Assert.IsType<InvalidOperationException>(thrown);
    }

    [Fact]
    public async Task A_clamd_that_cannot_be_reached_refuses_the_start_and_says_so()
    {
        var thrown = await StartAsync("Production", FakeClamd.ClosedEndpoint());

        var ex = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("unreachable", ex.Message);
    }

    [Fact]
    public async Task A_setting_that_turns_the_canary_off_relaxes_nothing_outside_Development_and_Testing()
    {
        using var clamd = Clamd("stream: OK", "stream: OK");

        var thrown = await StartAsync("Production", clamd.Endpoint, ("Scanner:Clamd:EncryptedCanary", "false"));

        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal(1, clamd.Connections);
    }

    [Fact]
    public async Task In_Testing_the_canary_does_not_run_unless_asked_for_so_a_rig_without_clamd_still_starts()
    {
        using var clamd = Clamd("stream: OK", "stream: OK");

        var thrown = await StartAsync("Testing", clamd.Endpoint);

        Assert.Null(thrown);
        Assert.Equal(0, clamd.Connections);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task Where_the_canary_is_off_a_malformed_clamd_endpoint_still_stops_the_start_by_the_endpoint_check_alone(string environment)
    {
        // Outside Development and Testing the canary resolves the same endpoint, so the two checks overlap there; with the canary off, this line is the only one that does it.
        var thrown = await StartAsync(environment, "not-an-endpoint");

        var ex = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("Scanner:Clamd:Endpoint", ex.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task In_Development_and_Testing_it_runs_when_asked_for_and_then_refuses_an_OK(string environment)
    {
        using var clamd = Clamd("stream: OK", "stream: OK");

        var thrown = await StartAsync(environment, clamd.Endpoint, ("Scanner:Clamd:EncryptedCanary", "true"));

        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal(1, clamd.Connections);
    }

    // ---- the order the process starts in -------------------------------------------------------------------------------------------

    [Fact]
    public void The_scanner_process_starts_its_hosted_services_in_this_order_the_check_then_the_role_guard_then_the_worker_then_the_listener()
    {
        var root = Path.Combine(Path.GetTempPath(), $"portico-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var host = ScannerHost.Build([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:Scanner"] = "Host=127.0.0.1;Port=1;Database=none;Username=portico_scanner;Password=x",
            ["Attachments:RootPath"] = root,
            ["Scanner:Clamd:Endpoint"] = "tcp://127.0.0.1:1",
        }, "Testing");

        var order = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).Where(t => t.Namespace is not null && t.Namespace.StartsWith("Portico.Api")).ToList();

        Assert.Equal([typeof(ScannerStartupCheck), typeof(ScannerRoleGuard), typeof(ScanWorker), typeof(ScanWakeListener)], order);
    }

    [Fact]
    public void The_hosted_services_start_one_after_another_and_no_setting_can_start_them_together()
    {
        var root = Path.Combine(Path.GetTempPath(), $"portico-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var host = ScannerHost.Build([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:Scanner"] = "Host=127.0.0.1;Port=1;Database=none;Username=portico_scanner;Password=x",
            ["Attachments:RootPath"] = root,
            ["Scanner:Clamd:Endpoint"] = "tcp://127.0.0.1:1",
            ["servicesStartConcurrently"] = "true",                            // the host's own key (DOTNET_SERVICESSTARTCONCURRENTLY in the environment): what a deployment could ask for
        }, "Testing");

        var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HostOptions>>().Value;

        Assert.False(options.ServicesStartConcurrently);                          // the order above is only an order if each service has started before the next begins
    }
}
