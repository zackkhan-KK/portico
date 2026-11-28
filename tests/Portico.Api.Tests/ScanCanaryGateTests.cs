// W2.9 (pilot-blocking): the canaries do not only run at start. clamd can be restarted (a deploy, an upgrade, a crash) with AlertEncrypted off or the archive scanner off, and from that
// moment it answers OK to a file nobody can read. So the scanner asks again, with the same two generated files:
//   * at the start of every pass that has a document to scan, and before ANY document when the last answer is older than Scanner:Clamd:CanaryIntervalSeconds (an hour) or a clamd
//     connection failed since (a restart shows as one), and until it has passed AGAIN scanning is paused;
//   * a paused scanner records nothing as clean: each document it would have scanned stays pending, with a scan_failed audit row whose detail is "scan_paused: <why>" (one a minute,
//     the same pause the failure ledger always gave), and the reason is logged;
//   * when clamd answers the canaries correctly again, scanning resumes on its own;
//   * in Development and Testing the gate is off unless Scanner:Clamd:EncryptedCanary=true, so ordinary tests and rigs without clamd are unchanged.
// W2.9.1: a clean answer is only as good as the daemon that gave it. Within a batch the canary passed at the START, but the daemon that answers the batch may be a different one (behind a
// load balancer, during a rolling restart): so a batch's CLEAN verdicts are held back, not recorded, until the canaries pass AGAIN after the batch; if they do not, nothing from that
// batch is clean and its documents stay pending. (An INFECTED answer is recorded at once: a refusal is safe from any daemon.)
// A real ScanRunner, the real database and a FakeClamd that can change its mind (answer the canaries one way before a "restart" and another way after).
using System.Text;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ScanCanaryGateTests(PorticoFixture fx)
{
    private const string PdfFound = "stream: Heuristics.Encrypted.PDF FOUND";
    private const string ZipFound = "stream: Heuristics.Encrypted.Zip FOUND";

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Portico.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    /// <summary>A clock the test moves by hand (the gate reads elapsed time from TimeProvider, never from the wall clock).</summary>
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { lock (Lines) Lines.Add((logLevel, formatter(state, exception))); }
        public string All() { lock (Lines) return string.Join("\n", Lines.Select(l => $"{l.Level}: {l.Message}")); }
    }

    private static bool SameBytes(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    /// <summary>The state of "clamd" a test steers: with the option on it answers the canaries as a correctly configured daemon does and everything else OK; off, everything is OK.</summary>
    private sealed class Daemon
    {
        public volatile bool AlertEncrypted = true;
        public string Answer(byte[] payload) =>
            AlertEncrypted && SameBytes(payload, ScanCanary.EncryptedPdf()) ? PdfFound
            : AlertEncrypted && SameBytes(payload, ScanCanary.EncryptedZip()) ? ZipFound
            : "stream: OK";
    }

    private sealed record Rig(ScanRunner Runner, ScanCanaryGate Gate, ListLogger<ScanCanaryGate> GateLog, ClamdEndpointProvider Endpoint);

    private Rig NewRig(FakeClamd clamd, string environment = "Production", ManualTime? time = null, params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?> { ["Scanner:Clamd:CanaryIntervalSeconds"] = "3600" };
        foreach (var (key, value) in settings) values[key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var endpoint = new ClamdEndpointProvider(ClamdEndpoint.Parse(clamd.Endpoint, TimeSpan.FromSeconds(3), AttachmentRules.HardMaxBytes));
        var client = new ClamdClient(endpoint);
        var gateLog = new ListLogger<ScanCanaryGate>();
        var gate = new ScanCanaryGate(client, config, new Env(environment), gateLog, time);
        var runner = new ScanRunner(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), fx.Factory.Services.GetRequiredService<IAttachmentStore>(), client, new ScanFailureLedger(), config,
            NullLogger<ScanRunner>.Instance, gate);
        return new Rig(runner, gate, gateLog, endpoint);
    }

    private static byte[] CustomersFile(string name) => [.. ScanCanary.EncryptedPdf(), .. Encoding.ASCII.GetBytes($"% {name}\n")];

    private async Task<Guid> NewDocumentAsync(Guid tenant, byte[] content)
    {
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using var db = await fx.OpenPrivilegedAsync();
        var form = await db.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
        var submission = await db.ExecuteScalarAsync<Guid>("insert into submission (tenant_id, form_definition_id, form_version, data) values (@tenant, @form, 1, '{}') returning id", new { tenant, form });
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
        var id = await db.ExecuteScalarAsync<Guid>(
            """
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
            values (@tenant, @submission, 'proof.pdf', 'application/pdf', @size, @key, @sha, 'pending') returning id
            """, new { tenant, submission, size = content.Length, key, sha });
        var path = fx.Factory.Services.GetRequiredService<IAttachmentStore>().PathFor(tenant, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content);
        await Task.Delay(15);                                                   // distinct upload times: the queue is oldest first
        return id;
    }

    private async Task<Guid> NewTenantAsync()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Canary Town') returning id", new { s = $"cg-{Guid.NewGuid():N}"[..14] });
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select scan_status from submission_document where id = @id", new { id }) ?? "";
    }

    private async Task<List<(string Action, string Detail)>> AuditAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.QueryAsync<(string, string)>("select action, coalesce(after->>'detail', '') from audit_event where entity_id = @id order by id", new { id })).ToList();
    }

    private int CanaryConnections(FakeClamd clamd) => clamd.Payloads.Count(p => SameBytes(p, ScanCanary.EncryptedPdf()) || SameBytes(p, ScanCanary.EncryptedZip()));

    // ---- the gate ----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task While_clamd_answers_both_canaries_correctly_documents_are_scanned_and_cleared_as_before()
    {
        var daemon = new Daemon();
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var tenant = await NewTenantAsync();
        var id = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(1, pass.Clean);
        Assert.Equal("clean", await StatusAsync(id));
        Assert.Equal(4, CanaryConnections(clamd));                               // at the start of the pass (both kinds) and again after the batch, before its clean verdict is recorded (both kinds)
    }

    [Fact]
    public async Task A_clamd_restarted_with_the_option_off_between_passes_releases_nothing_the_next_pass_pauses_and_the_file_stays_pending()
    {
        var daemon = new Daemon();
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var tenant = await NewTenantAsync();
        var rig = NewRig(clamd);
        var before = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
        Assert.Equal(1, (await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant))).Clean);

        daemon.AlertEncrypted = false;                                           // "clamd was restarted with AlertEncrypted off": from here it says OK to the encrypted PDF below
        var encrypted = await NewDocumentAsync(tenant, CustomersFile("a password-protected file that got past the upload check"));
        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal("clean", await StatusAsync(before));
        Assert.Equal("pending", await StatusAsync(encrypted));                    // NOT clean
        Assert.Equal(0, pass.Clean);
        Assert.Equal(1, pass.Failed);
        var audit = await AuditAsync(encrypted);
        Assert.DoesNotContain(audit, a => a.Detail.Contains("stream: OK") && a.Action == "document.scan_status_set");
        var row = Assert.Single(audit, a => a.Action == "document.scan_failed");
        Assert.StartsWith("scan_paused:", row.Detail);
        Assert.DoesNotContain(clamd.Payloads, p => SameBytes(p, CustomersFile("a password-protected file that got past the upload check")));   // it was never even sent
        Assert.Contains("paused", rig.GateLog.All(), StringComparison.OrdinalIgnoreCase);                                                           // and the reason is logged
    }

    [Fact]
    public async Task A_clamd_connection_failure_inside_a_pass_makes_the_next_document_wait_for_a_fresh_canary()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        var first = await NewDocumentAsync(tenant, CustomersFile("first"));
        var second = await NewDocumentAsync(tenant, CustomersFile("second"));
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload =>
        {
            if (SameBytes(payload, CustomersFile("first"))) { daemon.AlertEncrypted = false; return ""; }   // the restart: this connection gets no answer, and the daemon is not the same after it
            return daemon.Answer(payload);
        };
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal("pending", await StatusAsync(first));
        Assert.Equal("pending", await StatusAsync(second));
        Assert.Equal(0, pass.Clean);
        Assert.StartsWith("scan_paused:", Assert.Single(await AuditAsync(second), a => a.Action == "document.scan_failed").Detail);
        Assert.Equal(3, CanaryConnections(clamd));                               // at the start of the pass (both) and again before the second document (the PDF canary failed, so the archive one was not asked)
    }

    [Fact]
    public async Task An_old_answer_is_not_trusted_even_inside_one_pass_the_canary_is_asked_again_once_the_interval_has_passed()
    {
        var daemon = new Daemon();
        var time = new ManualTime();
        var tenant = await NewTenantAsync();
        var first = await NewDocumentAsync(tenant, CustomersFile("first"));
        var second = await NewDocumentAsync(tenant, CustomersFile("second"));
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload =>
        {
            if (SameBytes(payload, CustomersFile("first"))) { time.Advance(TimeSpan.FromMinutes(61)); daemon.AlertEncrypted = false; return "stream: OK"; }   // a long pass: an hour goes by
            return daemon.Answer(payload);
        };
        var rig = NewRig(clamd, time: time);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        // W2.9.1: the daemon changed while the first document was being scanned (it said OK to a file it cannot read). That OK is held, and the canary after the batch fails, so it is NOT clean.
        Assert.Equal("pending", await StatusAsync(first));
        Assert.Equal("pending", await StatusAsync(second));                       // the second was not even sent: the answer was an hour old, the daemon had changed, and the new answer said so
        Assert.Equal(0, pass.Clean);
        Assert.StartsWith("scan_paused:", Assert.Single(await AuditAsync(second), a => a.Action == "document.scan_failed").Detail);
        Assert.StartsWith("scan_paused:", Assert.Single(await AuditAsync(first), a => a.Action == "document.scan_failed").Detail);
    }

    [Fact]
    public async Task Inside_the_interval_with_no_failure_the_canary_is_not_asked_again_for_every_document()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        for (var i = 0; i < 3; i++) await NewDocumentAsync(tenant, CustomersFile($"doc {i}"));
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(3, pass.Clean);
        Assert.Equal(4, CanaryConnections(clamd));                               // the start of the pass and ONE more after the batch (not one per document)
    }

    [Fact]
    public async Task When_clamd_is_unreachable_nothing_is_scanned_and_nothing_cleared_and_when_it_is_back_with_the_option_on_scanning_resumes_by_itself()
    {
        var daemon = new Daemon();
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var tenant = await NewTenantAsync();
        var rig = NewRig(clamd);
        rig.Endpoint.Current = ClamdEndpoint.Parse(FakeClamd.ClosedEndpoint(), TimeSpan.FromSeconds(3), AttachmentRules.HardMaxBytes);
        var during = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());

        var down = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(0, down.Clean);
        Assert.Equal("pending", await StatusAsync(during));
        Assert.Contains("unreachable", Assert.Single(await AuditAsync(during), a => a.Action == "document.scan_failed").Detail);

        rig.Endpoint.Current = ClamdEndpoint.Parse(clamd.Endpoint, TimeSpan.FromSeconds(3), AttachmentRules.HardMaxBytes);          // clamd is back, with the option on
        var after = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
        var up = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant, Document: after));

        Assert.Equal(1, up.Clean);
        Assert.Equal("clean", await StatusAsync(after));
    }

    [Fact]
    public async Task When_clamd_comes_back_with_the_option_off_scanning_stays_paused()
    {
        var daemon = new Daemon();
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var tenant = await NewTenantAsync();
        var rig = NewRig(clamd);
        rig.Endpoint.Current = ClamdEndpoint.Parse(FakeClamd.ClosedEndpoint(), TimeSpan.FromSeconds(3), AttachmentRules.HardMaxBytes);
        await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
        await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));        // down: a connection failure, so the gate is dirty

        daemon.AlertEncrypted = false;
        rig.Endpoint.Current = ClamdEndpoint.Parse(clamd.Endpoint, TimeSpan.FromSeconds(3), AttachmentRules.HardMaxBytes);          // back, but not as it was
        var encrypted = await NewDocumentAsync(tenant, CustomersFile("encrypted after the recovery"));
        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant, Document: encrypted));

        Assert.Equal(0, pass.Clean);
        Assert.Equal("pending", await StatusAsync(encrypted));
    }

    [Fact]
    public async Task In_Testing_the_gate_is_off_unless_asked_for_so_no_canary_is_sent_and_documents_are_scanned_as_they_always_were()
    {
        var daemon = new Daemon();
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var tenant = await NewTenantAsync();
        var id = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
        var rig = NewRig(clamd, "Testing");

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(1, pass.Clean);
        Assert.Equal("clean", await StatusAsync(id));
        Assert.Equal(0, CanaryConnections(clamd));
    }

    [Fact]
    public async Task A_setting_that_switches_the_canary_off_relaxes_nothing_outside_Development_and_Testing()
    {
        var daemon = new Daemon { AlertEncrypted = false };
        using var clamd = new FakeClamd { ReplyFor = daemon.Answer };
        var tenant = await NewTenantAsync();
        var id = await NewDocumentAsync(tenant, CustomersFile("encrypted"));
        var rig = NewRig(clamd, "Production", null, ("Scanner:Clamd:EncryptedCanary", "false"));

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(0, pass.Clean);
        Assert.Equal("pending", await StatusAsync(id));
    }

    // ---- W2.9.1: the clean answers of a batch wait for a canary AFTER the batch ---------------------------------------------------------

    [Fact]
    public async Task A_clean_answer_from_a_daemon_that_no_longer_passes_the_canaries_is_not_recorded_the_document_stays_pending()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        var encrypted = await NewDocumentAsync(tenant, CustomersFile("a password-protected file that a different daemon answered OK"));
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload =>
        {
            if (SameBytes(payload, CustomersFile("a password-protected file that a different daemon answered OK"))) { daemon.AlertEncrypted = false; return "stream: OK"; }   // the batch is answered by another daemon: it says OK to what it cannot read
            return daemon.Answer(payload);
        };
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal("pending", await StatusAsync(encrypted));                    // the canary passed at the start of the pass, and it still is not clean
        Assert.Equal(0, pass.Clean);
        Assert.Equal(1, pass.Failed);
        var audit = await AuditAsync(encrypted);
        Assert.DoesNotContain(audit, a => a.Action == "document.scan_status_set");
        Assert.StartsWith("scan_paused:", Assert.Single(audit, a => a.Action == "document.scan_failed").Detail);
        Assert.Contains(clamd.Payloads, p => SameBytes(p, CustomersFile("a password-protected file that a different daemon answered OK")));   // it WAS sent: the answer is what was not trusted
        Assert.NotEqual("", rig.Gate.Reason);                                     // and the scanner is paused until the canaries pass again
        Assert.Contains("paused", rig.GateLog.All(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_clean_verdicts_of_a_batch_are_recorded_only_after_the_canaries_have_passed_again_and_then_all_of_them_are()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++) ids.Add(await NewDocumentAsync(tenant, CustomersFile($"batch doc {i}")));
        var seenAtThePostBatchCanary = new List<string>();
        var pdfCanaries = 0;
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload =>
        {
            if (SameBytes(payload, ScanCanary.EncryptedPdf()) && ++pdfCanaries == 2)                                   // the second PDF canary is the one after the batch
                foreach (var id in ids) seenAtThePostBatchCanary.Add(StatusAsync(id).GetAwaiter().GetResult());
            return daemon.Answer(payload);
        };
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(["pending", "pending", "pending"], seenAtThePostBatchCanary);   // while the canary after the batch ran, nothing was recorded yet
        foreach (var id in ids) Assert.Equal("clean", await StatusAsync(id));         // and once it passed, all three were
        Assert.Equal(3, pass.Clean);
        Assert.Equal(0, pass.Failed);
    }

    [Fact]
    public async Task An_infected_answer_is_recorded_at_once_even_when_the_canary_after_the_batch_fails_and_only_the_clean_one_waits()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        var infected = await NewDocumentAsync(tenant, CustomersFile("infected"));
        var clean = await NewDocumentAsync(tenant, CustomersFile("looks clean"));
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload =>
        {
            if (SameBytes(payload, CustomersFile("infected"))) { daemon.AlertEncrypted = false; return "stream: Eicar-Test-Signature FOUND"; }   // then the daemon is not the one that passed the canary
            return daemon.Answer(payload);
        };
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal("infected", await StatusAsync(infected));                    // a refusal is safe from any daemon
        Assert.Equal("pending", await StatusAsync(clean));                        // a release is not
        Assert.Equal(1, pass.Infected);
        Assert.Equal(0, pass.Clean);
    }

    [Fact]
    public async Task A_batch_with_nothing_clean_in_it_does_not_ask_for_a_canary_after_it()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        await NewDocumentAsync(tenant, CustomersFile("infected only"));
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload => SameBytes(payload, CustomersFile("infected only")) ? "stream: Eicar-Test-Signature FOUND" : daemon.Answer(payload);
        var rig = NewRig(clamd);

        var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(1, pass.Infected);
        Assert.Equal(2, CanaryConnections(clamd));                               // the start of the pass only: there was no clean answer to confirm
    }

    [Fact]
    public async Task A_document_held_back_by_a_failed_canary_is_cleared_by_the_next_pass_once_the_daemon_is_right_again()
    {
        var daemon = new Daemon();
        var tenant = await NewTenantAsync();
        var id = await NewDocumentAsync(tenant, CustomersFile("held once"));
        var flip = true;
        using var clamd = new FakeClamd();
        clamd.ReplyFor = payload =>
        {
            if (flip && SameBytes(payload, CustomersFile("held once"))) { daemon.AlertEncrypted = false; return "stream: OK"; }
            return daemon.Answer(payload);
        };
        var rig = NewRig(clamd);
        Assert.Equal(0, (await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant))).Clean);
        Assert.Equal("pending", await StatusAsync(id));

        flip = false; daemon.AlertEncrypted = true;                              // the daemon is as it should be again
        var again = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal("clean", await StatusAsync(id));                            // an outage of the daemon spends nothing of the document's: it is not given up on
        Assert.Equal(1, again.Clean);
    }
}
