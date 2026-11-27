// W2.8: the scanner's startup canary. clamd only says FOUND for a password-protected PDF when AlertEncrypted is on (and PDF scanning is on); without it the daemon answers OK
// and the scanner would release a file nobody could read. So at start the scanner streams a tiny generated password-protected PDF to clamd and refuses to start unless clamd calls it
// an encrypted document. The check is the same ScannerStartupCheck the process runs first (before any database connection), built here on its own.
//   * outside Development and Testing it always runs, and a setting that says otherwise relaxes nothing;
//   * in Development and Testing it runs only when asked for (Scanner:Clamd:EncryptedCanary=true), so the rigs and tests that have no real clamd still start;
//   * the only way through is clamd saying that a document is an ENCRYPTED one (a FOUND of another kind proves nothing about the option);
//   * an unreachable clamd, an OK, an error and a size-exceeded reply all refuse, with the reason in the exception (RunAsync puts it on stderr and exits 1).
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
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

    private const string EncryptedFound = "stream: Heuristics.Encrypted.PDF FOUND";

    [Fact]
    public void The_canary_is_a_small_PDF_the_applications_own_sniffer_calls_encrypted()
    {
        var bytes = ScanCanary.EncryptedPdf();

        using var stream = new MemoryStream(bytes);
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(bytes, 0, 5));
        Assert.True(bytes.Length < 2048);
        Assert.True(FileSniffer.IsEncryptedPdf(stream));
        Assert.Equal(FileSniffer.Pdf, FileSniffer.Sniff(stream));
        Assert.Equal(bytes, ScanCanary.EncryptedPdf());                // the same bytes every time: no run-to-run difference to explain a verdict by
    }

    [Fact]
    public async Task Outside_Development_and_Testing_the_scanner_starts_when_clamd_calls_the_canary_an_encrypted_PDF_and_was_sent_exactly_the_canary()
    {
        using var clamd = new FakeClamd { ReplyText = EncryptedFound };

        var thrown = await StartAsync("Production", clamd.Endpoint);

        Assert.Null(thrown);
        Assert.Equal(1, clamd.Connections);
        Assert.Equal(ScanCanary.EncryptedPdf(), clamd.LastPayload);
    }

    [Fact]
    public async Task Outside_Development_and_Testing_the_scanner_refuses_to_start_when_clamd_answers_OK_and_says_which_clamd_settings_to_check()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };

        var thrown = await StartAsync("Production", clamd.Endpoint);

        var ex = Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains("AlertEncrypted", ex.Message);
        Assert.Contains("ScanPDF", ex.Message);
        Assert.Contains("stream: OK", ex.Message);                     // what clamd actually said
    }

    [Theory]
    [InlineData("stream: Eicar-Test-Signature FOUND")]                // a FOUND of another kind says nothing about the encrypted-document option
    [InlineData("INSTREAM size limit exceeded. ERROR")]
    [InlineData("stream: lstat() failed. ERROR")]
    [InlineData("")]
    public async Task Any_other_answer_refuses_too(string reply)
    {
        using var clamd = new FakeClamd { ReplyText = reply };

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
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };

        var thrown = await StartAsync("Production", clamd.Endpoint, ("Scanner:Clamd:EncryptedCanary", "false"));

        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal(1, clamd.Connections);
    }

    [Fact]
    public async Task In_Testing_the_canary_does_not_run_unless_asked_for_so_a_rig_without_clamd_still_starts()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };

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
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };

        var thrown = await StartAsync(environment, clamd.Endpoint, ("Scanner:Clamd:EncryptedCanary", "true"));

        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Equal(1, clamd.Connections);
    }
}
