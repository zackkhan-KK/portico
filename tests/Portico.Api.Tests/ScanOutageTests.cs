// W2.9 addition A (pilot-blocking; W6's deploy-1 proof t1-clamd-down-long): an infrastructure failure must not spend a document's attempts, or its patience.
//
// W6 stopped clamd for a long window and the document ended `skipped` and was never released after clamd returned. Fail closed, but a real registrant's document is stuck by an
// outage. The rule, tested here at the ledger and through a real ScanRunner and the real database:
//   * what is the DOCUMENT's fault spends attempts and ends in a terminal state: a checksum mismatch, a size clamd refuses, a missing key (Deterministic); a missing file; a timeout
//     that happens while other files in the same pass scan fine;
//   * what is the INFRASTRUCTURE's fault spends NOTHING: clamd unreachable, reset or empty, a timeout when nothing else got through, the canaries failing (scan_paused). The document
//     stays pending, is looked at again a minute later (one audit row a minute, never longer, so the wait after clamd returns is at most a minute), and is looked at AT ONCE when the
//     canaries pass again after a pause;
//   * therefore `skipped` (or any terminal state) can come only from the file itself.
// The clock is the ledger's own and is moved by hand in steps of 61 seconds (a scan interval is 15 s and the ledger's pause is 60 s: each step is one pass that is allowed to look).
using System.Text;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class ScanLedgerInfrastructureTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(61);

    private static (ScanFailureLedger Ledger, Func<DateTime> Now, Action<TimeSpan> Advance) NewLedger()
    {
        var clock = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        var ledger = new ScanFailureLedger { Clock = () => clock };
        return (ledger, () => clock, by => clock += by);
    }

    [Fact]
    public void An_infrastructure_failure_spends_no_attempt_however_many_there_are()
    {
        var (ledger, _, _) = NewLedger();
        var doc = Guid.NewGuid();

        FailureCounts last = default;
        for (var i = 0; i < 40; i++) last = ledger.Record(doc, FailureKind.Infrastructure);

        Assert.Equal(0, last.Attempts);
        Assert.Equal(0, last.Deterministic);
        Assert.Equal(0, last.Missing);
        Assert.Equal(0, last.Timeouts);
    }

    [Fact]
    public void The_wait_after_an_infrastructure_failure_is_one_minute_every_time_it_never_doubles_into_an_hour()
    {
        var (ledger, _, advance) = NewLedger();
        var doc = Guid.NewGuid();

        for (var i = 0; i < 20; i++)
        {
            ledger.Record(doc, FailureKind.Infrastructure);
            advance(TimeSpan.FromSeconds(59));
            Assert.False(ledger.MayAttempt(doc), $"failure {i + 1}: still inside the minute");
            advance(TimeSpan.FromSeconds(2));
            Assert.True(ledger.MayAttempt(doc), $"failure {i + 1}: a minute has passed, so it is looked at again (it would be an hour by now if outages doubled the wait)");
        }
    }

    [Fact]
    public void Infrastructure_failures_do_not_end_a_run_of_timeouts_that_were_the_documents_own()
    {
        var (ledger, _, _) = NewLedger();
        var doc = Guid.NewGuid();
        ledger.Record(doc, FailureKind.Timeout);
        ledger.Record(doc, FailureKind.Timeout);

        ledger.Record(doc, FailureKind.Infrastructure);                          // an outage in between is nobody's evidence about this file
        var third = ledger.Record(doc, FailureKind.Timeout);

        Assert.Equal(3, third.Timeouts);
    }

    [Fact]
    public void Clearing_the_infrastructure_pause_lets_a_document_be_looked_at_now_but_not_a_deterministic_failures_own_wait()
    {
        var (ledger, _, advance) = NewLedger();
        var outage = Guid.NewGuid();
        var broken = Guid.NewGuid();
        ledger.Record(outage, FailureKind.Infrastructure);
        ledger.Record(broken, FailureKind.Deterministic);
        ledger.Record(broken, FailureKind.Infrastructure);
        advance(TimeSpan.FromSeconds(5));
        Assert.False(ledger.MayAttempt(outage));
        Assert.False(ledger.MayAttempt(broken));

        ledger.ClearInfrastructurePauses();

        Assert.True(ledger.MayAttempt(outage));                                   // clamd is back: look now
        Assert.False(ledger.MayAttempt(broken));                                  // the file's own failure keeps its own minute
    }

    [Fact]
    public void Clearing_the_pause_frees_a_document_whose_own_wait_has_ended_even_if_an_outage_set_a_later_pause_on_top()
    {
        var (ledger, _, advance) = NewLedger();
        var doc = Guid.NewGuid();
        ledger.Record(doc, FailureKind.Deterministic);                            // its own wait: until +60 s
        advance(TimeSpan.FromSeconds(50));
        ledger.Record(doc, FailureKind.Infrastructure);                           // an outage pause on top: until +110 s
        advance(TimeSpan.FromSeconds(20));                                        // now +70 s: the file's own wait is over, the outage pause is not
        Assert.False(ledger.MayAttempt(doc));

        ledger.ClearInfrastructurePauses();                                       // clamd is back

        Assert.True(ledger.MayAttempt(doc));
    }

    [Fact]
    public void A_per_file_failure_still_spends_attempts_and_still_doubles_the_wait()
    {
        var (ledger, _, advance) = NewLedger();
        var doc = Guid.NewGuid();

        ledger.Record(doc, FailureKind.Deterministic);
        ledger.Record(doc, FailureKind.Deterministic);
        var counts = ledger.Record(doc, FailureKind.Deterministic);
        advance(TimeSpan.FromSeconds(61));

        Assert.Equal(3, counts.Attempts);
        Assert.Equal(3, counts.Deterministic);
        Assert.False(ledger.MayAttempt(doc));                                     // after three failures the wait is four minutes, not one
    }
}

[Collection(PorticoCollection.Name)]
public sealed class ScanOutageTests(PorticoFixture fx)
{
    private const string PdfFound = "stream: Heuristics.Encrypted.PDF FOUND";
    private const string ZipFound = "stream: Heuristics.Encrypted.Zip FOUND";
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(61);

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Portico.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static bool SameBytes(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    private sealed class Rig(ScanRunner runner, ScanFailureLedger ledger, ClamdEndpointProvider endpoint, Func<DateTime> now, Action<TimeSpan> advance)
    {
        public ScanRunner Runner { get; } = runner;
        public ScanFailureLedger Ledger { get; } = ledger;
        public ClamdEndpointProvider Endpoint { get; } = endpoint;
        public DateTime Now => now();
        public void Advance(TimeSpan by) => advance(by);
    }

    private Rig NewRig(string clamdEndpoint, bool gated, double timeoutSeconds = 2)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Scanner:Worker:DocumentSeconds"] = "5" }).Build();
        var endpoint = new ClamdEndpointProvider(ClamdEndpoint.Parse(clamdEndpoint, TimeSpan.FromSeconds(timeoutSeconds), AttachmentRules.HardMaxBytes));
        var client = new ClamdClient(endpoint);
        var clock = DateTime.UtcNow;
        var ledger = new ScanFailureLedger { Clock = () => clock };
        var gate = gated ? new ScanCanaryGate(client, config, new Env("Production"), NullLogger<ScanCanaryGate>.Instance) : null;
        var runner = new ScanRunner(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), fx.Factory.Services.GetRequiredService<IAttachmentStore>(), client, ledger, config,
            NullLogger<ScanRunner>.Instance, gate);
        return new Rig(runner, ledger, endpoint, () => clock, by => clock += by);
    }

    private async Task<Guid> NewTenantAsync()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Outage Town') returning id", new { s = $"ou-{Guid.NewGuid():N}"[..14] });
    }

    private async Task<Guid> NewDocumentAsync(Guid tenant, byte[]? content = null)
    {
        content ??= AttachmentUnitTests.PdfBytes();
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using var db = await fx.OpenPrivilegedAsync();
        var form = await db.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
        var submission = await db.ExecuteScalarAsync<Guid>("insert into submission (tenant_id, form_definition_id, form_version, data) values (@tenant, @form, 1, '{}') returning id", new { tenant, form });
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
        var id = await db.ExecuteScalarAsync<Guid>(
            "insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status) values (@tenant, @submission, 'proof.pdf', 'application/pdf', @size, @key, @sha, 'pending') returning id",
            new { tenant, submission, size = content.Length, key, sha });
        var path = fx.Factory.Services.GetRequiredService<IAttachmentStore>().PathFor(tenant, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content);
        return id;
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

    // ---- an outage, however long, strands nothing ----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_document_survives_a_clamd_outage_of_many_scan_intervals_stays_pending_and_is_cleared_a_minute_after_clamd_returns()
    {
        var tenant = await NewTenantAsync();
        var rig = NewRig(FakeClamd.ClosedEndpoint(), gated: false);                   // clamd is down: nothing listens
        var id = await NewDocumentAsync(tenant);

        for (var interval = 0; interval < 12; interval++)                             // twelve scans a minute apart, all of them while clamd is down
        {
            var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            Assert.Equal(0, pass.Clean);
            Assert.Equal("pending", await StatusAsync(id));                           // never terminal
            rig.Advance(Step);
        }
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };                 // clamd is back
        rig.Endpoint.Current = ClamdEndpoint.Parse(clamd.Endpoint, TimeSpan.FromSeconds(2), AttachmentRules.HardMaxBytes);

        var after = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(1, after.Clean);
        Assert.Equal("clean", await StatusAsync(id));
        Assert.DoesNotContain(await AuditAsync(id), a => a.Action == "document.scan_status_set" && a.Detail.Contains("scan_unavailable"));
    }

    [Fact]
    public async Task A_daemon_that_hangs_for_many_scan_intervals_spends_nothing_either_and_the_document_is_cleared_when_it_answers()
    {
        var tenant = await NewTenantAsync();
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        var rig = NewRig(clamd.Endpoint, gated: false, timeoutSeconds: 1);
        var id = await NewDocumentAsync(tenant);

        for (var interval = 0; interval < 8; interval++)
        {
            await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            Assert.Equal("pending", await StatusAsync(id));
            rig.Advance(Step);
        }
        clamd.Behaviour = FakeClamd.Mode.Reply;
        clamd.ReplyText = "stream: OK";

        var after = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(1, after.Clean);
        Assert.Equal("clean", await StatusAsync(id));
    }

    [Fact]
    public async Task With_the_canary_gate_a_long_pause_spends_nothing_and_the_document_is_scanned_at_once_when_the_canaries_pass_again()
    {
        var tenant = await NewTenantAsync();
        using var clamd = new FakeClamd { ReplyFor = _ => "stream: OK" };             // clamd is up but configured wrongly: every canary answers OK
        var rig = NewRig(clamd.Endpoint, gated: true);
        var id = await NewDocumentAsync(tenant);

        for (var interval = 0; interval < 10; interval++)
        {
            if (interval > 0) rig.Advance(Step);
            var pass = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            Assert.Equal(0, pass.Clean);
            Assert.Equal("pending", await StatusAsync(id));
        }
        clamd.ReplyFor = payload => SameBytes(payload, ScanCanary.EncryptedPdf()) ? PdfFound : SameBytes(payload, ScanCanary.EncryptedZip()) ? ZipFound : "stream: OK";   // fixed

        // NO time has passed since the last paused pass: the document is still inside the flat minute that pass gave it. It is scanned anyway, because the canaries passing again lifts
        // the pause that was the infrastructure's (a registrant is not made to wait out a minute after the daemon is right again).
        var after = await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(1, after.Clean);
        Assert.Equal("clean", await StatusAsync(id));
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_failed" && a.Detail.StartsWith("scan_paused:"));      // and the pauses were said, one a minute
    }

    [Fact]
    public async Task During_a_long_pause_there_is_at_most_one_audit_row_a_minute_for_the_document()
    {
        var tenant = await NewTenantAsync();
        using var clamd = new FakeClamd { ReplyFor = _ => "stream: OK" };
        var rig = NewRig(clamd.Endpoint, gated: true);
        var id = await NewDocumentAsync(tenant);

        for (var pass = 0; pass < 6; pass++)                                          // six passes inside ONE minute: the pause, not the pass interval, sets the audit rate
        {
            await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            rig.Advance(TimeSpan.FromSeconds(9));
        }

        Assert.Single(await AuditAsync(id), a => a.Action == "document.scan_failed");
    }

    // ---- what IS the file's fault still ends, so a broken file is not retried for ever -----------------------------------------------------

    [Fact]
    public async Task A_file_that_is_not_the_file_that_was_uploaded_is_still_given_up_on_after_five_attempts_while_clamd_is_perfectly_well()
    {
        var tenant = await NewTenantAsync();
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        var rig = NewRig(clamd.Endpoint, gated: false);
        var id = await NewDocumentAsync(tenant);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update submission_document set checksum = repeat('0', 64) where id = @id", new { id });       // the stored checksum no longer matches the bytes on disk

        for (var attempt = 0; attempt < 8; attempt++)
        {
            await rig.Runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            rig.Advance(TimeSpan.FromHours(3));                                       // past any pause, so every pass really looks
        }

        Assert.Equal("skipped", await StatusAsync(id));
    }
}
