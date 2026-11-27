// Gap 21c round 1 (QA 2, 3, 6; security 2, 3, 5, 6): the paths around the NOTIFY that the cross-process test does not prove, and what the scanner refuses.
//   * the POLL fallback: no NOTIFY at all, a 3 s interval, and a pending row still turns clean;
//   * the listener's RECONNECT: its backend is terminated, it listens again, and a NOTIFY afterwards still gets a file scanned (the interval is a minute);
//   * the web side's coalescing: a burst of wakes is one NOTIFY now and one more at the end of the gap, never lost and never a flood;
//   * the guard's breadth: the scanner role may not create roles or databases, replicate, or CREATE in a schema or the database, and each refusal is its own test;
//   * the scanner process takes no argument but `--role`, uses keepalive, and its startup check fails without clamd on its own.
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
using Portico.Api.Infrastructure.Hosting;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ScannerWakePathTests(PorticoFixture fx)
{
    private static readonly byte[] PdfBytes = AttachmentUnitTests.PdfBytes();
    private static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Flatten(Exception e) { var parts = new List<string>(); for (; e is not null; e = e.InnerException!) parts.Add(e.Message); return string.Join(" | ", parts); }
    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();

    private async Task<Guid> NewPendingDocumentAsync()
    {
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using var db = await fx.OpenPrivilegedAsync();
        var form = await db.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
        var submission = await db.ExecuteScalarAsync<Guid>("insert into submission (tenant_id, form_definition_id, form_version, data) values (@t, @form, 1, '{}') returning id", new { t = fx.LakeForestId, form });
        var id = await db.ExecuteScalarAsync<Guid>(
            "insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status) values (@t, @submission, 'lease.pdf', 'application/pdf', @size, @key, @checksum, 'pending') returning id",
            new { t = fx.LakeForestId, submission, size = PdfBytes.Length, key, checksum = Sha(PdfBytes) });
        var path = Store.PathFor(fx.LakeForestId, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, PdfBytes);
        return id;
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select scan_status from submission_document where id = @id", new { id }) ?? "";
    }

    private async Task<string> WaitForStatusAsync(Guid id, string status, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        string current;
        do { await Task.Delay(100); current = await StatusAsync(id); } while (current != status && DateTime.UtcNow < until);
        return current;
    }

    private IHost ScannerOnTheInterval(FakeClamd clamd, int intervalSeconds) => ScannerHost.Build([], new Dictionary<string, string?>
    {
        ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Scanner:Worker:Enabled"] = "true", ["Scanner:Worker:IntervalSeconds"] = intervalSeconds.ToString(),
        ["Scanner:Clamd:Endpoint"] = clamd.Endpoint, ["Attachments:RootPath"] = Store.Root,
    }, "Testing");

    private static async Task WaitForPassesAsync(IHost scanner, long passes, TimeSpan timeout)
    {
        var worker = scanner.Services.GetServices<IHostedService>().OfType<ScanWorker>().Single();
        var until = DateTime.UtcNow + timeout;
        while (worker.Passes < passes && DateTime.UtcNow < until) await Task.Delay(50);
        Assert.True(worker.Passes >= passes, $"the scanner finished {worker.Passes} passes, not {passes}");
    }

    // ---- the poll fallback -------------------------------------------------------------------------------------------

    [Fact]
    public async Task With_no_NOTIFY_at_all_a_pending_file_still_turns_clean_on_the_scanners_interval()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        using var scanner = ScannerOnTheInterval(clamd, intervalSeconds: 3);
        await scanner.StartAsync();
        try
        {
            await WaitForPassesAsync(scanner, 2, TimeSpan.FromSeconds(30));
            var id = await NewPendingDocumentAsync();                      // no download, no wake: nobody asks the scanner anything

            Assert.Equal("clean", await WaitForStatusAsync(id, "clean", TimeSpan.FromSeconds(15)));
        }
        finally { await scanner.StopAsync(); }
    }

    // ---- the listener's reconnect ------------------------------------------------------------------------------------

    private async Task<int?> ListenerBackendAsync()
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        return await admin.ExecuteScalarAsync<int?>("select pid from pg_stat_activity where usename = 'portico_scanner' and query like 'listen portico_scan_wake%' limit 1");
    }

    [Fact]
    public async Task A_listener_whose_connection_is_terminated_listens_again_and_a_NOTIFY_afterwards_still_gets_a_file_scanned()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        using var scanner = ScannerOnTheInterval(clamd, intervalSeconds: 60);          // only a wake can get a file scanned in the time this test allows
        await scanner.StartAsync();
        try
        {
            await WaitForPassesAsync(scanner, 2, TimeSpan.FromSeconds(30));
            var first = await ListenerBackendAsync();
            Assert.NotNull(first);
            var worker = scanner.Services.GetServices<IHostedService>().OfType<ScanWorker>().Single();
            var passesBefore = worker.Passes;                       // taken BEFORE the termination: the catch-up pass on reconnecting is the one after this number, however fast it runs
            await using (var admin = await fx.OpenPrivilegedAsync()) await admin.ExecuteScalarAsync<bool>("select pg_terminate_backend(@pid)", new { pid = first });

            int? second = null;
            var until = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < until && (second = await ListenerBackendAsync()) is null || second == first) await Task.Delay(200);
            Assert.True(second is not null && second != first, "the listener did not come back on a new connection");

            await WaitForPassesAsync(scanner, passesBefore + 1, TimeSpan.FromSeconds(30));    // its catch-up pass on reconnecting is done: what follows is the NOTIFY's doing
            var id = await NewPendingDocumentAsync();
            await using (var sender = await fx.OpenPrivilegedAsync()) await sender.ExecuteAsync("select pg_notify('portico_scan_wake', '')");

            Assert.Equal("clean", await WaitForStatusAsync(id, "clean", TimeSpan.FromSeconds(20)));
        }
        finally { await scanner.StopAsync(); }
    }

    // ---- the web side's coalescing ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_burst_of_wakes_is_one_NOTIFY_now_and_one_more_at_the_end_of_the_gap_and_a_later_wake_gets_its_own()
    {
        await using var source = NpgsqlDataSource.Create(fx.AppConnectionString);
        var wake = new PgNotifyScanWake(source, NullLogger<PgNotifyScanWake>.Instance);

        for (var i = 0; i < 20; i++) wake.Wake();
        await Task.Delay(PgNotifyScanWake.MinGap + TimeSpan.FromMilliseconds(600));
        Assert.Equal(20, wake.Wakes);
        Assert.Equal(2, wake.Notified);                          // the first at once, and ONE for everything that came in during the gap: no ask is lost, none is a flood

        await Task.Delay(PgNotifyScanWake.MinGap + TimeSpan.FromMilliseconds(100));
        wake.Wake();
        await Task.Delay(500);
        Assert.Equal(3, wake.Notified);                          // a wake a gap later is not held against the burst
    }

    [Fact]
    public async Task A_wake_a_moment_after_another_is_not_lost_it_goes_out_when_the_gap_ends()
    {
        await using var source = NpgsqlDataSource.Create(fx.AppConnectionString);
        var wake = new PgNotifyScanWake(source, NullLogger<PgNotifyScanWake>.Instance);

        wake.Wake();
        await Task.Delay(200);
        wake.Wake();                                             // inside the gap: the old behaviour dropped this one, and a document asked for here waited for the interval
        await Task.Delay(PgNotifyScanWake.MinGap + TimeSpan.FromMilliseconds(600));

        Assert.Equal(2, wake.Notified);
    }

    // ---- the guard's breadth ------------------------------------------------------------------------------------------

    public static TheoryData<string, string, string, string> Refusals => new()
    {
        { "createrole", "alter role portico_scanner createrole", "alter role portico_scanner nocreaterole", "create roles" },
        { "createdb", "alter role portico_scanner createdb", "alter role portico_scanner nocreatedb", "create databases" },
        { "replication", "alter role portico_scanner replication", "alter role portico_scanner noreplication", "replicate" },
        { "schema create", "grant create on schema public to portico_scanner", "revoke create on schema public from portico_scanner", "CREATE on a schema" },
        { "database create", "grant create on database \"{db}\" to portico_scanner", "revoke create on database \"{db}\" from portico_scanner", "CREATE on the database" },
    };

    private async Task WithGrantAsync(string grant, string revoke, Func<Task> body)
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        var db = await admin.ExecuteScalarAsync<string>("select current_database()");
        await admin.ExecuteAsync(grant.Replace("{db}", db));
        try { await body(); }
        finally { await admin.ExecuteAsync(revoke.Replace("{db}", db)); }
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task The_scanner_process_refuses_to_start_when_its_role_can(string what, string grant, string revoke, string words)
    {
        await WithGrantAsync(grant, revoke, async () =>
        {
            using var host = ScannerHost.Build([], new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Scanner:Worker:Enabled"] = "false" }, "Testing");

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

            Assert.Contains("portico_scanner", Flatten(ex));
            Assert.Contains(words, Flatten(ex));
        });
        _ = what;
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task The_web_process_refuses_to_start_when_the_scanner_role_can(string what, string grant, string revoke, string words)
    {
        await WithGrantAsync(grant, revoke, () =>
        {
            using var factory = new PorticoApiFactory(fx.AppConnectionString);

            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

            Assert.Contains("portico_scanner", Flatten(ex));
            Assert.Contains(words, Flatten(ex));
            return Task.CompletedTask;
        });
        _ = what;
    }

    // ---- what the scanner process takes and does ------------------------------------------------------------------------

    [Theory]
    [InlineData("--ConnectionStrings:Scanner=Host=x;Password=secret")]
    [InlineData("--Scanner:Clamd:Endpoint=tcp://x:1")]
    [InlineData("scanner")]
    public void The_scanner_process_takes_no_argument_but_the_role_so_no_credential_can_arrive_on_argv(string argument)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ScannerHost.Build(["--role", "scanner", argument], new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString }, "Testing"));

        Assert.Contains("--role", ex.Message);
        Assert.DoesNotContain("secret", ex.Message);              // and the refusal does not echo it
    }

    [Theory]
    [InlineData("--role")]
    [InlineData("--role=")]
    public void A_role_argument_with_no_value_is_refused_not_read_as_the_web_role(string argument) =>
        Assert.Throws<InvalidOperationException>(() => PorticoRoles.Resolve([argument]));

    [Fact]
    public void The_scanners_connection_uses_keepalive_unless_the_connection_string_chooses_one()
    {
        var env = new TestEnvironment("Production");
        var plain = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = "Host=h;Username=portico_scanner;Password=x;Database=d" }).Build();
        var chosen = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = "Host=h;Username=portico_scanner;Password=x;Database=d;Keepalive=7" }).Build();

        Assert.Equal(ScannerDataSource.DefaultKeepaliveSeconds, new NpgsqlConnectionStringBuilder(ScannerDataSource.Create(plain, env).Required.ConnectionString).KeepAlive);
        Assert.Equal(7, new NpgsqlConnectionStringBuilder(ScannerDataSource.Create(chosen, env).Required.ConnectionString).KeepAlive);
    }

    private sealed class TestEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Portico.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    [Fact]
    public async Task The_scanners_startup_check_fails_by_itself_when_there_is_no_clamd_endpoint_outside_Development_and_Testing()
    {
        // the check alone: no worker, no listener, nothing else in the container that would resolve the clamd provider for it
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Attachments:RootPath"] = Path.Combine(Path.GetTempPath(), $"portico-check-{Guid.NewGuid():N}") }).Build());
        services.AddSingleton<IHostEnvironment>(new TestEnvironment("Production") { ContentRootPath = Path.Combine(Path.GetTempPath(), "portico-check-content") });
        services.AddPorticoAttachmentStore();
        services.AddPorticoScanner();
        await using var provider = services.BuildServiceProvider();
        var check = new ScannerStartupCheck(provider, NullLogger<ScannerStartupCheck>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(default));

        Assert.Contains("Scanner:Clamd:Endpoint", ex.Message);
    }
}
