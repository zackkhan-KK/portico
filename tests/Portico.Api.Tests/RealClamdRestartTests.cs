// W2.9 (pilot-blocking) against the REAL daemon: a ClamAV container is restarted mid-run with AlertEncrypted OFF, and nothing is released as clean.
//
// NOT part of the ordinary suite: it needs docker and a ClamAV image, takes about a minute, and recreates a container. It does nothing unless PORTICO_REAL_CLAMD_RESTART=1 is set
// (artifacts/w2/w2.4/scripts/real-clamd-restart.sh sets it, owns the container and its database volume, and fails if this test did not actually run: see the marker it prints).
// What it does, with the real ScanRunner, the real database and the real ScanCanaryGate in the Production environment:
//   1. clamd with AlertEncrypted on: a plain PDF is scanned and cleared; a password-protected PDF is FOUND (infected: blocked), so the canaries and the daemon agree;
//   2. clamd is re-created WITHOUT AlertEncrypted (what a bad deploy or an upgrade does) on the same port and database volume;
//   3. while it comes up, and after, passes run over a new password-protected PDF: the document is never sent to clamd and never cleared; it stays pending with scan_paused in its audit;
//   4. the control: without the gate the same real daemon says "stream: OK" to that file (proved by asking it directly);
//   5. clamd is re-created WITH the option: scanning resumes by itself and the file is FOUND, not cleared.
using System.Diagnostics;
using System.Net.Sockets;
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

[Collection(PorticoCollection.Name)]
public sealed class RealClamdRestartTests(PorticoFixture fx)
{
    private const string Container = "portico-w29-clamd";
    private const string Volume = "portico-w29-clamdb";
    private const int Port = 55312;

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Portico.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static (int Exit, string Out) Docker(params string[] args)
    {
        var info = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, text);
    }

    private static void StartClamd(bool alertEncrypted)
    {
        Docker("rm", "-f", Container);
        var args = new List<string> { "run", "--rm", "-d", "--name", Container, "-p", $"127.0.0.1:{Port}:3310", "-v", $"{Volume}:/var/lib/clamav" };
        if (alertEncrypted) args.AddRange(["-e", "CLAMD_CONF_AlertEncrypted=yes"]);
        args.Add("clamav/clamav-debian:stable");
        var (exit, output) = Docker([.. args]);
        Assert.True(exit == 0, "could not start the clamd container: " + output);
    }

    private static async Task<bool> WaitForClamdAsync(TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", Port).WaitAsync(TimeSpan.FromSeconds(2));
                var stream = client.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes("zPING\0"));
                var buffer = new byte[16];
                var n = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                if (Encoding.ASCII.GetString(buffer, 0, n).StartsWith("PONG")) return true;
            }
            catch (Exception) { /* not up yet */ }
            await Task.Delay(1000);
        }
        return false;
    }

    private static async Task<string> AskAsync(byte[] content)
    {
        var provider = new ClamdEndpointProvider(ClamdEndpoint.Parse($"tcp://127.0.0.1:{Port}", TimeSpan.FromSeconds(20), AttachmentRules.HardMaxBytes));
        using var stream = new MemoryStream(content);
        return (await new ClamdClient(provider).ScanAsync(stream, default)).Detail;
    }

    private async Task<Guid> NewDocumentAsync(Guid tenant, byte[] content)
    {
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

    [Fact]
    public async Task A_real_clamd_restarted_mid_run_with_AlertEncrypted_off_releases_nothing_and_scanning_resumes_when_it_is_right_again()
    {
        if (Environment.GetEnvironmentVariable("PORTICO_REAL_CLAMD_RESTART") != "1") { Console.WriteLine("REAL-CLAMD-RESTART: skipped (PORTICO_REAL_CLAMD_RESTART is not 1)"); return; }
        Console.WriteLine("REAL-CLAMD-RESTART: running");

        var encryptedFile = new byte[] { }.Concat(ScanCanary.EncryptedPdf()).Concat(Encoding.ASCII.GetBytes("% a customer's password-protected file\n")).ToArray();
        await using var admin = await fx.OpenPrivilegedAsync();
        var tenant = await admin.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Real Clamd Town') returning id", new { s = $"rc-{Guid.NewGuid():N}"[..14] });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Scanner:Clamd:TimeoutSeconds"] = "20" }).Build();
        var endpoint = new ClamdEndpointProvider(ClamdEndpoint.Parse($"tcp://127.0.0.1:{Port}", TimeSpan.FromSeconds(20), AttachmentRules.HardMaxBytes));
        var client = new ClamdClient(endpoint);
        var gate = new ScanCanaryGate(client, config, new Env("Production"), NullLogger<ScanCanaryGate>.Instance);
        // A fresh runner (and so a fresh failure ledger, which holds a failed document back for a minute) per look, sharing the one gate: each pass below really examines the document.
        ScanRunner NewRunner() => new(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), fx.Factory.Services.GetRequiredService<IAttachmentStore>(), client, new ScanFailureLedger(), config,
            NullLogger<ScanRunner>.Instance, gate);

        try
        {
            // 1. the right configuration
            StartClamd(alertEncrypted: true);
            Assert.True(await WaitForClamdAsync(TimeSpan.FromMinutes(4)), "clamd (AlertEncrypted on) did not come up");
            var plain = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
            Assert.Equal(1, (await NewRunner().RunOnceAsync(default, new ScanScope(Tenant: tenant))).Clean);
            Assert.Equal("clean", await StatusAsync(plain));
            Assert.Contains("Heuristics.Encrypted.PDF FOUND", await AskAsync(encryptedFile));
            Console.WriteLine("REAL-CLAMD-RESTART: with AlertEncrypted on, the encrypted file is: " + await AskAsync(encryptedFile));

            // 2. the restart with the option off
            StartClamd(alertEncrypted: false);
            var encrypted = await NewDocumentAsync(tenant, encryptedFile);
            for (var pass = 0; pass < 6; pass++)                          // some passes fall in the restart window (unreachable), some after it (up, option off)
            {
                var result = await NewRunner().RunOnceAsync(default, new ScanScope(Tenant: tenant, Document: encrypted));
                Assert.Equal(0, result.Clean);
                Assert.Equal("pending", await StatusAsync(encrypted));
                await Task.Delay(TimeSpan.FromSeconds(4));
            }
            var upWithoutTheOption = await WaitForClamdAsync(TimeSpan.FromMinutes(4));
            Assert.True(upWithoutTheOption, "clamd (AlertEncrypted off) did not come up");
            var againstTheOptionOff = await NewRunner().RunOnceAsync(default, new ScanScope(Tenant: tenant, Document: encrypted));
            Assert.Equal(0, againstTheOptionOff.Clean);
            Assert.Equal("pending", await StatusAsync(encrypted));
            var audit = await AuditAsync(encrypted);
            Assert.DoesNotContain(audit, a => a.Action == "document.scan_status_set");                // no verdict at all
            Assert.Contains(audit, a => a.Action == "document.scan_failed" && a.Detail.StartsWith("scan_paused:") && a.Detail.Contains("it said: stream: OK"));

            // 3. the control: this is what an ungated scanner would have done with it
            var direct = await AskAsync(encryptedFile);
            Console.WriteLine("REAL-CLAMD-RESTART: with AlertEncrypted off, asked directly, the same file is: " + direct);
            Assert.Equal("stream: OK", direct);

            // 4. fixed again: scanning resumes on its own, and the file is blocked, not cleared
            StartClamd(alertEncrypted: true);
            Assert.True(await WaitForClamdAsync(TimeSpan.FromMinutes(4)), "clamd (AlertEncrypted on, again) did not come up");
            var another = await NewDocumentAsync(tenant, encryptedFile.Concat(Encoding.ASCII.GetBytes("% second\n")).ToArray());
            var resumed = await NewRunner().RunOnceAsync(default, new ScanScope(Tenant: tenant, Document: another));
            Assert.Equal(1, resumed.Infected);
            Assert.Equal("infected", await StatusAsync(another));
            Console.WriteLine("REAL-CLAMD-RESTART: after the option was back on, scanning resumed and the encrypted file is: infected (blocked)");
        }
        finally { Docker("rm", "-f", Container); }
    }

    [Fact]
    public async Task A_real_clamd_stopped_for_many_scan_intervals_strands_no_document_which_stays_pending_and_is_cleared_when_clamd_is_back()
    {
        // W6's deploy-1 proof t1-clamd-down-long: with clamd down for a long window the document ended `skipped` after five failed scans and was never released. The ledger's clock is
        // moved by hand (61 s a step: a scan interval is 15 s and the ledger's pause is 60 s, so each step is one pass that really looks), against the REAL daemon, which is really stopped.
        if (Environment.GetEnvironmentVariable("PORTICO_REAL_CLAMD_RESTART") != "1") { Console.WriteLine("REAL-CLAMD-DOWN: skipped (PORTICO_REAL_CLAMD_RESTART is not 1)"); return; }
        Console.WriteLine("REAL-CLAMD-DOWN: running");

        await using var admin = await fx.OpenPrivilegedAsync();
        var tenant = await admin.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Real Clamd Down Town') returning id", new { s = $"rd-{Guid.NewGuid():N}"[..14] });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Scanner:Clamd:TimeoutSeconds"] = "5" }).Build();
        var endpoint = new ClamdEndpointProvider(ClamdEndpoint.Parse($"tcp://127.0.0.1:{Port}", TimeSpan.FromSeconds(5), AttachmentRules.HardMaxBytes));
        var client = new ClamdClient(endpoint);
        var clock = DateTime.UtcNow;
        var ledger = new ScanFailureLedger { Clock = () => clock };
        var gate = new ScanCanaryGate(client, config, new Env("Production"), NullLogger<ScanCanaryGate>.Instance);
        var runner = new ScanRunner(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), fx.Factory.Services.GetRequiredService<IAttachmentStore>(), client, ledger, config,
            NullLogger<ScanRunner>.Instance, gate);

        try
        {
            StartClamd(alertEncrypted: true);
            Assert.True(await WaitForClamdAsync(TimeSpan.FromMinutes(4)), "clamd did not come up");
            var warm = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
            Assert.Equal(1, (await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant))).Clean);
            Assert.Equal("clean", await StatusAsync(warm));

            Docker("stop", "-t", "2", Container);                                  // clamd DOWN
            var doc = await NewDocumentAsync(tenant, AttachmentUnitTests.PdfBytes());
            for (var interval = 1; interval <= 10; interval++)                     // ten scans, twice what used to end a document
            {
                var pass = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
                Assert.Equal(0, pass.Clean);
                Assert.Equal("pending", await StatusAsync(doc));
                clock += TimeSpan.FromSeconds(61);
            }
            var down = await AuditAsync(doc);
            Assert.DoesNotContain(down, a => a.Action == "document.scan_status_set");        // no verdict of any kind, in particular not `skipped`
            Console.WriteLine($"REAL-CLAMD-DOWN: after 10 scans with clamd stopped the document is {await StatusAsync(doc)}, audit rows: {down.Count}");

            StartClamd(alertEncrypted: true);                                      // clamd BACK
            Assert.True(await WaitForClamdAsync(TimeSpan.FromMinutes(4)), "clamd did not come back");
            clock += TimeSpan.FromSeconds(61);
            var resumed = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            Assert.Equal(1, resumed.Clean);
            Assert.Equal("clean", await StatusAsync(doc));
            Console.WriteLine("REAL-CLAMD-DOWN: after clamd came back the document is: clean");
        }
        finally { Docker("rm", "-f", Container); }
    }
}
