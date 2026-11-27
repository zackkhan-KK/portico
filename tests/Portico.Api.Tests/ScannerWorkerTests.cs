// The scan worker and the third database login (portico_scanner): who may record a verdict, what the worker does with a pending file,
// and what stops the host when the connections are not what they claim to be.
//
// The request path never scans. A pending file asked for is a 403 that wakes the worker; the worker's pass (ScanRunner) lists the
// pending documents on the scanner connection, streams each to clamd, compares the SHA-256 of what it sent with the checksum stored at
// upload, and records the verdict. The Testing host does not run the worker loop (Scanner:Worker:Enabled defaults to false there), so a
// test drives a pass itself and nothing races an assertion; one test below runs the real loop in its own host.
using System.Net;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ScannerWorkerTests(PorticoFixture fx)
{
    private static readonly byte[] PdfBytes = AttachmentUnitTests.PdfBytes();
    private static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();
    private ScanRunner Runner => fx.Scanner.Services.GetRequiredService<ScanRunner>();
    private Portico.Api.Features.Scanning.PgNotifyScanWake Signal => (Portico.Api.Features.Scanning.PgNotifyScanWake)fx.Factory.Services.GetRequiredService<Portico.Api.Features.Scanning.IScanWake>();
    private ClamdEndpointProvider Clamd => fx.Scanner.Services.GetRequiredService<ClamdEndpointProvider>();

    private void UseClamd(string endpoint, double timeoutSeconds = 5) =>
        Clamd.Current = ClamdEndpoint.Parse(endpoint, TimeSpan.FromSeconds(timeoutSeconds), AttachmentRules.HardMaxBytes);

    private async Task<Guid> NewDocumentAsync(Guid? tenant = null, string? checksum = null, byte[]? content = null, bool writeFile = true)
    {
        var t = tenant ?? fx.LakeForestId;
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using var db = await fx.OpenPrivilegedAsync();
        var form = await db.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
        var submission = await db.ExecuteScalarAsync<Guid>(
            "insert into submission (tenant_id, form_definition_id, form_version, data) values (@t, @form, 1, '{}') returning id", new { t, form });
        var id = await db.ExecuteScalarAsync<Guid>(
            """
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
            values (@t, @submission, 'lease.pdf', 'application/pdf', @size, @key, @checksum, 'pending') returning id
            """, new { t, submission, size = PdfBytes.Length, key, checksum = checksum ?? Sha(PdfBytes) });
        if (writeFile)
        {
            var path = Store.PathFor(t, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content ?? PdfBytes);
        }
        return id;
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select scan_status from submission_document where id = @id", new { id }) ?? "";
    }

    private async Task<string[]> AuditActionsAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.QueryAsync<string>("select action from audit_event where entity_id = @id order by id", new { id })).ToArray();
    }

    private async Task<HttpResponseMessage> SendAsync(StaffSeed staff, HttpMethod method, string path)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, staff);
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static string Flatten(Exception e) => string.Join(" | ", Chain(e).Select(x => x.Message));
    private static IEnumerable<Exception> Chain(Exception? e) { for (; e is not null; e = e.InnerException) yield return e; }

    // ---- the flow, through the real endpoints and the worker's pass ----------------------------------------------------------------

    [Fact]
    public async Task A_pending_file_asked_for_is_a_403_that_wakes_the_worker_and_is_downloadable_once_the_worker_has_cleared_it()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();
        var wakes = Signal.Wakes;

        var asked = await SendAsync(fx.LakeViewer, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, asked.StatusCode);
        Assert.Contains("document_not_released", await asked.Content.ReadAsStringAsync());
        Assert.Equal(wakes + 1, Signal.Wakes);                                       // it woke the worker; it did not scan
        Assert.Equal(0, clamd.Connections);
        Assert.Equal("pending", await StatusAsync(id));

        var pass = await Runner.RunOnceAsync(default, new ScanScope(Document: id));
        var served = await SendAsync(fx.LakeViewer, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(1, pass.Clean);
        Assert.Equal("clean", await StatusAsync(id));
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(PdfBytes, await served.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task An_infected_file_is_never_served_and_asking_for_another_scan_is_a_409()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: Eicar-Test-Signature FOUND" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();

        var pass = await Runner.RunOnceAsync(default, new ScanScope(Document: id));
        var download = await SendAsync(fx.LakeViewer, HttpMethod.Get, $"/api/staff/documents/{id}/download");
        var again = await SendAsync(fx.LakeReviewer, HttpMethod.Post, $"/api/staff/documents/{id}/scan");

        Assert.Equal(1, pass.Infected);
        Assert.Equal("infected", await StatusAsync(id));
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
        Assert.DoesNotContain("%PDF", await download.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("scan_already_decided", await again.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task When_clamd_is_down_the_file_stays_pending_through_every_pass_and_is_never_clean()
    {
        UseClamd(FakeClamd.ClosedEndpoint());
        var id = await NewDocumentAsync();

        var first = await Runner.RunOnceAsync(default, new ScanScope(Document: id));
        var second = await Runner.RunOnceAsync(default, new ScanScope(Document: id));      // inside the pause: not even tried

        Assert.Equal(1, first.Failed);
        Assert.Equal(0, first.Clean);
        Assert.Equal(0, second.Examined);
        Assert.Equal("pending", await StatusAsync(id));
        var served = await SendAsync(fx.LakeViewer, HttpMethod.Get, $"/api/staff/documents/{id}/download");
        Assert.Equal(HttpStatusCode.Forbidden, served.StatusCode);
        Assert.Contains("document.scan_failed", await AuditActionsAsync(id));
        await using var db = await fx.OpenPrivilegedAsync();
        var detail = await db.ExecuteScalarAsync<string>("select after->>'detail' from audit_event where entity_id = @id and action = 'document.scan_failed'", new { id });
        Assert.StartsWith("unreachable", detail);                                    // the row says WHY: a daemon that could not be reached, not some other failure
    }

    [Fact]
    public async Task A_file_that_is_not_the_file_that_was_uploaded_is_a_failed_scan_and_never_clean_even_when_clamd_says_OK()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(content: [.. PdfBytes, .. "swapped"u8.ToArray()]);

        var pass = await Runner.RunOnceAsync(default, new ScanScope(Document: id));

        Assert.Equal(1, pass.Failed);
        Assert.Equal(0, pass.Clean);
        Assert.Equal("pending", await StatusAsync(id));
        await using var db = await fx.OpenPrivilegedAsync();
        var detail = await db.ExecuteScalarAsync<string>(
            "select after->>'detail' from audit_event where entity_id = @id and action = 'document.scan_failed'", new { id });
        Assert.StartsWith("checksum_mismatch", detail);
    }

    // ---- who may record a verdict ----------------------------------------------------------------

    [Fact]
    public async Task The_request_connection_portico_app_cannot_record_a_verdict_or_read_the_scan_queue()
    {
        var id = await NewDocumentAsync();
        await using var app = new NpgsqlConnection(fx.AppConnectionString);
        await app.OpenAsync();
        await using var tx = await app.BeginTransactionAsync();
        await app.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)", new { t = fx.LakeForestId.ToString() }, tx);

        var verdict = await Assert.ThrowsAsync<PostgresException>(() =>
            app.ExecuteAsync("select * from set_document_scan_status(@id, 'clean', 'forged')", new { id }, tx));
        await tx.RollbackAsync();
        await using var tx2 = await app.BeginTransactionAsync();
        await app.ExecuteAsync("select set_config('app.tenant_id', @t, true)", new { t = fx.LakeForestId.ToString() }, tx2);
        var queue = await Assert.ThrowsAsync<PostgresException>(() =>
            app.ExecuteAsync("select * from list_pending_documents(@t::uuid)", new { t = fx.LakeForestId }, tx2));

        Assert.Equal("42501", verdict.SqlState);
        Assert.Equal("42501", queue.SqlState);
        Assert.Equal("pending", await StatusAsync(id));
    }

    [Fact]
    public async Task A_login_that_may_execute_the_function_but_is_not_the_scanner_is_refused_inside_the_function()
    {
        // 990's grants are the first wall. This is the second, and it is what a mistake in the first would meet: the function checks the SESSION
        // user's membership of portico_scanner, which set_config cannot forge.
        var role = $"scan_probe_{Guid.NewGuid():N}";
        var id = await NewDocumentAsync();
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync($"create role {role} login password 'probe_pw'");
        await admin.ExecuteAsync($"grant execute on function set_document_scan_status(uuid, text, text) to {role}");
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Username = role, Password = "probe_pw" }.ConnectionString;
            await using var probe = new NpgsqlConnection(cs);
            await probe.OpenAsync();
            await using var tx = await probe.BeginTransactionAsync();
            await probe.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)", new { t = fx.LakeForestId.ToString() }, tx);

            var refused = await Assert.ThrowsAsync<PostgresException>(() =>
                probe.ExecuteAsync("select * from set_document_scan_status(@id, 'clean', 'forged')", new { id }, tx));

            Assert.Equal("42501", refused.SqlState);
            Assert.Equal("scanner_only", refused.MessageText);
            Assert.Equal("pending", await StatusAsync(id));
        }
        finally
        {
            await admin.ExecuteAsync($"revoke execute on function set_document_scan_status(uuid, text, text) from {role}");
            await admin.ExecuteAsync($"alter role {role} nologin");
        }
    }

    // ---- what stops the host ----------------------------------------------------------------

    [Fact]
    public async Task The_host_refuses_to_start_when_the_App_connection_can_execute_a_scanner_only_function()
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync("grant execute on function list_tenant_ids() to portico_app");
        try
        {
            using var factory = new PorticoApiFactory(fx.AppConnectionString);
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("scanner-only functions", Flatten(ex));
            Assert.Contains("list_tenant_ids()", Flatten(ex));
        }
        finally { await admin.ExecuteAsync("revoke execute on function list_tenant_ids() from portico_app"); }

        using var healthy = new PorticoApiFactory(fx.AppConnectionString);
        healthy.CreateClient();
    }

    [Fact]
    public async Task The_host_refuses_to_start_when_the_scanner_holds_a_table_privilege()
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync("grant select on tenant to portico_scanner");
        try
        {
            using var factory = new PorticoApiFactory(fx.AppConnectionString);
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("portico_scanner holds table or sequence privileges", Flatten(ex));
        }
        finally { await admin.ExecuteAsync("revoke select on tenant from portico_scanner"); }
    }

    [Fact]
    public async Task The_host_refuses_to_start_when_the_scanner_can_execute_more_than_its_pinned_set()
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync("grant execute on function resolve_tenant(text) to portico_scanner");
        try
        {
            using var factory = new PorticoApiFactory(fx.AppConnectionString);
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("ConnectionStrings:Scanner role's EXECUTE", Flatten(ex));
            Assert.Contains("resolve_tenant(text)", Flatten(ex));
        }
        finally { await admin.ExecuteAsync("revoke execute on function resolve_tenant(text) from portico_scanner"); }
    }

    [Fact]
    public async Task The_host_refuses_to_start_when_the_App_login_is_a_member_of_portico_scanner()
    {
        // The verdict function checks the SESSION user's membership of portico_scanner, so an App login that is a member would pass it.
        var role = $"guard_scanner_member_{Guid.NewGuid():N}";
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync($"create role {role} login password 'guard_pw'");
        try
        {
            await admin.ExecuteAsync($"grant portico_app to {role}");
            await admin.ExecuteAsync($"grant portico_scanner to {role}");
            var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Username = role, Password = "guard_pw", Options = "-c role=portico_app" }.ConnectionString;
            using var factory = new PorticoApiFactory(cs);

            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

            Assert.Contains("member of", Flatten(ex));
            Assert.Contains("portico_scanner", Flatten(ex));
        }
        finally
        {
            await admin.ExecuteAsync($"revoke portico_scanner from {role}");
            await admin.ExecuteAsync($"revoke portico_app from {role}");
            await admin.ExecuteAsync($"alter role {role} nologin");
        }
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Development", true)]
    [InlineData("Testing", true)]
    public void ConnectionStrings_Scanner_may_be_missing_only_in_Development_and_Testing(string environment, bool allowed)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = "" }).Build();
        var env = new StubEnvironment(environment);

        if (allowed) Assert.False(ScannerDataSource.Create(config, env).IsConfigured);
        else Assert.Contains("ConnectionStrings:Scanner is not configured", Assert.Throws<InvalidOperationException>(() => ScannerDataSource.Create(config, env)).Message);
    }

    [Fact]
    public void The_scanner_gets_its_own_small_pool_unless_the_connection_string_chooses_one()
    {
        var env = new StubEnvironment("Production");
        var plain = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = "Host=h;Username=portico_scanner;Password=x;Database=d" }).Build();
        var chosen = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = "Host=h;Username=portico_scanner;Password=x;Database=d;Maximum Pool Size=9" }).Build();

        Assert.Equal(ScannerDataSource.DefaultMaxPoolSize, new NpgsqlConnectionStringBuilder(ScannerDataSource.Create(plain, env).Required.ConnectionString).MaxPoolSize);
        Assert.Equal(9, new NpgsqlConnectionStringBuilder(ScannerDataSource.Create(chosen, env).Required.ConnectionString).MaxPoolSize);
    }

    private sealed class StubEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Portico.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    // ---- the worker's behaviour ----------------------------------------------------------------

    [Fact]
    public async Task A_pass_cancelled_in_the_middle_of_a_scan_records_nothing_and_leaves_the_file_pending()
    {
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        UseClamd(clamd.Endpoint, timeoutSeconds: 30);
        var id = await NewDocumentAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner.RunOnceAsync(cts.Token, new ScanScope(Document: id)));

        Assert.Equal("pending", await StatusAsync(id));
        Assert.Empty(await AuditActionsAsync(id));                                   // not even a failure row: shutdown is not a failed scan
    }

    [Fact]
    public async Task One_pass_scans_at_most_its_batch_per_tenant_and_says_there_is_more()
    {
        Guid tenant;
        await using (var admin = await fx.OpenPrivilegedAsync())
            tenant = await admin.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Batch Town') returning id", new { s = $"batch-{Guid.NewGuid():N}"[..14] });
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++) ids.Add(await NewDocumentAsync(tenant));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Scanner:Worker:BatchPerTenant"] = "2" }).Build();
        var runner = new ScanRunner(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), Store, fx.Scanner.Services.GetRequiredService<ClamdClient>(),
            new ScanFailureLedger(), config, NullLogger<ScanRunner>.Instance);

        var first = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
        var second = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
        var third = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.Equal(2, first.Examined);
        Assert.True(first.MoreWaiting);
        Assert.Equal(2, second.Examined);
        Assert.True(second.MoreWaiting);
        Assert.Equal(1, third.Examined);
        Assert.False(third.MoreWaiting);
        foreach (var id in ids) Assert.Equal("clean", await StatusAsync(id));
    }

    [Fact]
    public void The_pause_between_attempts_on_one_document_doubles_from_a_minute_to_an_hour()
    {
        var ledger = new ScanFailureLedger();
        var clock = DateTime.UtcNow;
        ledger.Clock = () => clock;
        var doc = Guid.NewGuid();

        // The doubling is for what is the DOCUMENT's fault (W2.9: an infrastructure failure never doubles, ScanLedgerInfrastructureTests).
        Assert.True(ledger.MayAttempt(doc));
        ledger.RecordFailure(doc, deterministic: true);
        clock += TimeSpan.FromSeconds(59);
        Assert.False(ledger.MayAttempt(doc));
        clock += TimeSpan.FromSeconds(2);
        Assert.True(ledger.MayAttempt(doc));                                       // a minute after the first failure

        ledger.RecordFailure(doc, deterministic: true);
        clock += TimeSpan.FromSeconds(119);
        Assert.False(ledger.MayAttempt(doc));                                      // two minutes after the second
        clock += TimeSpan.FromSeconds(2);
        Assert.True(ledger.MayAttempt(doc));

        for (var i = 0; i < 12; i++) ledger.RecordFailure(doc, deterministic: true);
        clock += TimeSpan.FromMinutes(59);
        Assert.False(ledger.MayAttempt(doc));
        clock += TimeSpan.FromMinutes(2);
        Assert.True(ledger.MayAttempt(doc));                                       // never more than an hour
    }

    [Fact]
    public void Only_deterministic_failures_count_toward_giving_up()
    {
        var ledger = new ScanFailureLedger();
        var doc = Guid.NewGuid();

        for (var i = 0; i < 20; i++) Assert.Equal(0, ledger.RecordFailure(doc, deterministic: false));     // an outage is never the document's fault
        Assert.Equal(1, ledger.RecordFailure(doc, deterministic: true));
        Assert.Equal(2, ledger.RecordFailure(doc, deterministic: true));
        Assert.True(ScanRunner.IsDeterministic("checksum_mismatch: the file on disk is not the file that was stored at upload"));
        Assert.True(ScanRunner.IsDeterministic("size_exceeded: clamd refused the stream"));
        Assert.False(ScanRunner.IsDeterministic("unreachable: connection refused"));
        Assert.False(ScanRunner.IsDeterministic("timeout: no answer in 30 s"));
        Assert.False(ScanRunner.IsDeterministic("file_missing: the stored file is not on disk"));
    }

    [Fact]
    public async Task Two_hundred_stuck_documents_cannot_hide_a_newer_one_behind_them()
    {
        // 205 pending documents whose files are missing (they fail on every attempt), and ONE good document uploaded after all of them. The queue's first
        // page is the 200 oldest; the worker pages past the ones it has just failed, so the good one is reached.
        Guid tenant;
        await using (var admin = await fx.OpenPrivilegedAsync())
        {
            tenant = await admin.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Stuck Town') returning id", new { s = $"stuck-{Guid.NewGuid():N}"[..14] });
            var form = await admin.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
            var submission = await admin.ExecuteScalarAsync<Guid>(
                "insert into submission (tenant_id, form_definition_id, form_version, data) values (@tenant, @form, 1, '{}') returning id", new { tenant, form });
            await admin.ExecuteAsync(
                """
                insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status, uploaded_at)
                select @tenant, @submission, 'stuck.pdf', 'application/pdf', 1, gen_random_uuid()::text || '/' || gen_random_uuid()::text, @sum, 'pending', now() - interval '1 day' + g * interval '1 second' from generate_series(1, 205) g
                """, new { tenant, submission, sum = Sha(PdfBytes) });
        }
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var good = await NewDocumentAsync(tenant);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Scanner:Worker:BatchPerTenant"] = "100", ["Scanner:Worker:MaxPerPass"] = "1000" }).Build();
        var runner = new ScanRunner(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), Store, fx.Scanner.Services.GetRequiredService<ClamdClient>(),
            new ScanFailureLedger(), config, NullLogger<ScanRunner>.Instance);

        var first = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));         // 100 stuck ones fail
        var second = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));        // 100 more
        var third = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));         // the last 5 stuck ones AND, past the first page, the good one

        Assert.Equal(100, first.Failed);
        Assert.Equal(100, second.Failed);
        Assert.Equal(1, third.Clean);
        Assert.Equal("clean", await StatusAsync(good));
    }

    [Fact]
    public async Task A_document_whose_stored_key_is_not_one_this_system_issues_is_a_failed_scan_that_counts_toward_giving_up_not_an_error_on_every_pass()
    {
        var id = await NewDocumentAsync(writeFile: false);
        await using (var admin = await fx.OpenPrivilegedAsync())
            await admin.ExecuteAsync("update submission_document set storage_key = '../../etc/passwd' where id = @id", new { id });
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);

        var pass = await Runner.RunOnceAsync(default, new ScanScope(Document: id));

        Assert.Equal(1, pass.Failed);
        Assert.Equal(0, clamd.Connections);                                         // nothing was read, nothing was sent
        Assert.Equal("pending", await StatusAsync(id));
        Assert.Contains("document.scan_failed", await AuditActionsAsync(id));
        Assert.True(ScanRunner.IsDeterministic("storage_key_invalid: the stored key is not one this system issues"));
    }

    [Fact]
    public void A_failed_pass_backs_off_from_5_seconds_doubling_to_5_minutes_and_no_further()
    {
        var waits = new List<TimeSpan>();
        TimeSpan? previous = null;
        for (var i = 0; i < 9; i++) { previous = ScanWorker.NextBackoff(previous); waits.Add(previous.Value); }

        Assert.Equal(TimeSpan.FromSeconds(5), waits[0]);
        Assert.Equal(TimeSpan.FromSeconds(10), waits[1]);
        Assert.Equal(TimeSpan.FromSeconds(20), waits[2]);
        Assert.Equal(TimeSpan.FromMinutes(5), waits[^1]);
        Assert.All(waits, w => Assert.True(w <= TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task The_signal_wakes_a_waiting_worker_at_once_and_a_wait_without_one_times_out()
    {
        var signal = new ScanSignal();

        var slow = System.Diagnostics.Stopwatch.StartNew();
        await signal.WaitAsync(TimeSpan.FromMilliseconds(200), default);
        Assert.True(slow.Elapsed >= TimeSpan.FromMilliseconds(150));

        signal.Wake();
        var fast = System.Diagnostics.Stopwatch.StartNew();
        await signal.WaitAsync(TimeSpan.FromSeconds(30), default);
        Assert.True(fast.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(1, signal.Wakes);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signal.WaitAsync(TimeSpan.FromSeconds(30), cts.Token));
    }

    [Fact]
    public void The_test_composition_does_not_run_the_worker_loop_unless_asked()
    {
        var off = fx.Scanner.Services.GetServices<IHostedService>().OfType<ScanWorker>().Single();
        Assert.False(off.Enabled);

        using var on = ScannerHost.Build([], new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Scanner:Worker:Enabled"] = "true", ["Scanner:Worker:IntervalSeconds"] = "1" }, "Testing");
        Assert.True(on.Services.GetServices<IHostedService>().OfType<ScanWorker>().Single().Enabled);
    }

    [Fact]
    public async Task The_real_worker_loop_clears_a_pending_file_after_a_request_woke_it_and_stops_cleanly_with_the_host()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        string status;
        TimeSpan stopTook;
        // the scanner side as its own host (here in this process; the end-to-end test across two OS processes is ScannerRoleTests), the web side as the fixture's
        var scanner = ScannerHost.Build([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Scanner:Worker:Enabled"] = "true", ["Scanner:Worker:IntervalSeconds"] = "60",
            ["Scanner:Clamd:Endpoint"] = clamd.Endpoint, ["Attachments:RootPath"] = Store.Root,
        }, "Testing");
        await scanner.StartAsync();
        try
        {
            // the scanner looks once at start and once when its listener connects: wait for those two passes to FINISH (its own state), then ask through the web side
            var worker = scanner.Services.GetServices<IHostedService>().OfType<ScanWorker>().Single();
            var passes = DateTime.UtcNow.AddSeconds(30);
            while (worker.Passes < 2 && DateTime.UtcNow < passes) await Task.Delay(50);
            Assert.True(worker.Passes >= 2, $"the scanner finished {worker.Passes} passes in 30 s");
            var id = await NewDocumentAsync();
            var response = await SendAsync(fx.LakeViewer, HttpMethod.Get, $"/api/staff/documents/{id}/download");     // 403 if the worker has not got there yet; it NOTIFIES either way
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(30);
            do { await Task.Delay(250); status = await StatusAsync(id); } while (status == "pending" && DateTime.UtcNow < deadline);
        }
        finally
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await scanner.StopAsync();                                                     // stopping the host cancels the worker and the listener: they must stop, not hang
            stopTook = clock.Elapsed;
            scanner.Dispose();
        }

        Assert.Equal("clean", status);
        Assert.True(stopTook < TimeSpan.FromSeconds(15), $"the scanner host took {stopTook.TotalSeconds:N1} s to stop");
    }
}
