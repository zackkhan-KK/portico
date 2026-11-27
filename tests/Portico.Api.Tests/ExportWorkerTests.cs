// Flow 5, the WORKER half (W5.2): a staff admin requests a full export through the API, the export worker (in the scanner process's composition, the only
// holder of the portico_scanner login) claims the job, writes ONE ZIP (businesses.csv, submissions.csv, manifest.csv, each UTF-8 with a BOM) through
// the export store, and completes the job; the same API then downloads the file and every assertion below is made against the DATABASE.
//
// What each group proves:
//   * the red test: with no worker pass a requested export stays queued (it never reaches complete) and with one it does;
//   * tenant isolation: a job's file holds its own tenant's rows and none of another's; row counts reconcile against count(*);
//   * the lease: a job with a live lease is not claimed, an expired one is claimed again (attempt 2), a crash mid-write and a crash between the rename and the
//     completion each end in exactly ONE completed file, and a stale worker (its job claimed by another) is cut off and records nothing;
//   * a double claim: two workers at once complete the job once;
//   * the cell rules end to end: no cell of either data file starts with = + - @ tab or CR;
//   * the failure codes the worker writes, and the web process holding no worker.
// The scanner host is built in this process (Testing environment: its loops are off, the tests drive ExportRunner directly), as the scan tests do.
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Portico.Api.Features.Exports;
using Portico.Api.Features.Scanning;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ExportWorkerTests(PorticoFixture fx)
{
    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "portico-w52-" + Guid.NewGuid().ToString("N"));

    private PorticoApiFactory Web(string root, string perDay = "1000000") => new(fx.AppConnectionString, new Dictionary<string, string>
    {
        ["Exports:MaxRequestsPer24h"] = perDay, ["Exports:MaxDownloadOpensPerJob"] = "1000000", ["Export:StoragePath"] = root,
    });

    private IHost Worker(string root, int pageSize = 500, int leaseSeconds = 120) => ScannerHost.Build([], new Dictionary<string, string?>
    {
        ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Export:StoragePath"] = root,
        ["Exports:Worker:PageSize"] = pageSize.ToString(), ["Exports:Worker:LeaseSeconds"] = leaseSeconds.ToString(),
    }, "Testing");

    private static HttpClient Client(PorticoApiFactory host, string slug = "lakeforest") => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri($"https://{slug}.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private async Task ResetAsync(params Guid[] tenants)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        foreach (var t in tenants) await db.ExecuteAsync("delete from export_job where tenant_id = @t", new { t });
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static async Task<Guid> RequestAsync(HttpClient client, string cookie)
    {
        var response = await PostAsync(client, "/api/staff/exports", cookie);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> StatusAsync(HttpClient client, string cookie, Guid id)
    {
        var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}", cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<Dictionary<string, byte[]>> DownloadZipAsync(HttpClient client, string cookie, Guid id)
    {
        var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        return Unzip(await response.Content.ReadAsByteArrayAsync());
    }

    private static Dictionary<string, byte[]> Unzip(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var files = new Dictionary<string, byte[]>();
        foreach (var entry in zip.Entries)
        {
            using var ms = new MemoryStream();
            using (var s = entry.Open()) s.CopyTo(ms);
            files[entry.FullName] = ms.ToArray();
        }
        return files;
    }

    private static string Text(byte[] file)
    {
        Assert.True(file.Length >= 3 && file[0] == 0xEF && file[1] == 0xBB && file[2] == 0xBF, "each file in the ZIP is UTF-8 with a byte-order mark");
        return Encoding.UTF8.GetString(file, 3, file.Length - 3);
    }

    /// <summary>RFC 4180 rows: quoted cells with doubled quotes, CRLF or LF row ends.</summary>
    private static List<string[]> Csv(string text)
    {
        var rows = new List<string[]>(); var row = new List<string>(); var cell = new StringBuilder(); var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add([.. row]); row.Clear(); i++; }
            else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add([.. row]); row.Clear(); }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add([.. row]); }
        return rows;
    }

    private async Task<(HashSet<Guid> Businesses, HashSet<Guid> Submissions)> DbIdsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return ((await db.QueryAsync<Guid>("select id from business where tenant_id = @tenant", new { tenant })).ToHashSet(),
                (await db.QueryAsync<Guid>("select id from submission where tenant_id = @tenant", new { tenant })).ToHashSet());
    }

    private async Task<(long Businesses, long Submissions)> DbCountsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.ExecuteScalarAsync<long>("select count(*) from business where tenant_id = @tenant", new { tenant }),
                await db.ExecuteScalarAsync<long>("select count(*) from submission where tenant_id = @tenant", new { tenant }));
    }

    private async Task<T?> ScalarAsync<T>(string sql, object args)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<T>(sql, args);
    }

    private async Task<Guid> AddBusinessAsync(Guid tenant, string legalName, string? phone = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>(
            "insert into business (tenant_id, legal_name, contact_phone, source) values (@tenant, @legalName, @phone, 'staff') returning id", new { tenant, legalName, phone });
    }

    private static int ZipCount(string root, Guid tenant) => Directory.Exists(Path.Combine(root, "exports", tenant.ToString())) ? Directory.GetFiles(Path.Combine(root, "exports", tenant.ToString()), "*.zip").Length : 0;

    private static string[] Parts(string root, Guid tenant) => Directory.Exists(Path.Combine(root, "exports", tenant.ToString())) ? Directory.GetFiles(Path.Combine(root, "exports", tenant.ToString()), "*.part") : [];

    // ------------------------------------------------------------------------------------------ the red test and the loop

    [Fact]
    public async Task An_export_requested_through_the_API_stays_queued_until_the_worker_runs_then_reaches_complete_and_the_ZIP_matches_the_database()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        Assert.Equal("queued", (await StatusAsync(client, cookie, id)).GetProperty("status").GetString());   // RED before the worker existed: nothing ever moved it on

        using var worker = Worker(root, pageSize: 7);
        var pass = await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.Completed);
        var status = await StatusAsync(client, cookie, id);
        Assert.Equal("complete", status.GetProperty("status").GetString());
        Assert.False(status.TryGetProperty("storage_key", out _));                                              // the key never leaves the server
        var files = await DownloadZipAsync(client, cookie, id);
        Assert.Equal(["businesses.csv", "manifest.csv", "submissions.csv"], files.Keys.Order().ToArray());

        var businesses = Csv(Text(files["businesses.csv"]));
        var submissions = Csv(Text(files["submissions.csv"]));
        var manifest = Csv(Text(files["manifest.csv"]));
        Assert.Equal(ExportCsv.BusinessColumns, businesses[0]);
        Assert.Equal(ExportCsv.SubmissionColumns, submissions[0]);
        Assert.Equal(ExportCsv.ManifestColumns, manifest[0]);

        var (dbBusinesses, dbSubmissions) = await DbIdsAsync(fx.LakeForestId);
        Assert.Equal(dbBusinesses, businesses.Skip(1).Select(r => Guid.Parse(r[0])).ToHashSet());
        Assert.Equal(dbSubmissions, submissions.Skip(1).Select(r => Guid.Parse(r[0])).ToHashSet());
        Assert.Equal(dbBusinesses.Count, businesses.Count - 1);                                                 // no row twice
        var counts = await DbCountsAsync(fx.LakeForestId);
        Assert.Equal(counts.Businesses + counts.Submissions, status.GetProperty("row_count").GetInt64());      // row_count reconciles against count(*)
        Assert.Equal(counts.Businesses.ToString(), manifest.Single(r => r[0] == "businesses.csv")[1]);        // and so do the per-file counts
        Assert.Equal(counts.Submissions.ToString(), manifest.Single(r => r[0] == "submissions.csv")[1]);
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where action = 'export.completed' and entity_id = @id", new { id }));
        Assert.Equal(1, ZipCount(root, fx.LakeForestId));                                                       // exactly one file for the job, no temp left behind
    }

    [Fact]
    public async Task A_pass_with_nothing_to_do_does_nothing()
    {
        await ResetAsync(fx.LakeForestId, fx.OtherCityId);
        using var worker = Worker(NewRoot());
        var pass = await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default);
        Assert.Equal(new ExportPass(0, 0, 0, 0, false), pass);
    }

    // ------------------------------------------------------------------------------------------ tenant isolation

    [Fact]
    public async Task A_jobs_file_holds_its_own_tenants_rows_and_none_of_another_tenants()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId, fx.OtherCityId);
        var markA = "ISO-A-" + Guid.NewGuid().ToString("N")[..8]; var markB = "ISO-B-" + Guid.NewGuid().ToString("N")[..8];
        var idA = await AddBusinessAsync(fx.LakeForestId, markA); var idB = await AddBusinessAsync(fx.OtherCityId, markB);
        using var web = Web(root);
        var lake = Client(web); var other = Client(web, "othercity");
        var cookieA = await StaffLogin.SignInAsync(lake, fx.LakeAdmin); var cookieB = await StaffLogin.SignInAsync(other, fx.OtherAdmin);
        var jobA = await RequestAsync(lake, cookieA); var jobB = await RequestAsync(other, cookieB);

        using var worker = Worker(root, pageSize: 50);
        var pass = await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default);

        Assert.Equal(2, pass.Completed);
        var a = Text((await DownloadZipAsync(lake, cookieA, jobA))["businesses.csv"]);
        var b = Text((await DownloadZipAsync(other, cookieB, jobB))["businesses.csv"]);
        Assert.Contains(markA, a); Assert.DoesNotContain(markB, a);
        Assert.Contains(markB, b); Assert.DoesNotContain(markA, b);
        var (idsA, _) = await DbIdsAsync(fx.LakeForestId); var (idsB, _) = await DbIdsAsync(fx.OtherCityId);
        Assert.Equal(idsA, Csv(a).Skip(1).Select(r => Guid.Parse(r[0])).ToHashSet());
        Assert.Equal(idsB, Csv(b).Skip(1).Select(r => Guid.Parse(r[0])).ToHashSet());
        Assert.DoesNotContain(idB, idsA); Assert.DoesNotContain(idA, idsB);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "exports", fx.LakeForestId.ToString()), "*" + jobB + "*"));   // tenant A's folder holds no file of tenant B's job
    }

    // ------------------------------------------------------------------------------------------ the lease, crashes and a double claim

    [Fact]
    public async Task A_live_lease_is_not_claimed_an_expired_one_is_and_a_crash_mid_write_ends_in_exactly_one_completed_file()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var first = Worker(root, pageSize: 2);
        var runnerA = first.Services.GetRequiredService<ExportRunner>();
        runnerA.Hook = (stage, page) => stage == ExportStage.PageWritten && page == 1 ? throw new ExportCrash("after page 1") : Task.CompletedTask;
        await Assert.ThrowsAsync<ExportCrash>(() => runnerA.RunOnceAsync(default, fx.LakeForestId));
        Assert.Equal("running", await ScalarAsync<string>("select status from export_job where id = @id", new { id }));      // the process died: nothing was recorded

        using var second = Worker(root, pageSize: 2);
        var runnerB = second.Services.GetRequiredService<ExportRunner>();
        Assert.Equal(0, (await runnerB.RunOnceAsync(default, fx.LakeForestId)).Claimed);                                    // the lease is live: not claimable
        await using (var db = await fx.OpenPrivilegedAsync()) await db.ExecuteAsync("update export_job set lease_until = now() - interval '1 second' where id = @id", new { id });
        // A kill -9 does not unwind, so it leaves its temp file behind: plant attempt 1's, named <job>.<attempt>.zip.part.
        var partPath = Path.Combine(root, "exports", fx.LakeForestId.ToString(), id + ".1.zip.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        await File.WriteAllTextAsync(partPath, new string('x', 5000));

        var pass = await runnerB.RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.Completed);
        Assert.Equal(2, await ScalarAsync<int>("select attempts from export_job where id = @id", new { id }));
        Assert.Equal("complete", (await StatusAsync(client, cookie, id)).GetProperty("status").GetString());
        Assert.False(File.Exists(Path.Combine(root, "exports", fx.LakeForestId.ToString(), id + ".2.zip.part")), "attempt 2 renamed its own temp file");
        Assert.True(File.Exists(partPath), "attempt 2 deleted only its OWN temp file: attempt 1's is not its to touch (a retention sweep's)");
        Assert.Equal(new FileInfo(partPath).Length, 5000);
        Assert.Equal(1, ZipCount(root, fx.LakeForestId));                                                                    // one file, never two
        var businesses = Csv(Text((await DownloadZipAsync(client, cookie, id))["businesses.csv"]));
        Assert.Equal((await DbCountsAsync(fx.LakeForestId)).Businesses, businesses.Count - 1);
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where action = 'export.completed' and entity_id = @id", new { id }));
        Assert.Equal(2, await ScalarAsync<long>("select count(*) from audit_event where action = 'export.started' and entity_id = @id", new { id }));
    }

    [Fact]
    public async Task A_crash_between_the_rename_and_the_completion_is_finished_by_the_next_worker_with_one_completed_file()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var first = Worker(root);
        var runnerA = first.Services.GetRequiredService<ExportRunner>();
        runnerA.Hook = (stage, _) => stage == ExportStage.AfterRename ? throw new ExportCrash("after the rename") : Task.CompletedTask;
        await Assert.ThrowsAsync<ExportCrash>(() => runnerA.RunOnceAsync(default, fx.LakeForestId));
        Assert.Equal(1, ZipCount(root, fx.LakeForestId));                                                                    // the file is there ...
        Assert.Equal("running", await ScalarAsync<string>("select status from export_job where id = @id", new { id }));    // ... and the job says it is not finished
        await using (var db = await fx.OpenPrivilegedAsync()) await db.ExecuteAsync("update export_job set lease_until = now() - interval '1 second' where id = @id", new { id });

        using var second = Worker(root);
        var pass = await second.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.Completed);
        Assert.Equal(1, ZipCount(root, fx.LakeForestId));                                                                    // overwritten in place, not duplicated
        Assert.Equal("complete", (await StatusAsync(client, cookie, id)).GetProperty("status").GetString());
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from export_job where id = @id and status = 'complete'", new { id }));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where action = 'export.completed' and entity_id = @id", new { id }));
    }

    [Fact]
    public async Task Two_workers_at_once_complete_the_job_once()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var a = Worker(root, pageSize: 100); using var b = Worker(root, pageSize: 100);
        var passes = await Task.WhenAll(a.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId),
                                        b.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId));

        Assert.Equal(1, passes.Sum(p => p.Claimed));                                                                         // the job was claimed ONCE
        Assert.Equal(1, passes.Sum(p => p.Completed));
        Assert.Equal(1, await ScalarAsync<int>("select attempts from export_job where id = @id", new { id }));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where action = 'export.completed' and entity_id = @id", new { id }));
        Assert.Equal(1, ZipCount(root, fx.LakeForestId));
    }

    [Fact]
    public async Task A_worker_whose_job_was_claimed_by_another_is_cut_off_and_records_nothing()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var stale = Worker(root, pageSize: 2);
        var runner = stale.Services.GetRequiredService<ExportRunner>();
        runner.Hook = async (stage, page) =>
        {
            if (stage != ExportStage.PageWritten || page != 1) return;
            await using var db = await fx.OpenPrivilegedAsync();     // another worker took the job over while this one was writing
            await db.ExecuteAsync("update export_job set attempts = attempts + 1, lease_until = now() + interval '10 minutes' where id = @id", new { id });
        };
        var pass = await runner.RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.LeaseLost);
        Assert.Equal(0, pass.Completed + pass.Failed);
        Assert.Equal("running", await ScalarAsync<string>("select status from export_job where id = @id", new { id }));
        Assert.Equal(0, ZipCount(root, fx.LakeForestId));                                                                    // nothing was published
        Assert.Empty(Parts(root, fx.LakeForestId));                                                                          // and its own temp file is gone
        Assert.Equal(0, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action in ('export.completed', 'export.failed')", new { id }));
    }

    [Fact]
    public async Task The_lease_is_renewed_on_every_page_while_the_file_is_written()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);
        var seen = new List<DateTime>();

        using var worker = Worker(root, pageSize: 2, leaseSeconds: 60);
        var runner = worker.Services.GetRequiredService<ExportRunner>();
        runner.Hook = async (stage, _) =>
        {
            if (stage != ExportStage.PageWritten) return;
            seen.Add(await ScalarAsync<DateTime>("select lease_until from export_job where id = @id", new { id }));
        };
        await runner.RunOnceAsync(default, fx.LakeForestId);

        Assert.True(seen.Count >= 2, "the fixture has more than two rows, so there are at least two pages");
        for (var i = 1; i < seen.Count; i++) Assert.True(seen[i] > seen[i - 1], $"the lease moved forward after page {i + 1}");
    }

    // ------------------------------------------------------------------------------------------ the cell rules end to end

    [Fact]
    public async Task Formula_injection_end_to_end_no_cell_of_either_data_file_starts_with_a_formula_character()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        var evil = await AddBusinessAsync(fx.LakeForestId, "=HYPERLINK(\"http://evil.test\",\"click\")", "+1 555 0100");
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var worker = Worker(root);
        await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);
        var files = await DownloadZipAsync(client, cookie, id);

        var row = Csv(Text(files["businesses.csv"])).Single(r => r[0] == evil.ToString());
        Assert.Equal("'=HYPERLINK(\"http://evil.test\",\"click\")", row[1]);
        Assert.Equal("'+1 555 0100", row[7]);
        foreach (var name in new[] { "businesses.csv", "submissions.csv", "manifest.csv" })
            foreach (var r in Csv(Text(files[name])))
                foreach (var cell in r)
                    Assert.False(cell.Length > 0 && "=+-@\t\r".Contains(cell[0]), $"{name}: a cell starts with a formula character: {cell}");
    }

    // ------------------------------------------------------------------------------------------ failure codes, and the web process

    [Fact]
    public async Task A_store_that_cannot_be_written_fails_the_job_with_storage_error_and_audits_it()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "exports"), "a file where the exports directory should be");
        await ResetAsync(fx.LakeForestId);
        using var web = Web(NewRoot());
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var worker = Worker(root);
        var pass = await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.Failed);
        var status = await StatusAsync(client, cookie, id);
        Assert.Equal("failed", status.GetProperty("status").GetString());
        Assert.Equal("storage_error", status.GetProperty("failure_code").GetString());
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where action = 'export.failed' and entity_id = @id and (after->>'failure_code') = 'storage_error'", new { id }));
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/staff/exports", cookie)).StatusCode);          // the tenant is free to ask again
    }

    [Fact]
    public async Task Three_storage_errors_in_a_row_do_not_lock_the_tenant_out_of_requesting_again()
    {
        var root = NewRoot();
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "exports"), "a file where the exports directory should be");   // every attempt fails with storage_error
        await ResetAsync(fx.LakeForestId);
        using var web = Web(NewRoot(), perDay: "3");
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        using var worker = Worker(root);
        var runner = worker.Services.GetRequiredService<ExportRunner>();

        for (var i = 1; i <= 4; i++)    // a cap of 3: a fourth request is only possible if the first three did not count
        {
            var response = await PostAsync(client, "/api/staff/exports", cookie);
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"request {i} was {(int)response.StatusCode}: the failed exports used up the cap");
            Assert.Equal(1, (await runner.RunOnceAsync(default, fx.LakeForestId)).Failed);
        }
        Assert.Equal(4, await ScalarAsync<long>("select count(*) from export_job where tenant_id = @t and failure_code = 'storage_error'", new { t = fx.LakeForestId }));
    }

    [Fact]
    public async Task The_temp_file_is_named_for_its_attempt_while_the_file_is_written()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);
        string[]? seen = null;

        using var worker = Worker(root, pageSize: 2);
        var runner = worker.Services.GetRequiredService<ExportRunner>();
        runner.Hook = (stage, page) => { if (stage == ExportStage.PageWritten && page == 1) seen = Parts(root, fx.LakeForestId).Select(Path.GetFileName).ToArray()!; return Task.CompletedTask; };
        await runner.RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal([$"{id}.1.zip.part"], seen);                 // <job>.<attempt>.zip.part, while it is being written
        Assert.Empty(Parts(root, fx.LakeForestId));               // and gone once it is the .zip
    }

    [Fact]
    public async Task The_export_store_is_private_directories_0700_and_the_ZIP_0600()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);

        using var worker = Worker(root);
        await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);

        var tenantDir = Path.Combine(root, "exports", fx.LakeForestId.ToString());
        const UnixFileMode dir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.Equal(dir, File.GetUnixFileMode(root));
        Assert.Equal(dir, File.GetUnixFileMode(Path.Combine(root, "exports")));
        Assert.Equal(dir, File.GetUnixFileMode(tenantDir));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(tenantDir, id + ".zip")));
    }

    [Fact]
    public async Task Every_file_in_the_ZIP_starts_with_a_UTF8_byte_order_mark_the_manifest_included()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);
        using var worker = Worker(root);
        await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);

        var files = await DownloadZipAsync(client, cookie, id);

        Assert.Equal(["businesses.csv", "manifest.csv", "submissions.csv"], files.Keys.Order().ToArray());
        foreach (var (name, bytes) in files)
            Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"{name} does not start with the UTF-8 byte-order mark");
    }

    [Fact]
    public async Task The_manifest_says_the_two_files_are_read_separately_and_may_differ_on_a_busy_tenant()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var id = await RequestAsync(client, cookie);
        using var worker = Worker(root);
        await worker.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, fx.LakeForestId);

        var manifest = Csv(Text((await DownloadZipAsync(client, cookie, id))["manifest.csv"]));

        Assert.Equal(ExportCsv.ManifestColumns, manifest[0]);
        foreach (var row in manifest.Skip(1))
            Assert.Contains("separately", row[3]);
    }

    [Theory]
    [InlineData(typeof(IOException), "storage_error")]
    [InlineData(typeof(UnauthorizedAccessException), "storage_error")]
    [InlineData(typeof(InvalidDataException), "storage_error")]
    [InlineData(typeof(NpgsqlException), "source_error")]
    [InlineData(typeof(InvalidOperationException), "internal")]
    public void Each_failure_path_writes_the_code_the_database_allows(Type exceptionType, string expected) =>
        Assert.Equal(expected, ExportRunner.FailureCode((Exception)Activator.CreateInstance(exceptionType)!));

    [Fact]
    public async Task A_database_error_is_a_source_error_and_a_postgres_error_is_too()
    {
        var pg = new PostgresException("boom", "ERROR", "ERROR", "XX000");
        await Task.CompletedTask;
        Assert.Equal("source_error", ExportRunner.FailureCode(pg));
    }

    // ------------------------------------------------------------------------------------------ across two real processes (the API-level flow 5)

    /// <summary>The scanner process as a real OS process (--role scanner), the way it runs in production: its own login, its own loop, no HTTP.</summary>
    private sealed class ScannerProcess : IDisposable
    {
        private readonly System.Diagnostics.Process _process;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public string Output => string.Join('\n', _lines);

        public ScannerProcess(string connection, string exportRoot, string attachmentsRoot)
        {
            var start = new System.Diagnostics.ProcessStartInfo("dotnet", $"\"{Path.Combine(AppContext.BaseDirectory, "Portico.Api.dll")}\" --role scanner")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            };
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ConnectionStrings__Scanner"] = connection;
            start.Environment["Scanner__Clamd__Endpoint"] = "tcp://127.0.0.1:1";     // never asked: the scan loops are off in this test
            start.Environment["Scanner__Worker__Enabled"] = "false";
            start.Environment["Attachments__RootPath"] = attachmentsRoot;
            start.Environment["Export__StoragePath"] = exportRoot;
            start.Environment["Exports__Worker__Enabled"] = "true";
            start.Environment["Exports__Worker__IntervalSeconds"] = "1";
            _process = System.Diagnostics.Process.Start(start)!;
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) _lines.Enqueue(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _lines.Enqueue(e.Data); };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) { _process.Kill(entireProcessTree: true); _process.WaitForExit(10_000); } } catch (InvalidOperationException) { }
            _process.Dispose();
        }
    }

    [Fact]
    public async Task Flow_5_across_two_processes_a_staff_admin_requests_an_export_the_scanner_process_builds_it_and_the_download_matches_the_database()
    {
        var root = NewRoot();
        var attachments = NewRoot();
        Directory.CreateDirectory(attachments);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(attachments, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root);
        var client = Client(web);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        using var scanner = new ScannerProcess(fx.ScannerConnectionString, root, attachments);
        var id = await RequestAsync(client, cookie);

        JsonElement status = default;
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while (DateTime.UtcNow < until)
        {
            status = await StatusAsync(client, cookie, id);
            if (status.GetProperty("status").GetString() is "complete" or "failed") break;
            await Task.Delay(500);
        }

        Assert.True(status.GetProperty("status").GetString() == "complete", $"the job did not complete; status {status}; scanner output:\n{scanner.Output}");
        var files = await DownloadZipAsync(client, cookie, id);
        var (dbBusinesses, dbSubmissions) = await DbIdsAsync(fx.LakeForestId);
        Assert.Equal(dbBusinesses, Csv(Text(files["businesses.csv"])).Skip(1).Select(r => Guid.Parse(r[0])).ToHashSet());
        Assert.Equal(dbSubmissions, Csv(Text(files["submissions.csv"])).Skip(1).Select(r => Guid.Parse(r[0])).ToHashSet());
        var counts = await DbCountsAsync(fx.LakeForestId);
        Assert.Equal(counts.Businesses + counts.Submissions, status.GetProperty("row_count").GetInt64());
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.requested'", new { id }));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.started' and actor_type = 'system'", new { id }));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.completed' and actor_type = 'system'", new { id }));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.downloaded'", new { id }));
    }

    [Fact]
    public void The_web_process_holds_no_export_worker()
    {
        using var web = Web(NewRoot());
        using var _ = web.CreateClient();
        Assert.Null(web.Services.GetService<ExportRunner>());
        Assert.DoesNotContain(web.Services.GetServices<IHostedService>(), s => s is ExportWorker);
    }
}
