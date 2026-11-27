// PILOT-READINESS gap 21c: the scanner credential leaves the web process.
//   * The web process holds no ConnectionStrings:Scanner (it refuses to start with one), registers no scan worker, scan runner or scanner data source, and when a
//     staff member asks for a document that is still pending it NOTIFYs a channel instead of calling a worker in its own process.
//   * The scan worker is a process of its own from the same binary (`--role scanner` or PORTICO_ROLE=scanner): it holds ConnectionStrings:Scanner and nothing else
//     (it refuses to start without it, or with the App or Auth login beside it), serves no HTTP, LISTENs on that channel, and still polls on an interval.
//   * The path pending -> clean -> downloadable is proved across two real operating-system processes.
using System.Diagnostics;
using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ScannerRoleTests(PorticoFixture fx)
{
    private const string Channel = "portico_scan_wake";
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

    private async Task<HttpResponseMessage> DownloadAsync(Guid id)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/staff/documents/{id}/download");
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static Dictionary<string, string?> Scanner(string scannerConnection, params (string Key, string? Value)[] more)
    {
        var settings = new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = scannerConnection, ["Scanner:Worker:Enabled"] = "false" };
        foreach (var (k, v) in more) settings[k] = v;
        return settings;
    }

    // ---- the web process ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_web_process_asks_for_a_scan_by_notifying_a_channel_a_pending_download_is_a_403_and_the_scanner_hears_it()
    {
        var id = await NewPendingDocumentAsync();
        await using var listener = await fx.OpenPrivilegedAsync();
        var heard = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Notification += (_, e) => heard.TrySetResult(e.Channel);
        await listener.ExecuteAsync($"listen {Channel}");
        var waiting = Task.Run(async () => { while (!heard.Task.IsCompleted) await listener.WaitAsync(TimeSpan.FromMilliseconds(200)); });

        var response = await DownloadAsync(id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);                  // nothing is served until a scan has said clean
        Assert.Equal(Channel, await heard.Task.WaitAsync(TimeSpan.FromSeconds(10)));  // and the scanner, wherever it runs, was asked to look
        await waiting;
    }

    [Fact]
    public void The_web_process_registers_no_scanner_credential_no_scan_worker_and_no_scan_runner()
    {
        var services = fx.Factory.Services;

        Assert.Null(services.GetService<ScannerDataSource>());
        Assert.Null(services.GetService<ScannerDbFactory>());
        Assert.Null(services.GetService<ScanRunner>());
        Assert.Empty(services.GetServices<IHostedService>().OfType<ScanWorker>());
        Assert.Null(services.GetService<ClamdClient>());
    }

    [Fact]
    public void The_web_process_refuses_to_start_when_ConnectionStrings_Scanner_is_set_so_the_credential_cannot_creep_back()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:Scanner", Flatten(ex));
        Assert.Contains("web", Flatten(ex), StringComparison.OrdinalIgnoreCase);
    }

    // ---- the scanner process ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_scanner_process_refuses_to_start_without_ConnectionStrings_Scanner()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ScannerHost.Build([], Scanner(""), "Testing"));

        Assert.Contains("ConnectionStrings:Scanner", ex.Message);
    }

    [Theory]
    [InlineData("ConnectionStrings:App")]
    [InlineData("ConnectionStrings:Auth")]
    public void The_scanner_process_refuses_to_start_with_another_login_beside_its_own(string key)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ScannerHost.Build([], Scanner(fx.ScannerConnectionString, (key, fx.AppConnectionString)), "Testing"));

        Assert.Contains(key, ex.Message);
    }

    [Fact]
    public async Task The_scanner_process_refuses_to_start_when_its_login_is_portico_app()
    {
        using var host = ScannerHost.Build([], Scanner(fx.AppConnectionString), "Testing");

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("ConnectionStrings:Scanner must log in as portico_scanner", Flatten(ex));
    }

    [Fact]
    public async Task The_scanner_process_serves_no_http_and_holds_no_request_services()
    {
        using var host = ScannerHost.Build([], Scanner(fx.ScannerConnectionString), "Testing");
        await host.StartAsync();
        try
        {
            Assert.Null(host.Services.GetService<Microsoft.AspNetCore.Hosting.Server.IServer>());
            Assert.Null(host.Services.GetService<RequestDb>());
            Assert.Null(host.Services.GetService<Npgsql.NpgsqlDataSource>());          // no App connection and no Auth connection
            Assert.NotNull(host.Services.GetService<ScanRunner>());
        }
        finally { await host.StopAsync(); }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Outside_Development_and_Testing_the_scanner_process_will_not_start_without_a_clamd_endpoint(string environment)
    {
        using var host = ScannerHost.Build([], Scanner(fx.ScannerConnectionString, ("Attachments:RootPath", Path.Combine(Path.GetTempPath(), $"portico-scanrole-{Guid.NewGuid():N}"))), environment);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

        Assert.Contains("Scanner:Clamd:Endpoint", Flatten(ex));
    }

    // ---- across two processes ---------------------------------------------------------------------------------------------

    private sealed class ScannerProcess : IDisposable
    {
        private readonly Process _process;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public string Output => string.Join('\n', _lines);
        public bool HasExited => _process.HasExited;
        public int ProcessId => _process.Id;

        public ScannerProcess(string connection, string clamdEndpoint, string root, int intervalSeconds)
        {
            var start = new ProcessStartInfo("dotnet", $"\"{Path.Combine(AppContext.BaseDirectory, "Portico.Api.dll")}\" --role scanner")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            };
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ConnectionStrings__Scanner"] = connection;
            start.Environment["Scanner__Clamd__Endpoint"] = clamdEndpoint;
            start.Environment["Attachments__RootPath"] = root;
            start.Environment["Scanner__Worker__Enabled"] = "true";
            start.Environment["Scanner__Worker__IntervalSeconds"] = intervalSeconds.ToString();
            _process = Process.Start(start)!;
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) _lines.Enqueue(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _lines.Enqueue(e.Data); };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public async Task<bool> WaitForAsync(string text, TimeSpan timeout)
        {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until)
            {
                if (Output.Contains(text, StringComparison.Ordinal)) return true;
                if (_process.HasExited) return Output.Contains(text, StringComparison.Ordinal);
                await Task.Delay(100);
            }
            return false;
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) { _process.Kill(entireProcessTree: true); _process.WaitForExit(10_000); } } catch (InvalidOperationException) { }
            _process.Dispose();
        }
    }

    [Fact]
    public async Task A_pending_file_becomes_clean_and_downloadable_across_two_processes_the_web_one_asks_and_the_scanner_one_decides()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        // a scan interval of a minute: only the NOTIFY from the web process can get this file scanned in the time the test allows
        using var scanner = new ScannerProcess(fx.ScannerConnectionString, clamd.Endpoint, Store.Root, intervalSeconds: 60);
        Assert.True(await scanner.WaitForAsync("Listening for scan wakes", TimeSpan.FromSeconds(60)), "the scanner process did not come up:\n" + scanner.Output);

        var id = await NewPendingDocumentAsync();
        var first = await DownloadAsync(id);                                          // the web process: 403, and a wake-up on the channel
        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);

        var until = DateTime.UtcNow.AddSeconds(30);
        string status;
        do { await Task.Delay(250); status = await StatusAsync(id); } while (status == "pending" && DateTime.UtcNow < until);
        Assert.True(status == "clean", $"status after 30 s: {status}\n{scanner.Output}");

        var second = await DownloadAsync(id);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(PdfBytes, await second.Content.ReadAsByteArrayAsync());

        // the verdict was written by the OTHER process's login, and the web process's pool has no connection of that login
        await using var admin = await fx.OpenPrivilegedAsync();
        Assert.True(await admin.ExecuteScalarAsync<long>("select count(*) from pg_stat_activity where usename = 'portico_scanner' and application_name = 'portico-scanner'") > 0);
        Assert.Equal("system", await admin.ExecuteScalarAsync<string>("select actor_type from audit_event where entity_id = @id and action like 'document.scan%' order by id desc limit 1", new { id }));
    }
}
