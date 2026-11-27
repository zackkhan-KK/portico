// Export RETENTION (W5.3, PILOT-READINESS gap 26): the sweep in the scanner process deletes finished exports once their one-hour download window has passed, orphaned ZIPs of failed
// jobs, and stale <job>.<attempt>.zip.part files, on the database's say-so (export_purge_candidates, export_part_purgeable) and with an audit row (export.purged) per deleted ZIP.
// It never leaves exports/<tenant>/, never follows a link, and never touches a running job's live temp file or a download still inside its window.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Portico.Api.Features.Exports;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Export;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ExportRetentionTests(PorticoFixture fx)
{
    private const string RootMarker = ".portico-exports-root";   // written by the store when it creates exports/; a volume that is not mounted has no such file

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "portico-w53-" + Guid.NewGuid().ToString("N"));

    private PorticoApiFactory Web(string root) => new(fx.AppConnectionString, new Dictionary<string, string>
    {
        ["Exports:MaxRequestsPer24h"] = "1000000", ["Exports:MaxDownloadOpensPerJob"] = "1000000", ["Export:StoragePath"] = root,
    });

    private IHost Scanner(string root, int? batchSize = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Export:StoragePath"] = root,
        };
        if (batchSize is { } b) settings["Exports:Retention:BatchSize"] = b.ToString();
        return ScannerHost.Build([], settings, "Testing");
    }

    private static HttpClient Client(PorticoApiFactory host, string slug) => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri($"https://{slug}.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private async Task ResetAsync(params Guid[] tenants)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        foreach (var t in tenants) await db.ExecuteAsync("delete from export_job where tenant_id = @t", new { t });
    }

    private async Task<T?> ScalarAsync<T>(string sql, object args)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<T>(sql, args);
    }

    private async Task ExecAsync(string sql, object args)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync(sql, args);
    }

    /// <summary>A real export, made by the worker: requested through the API, built by the runner. Returns the job id.</summary>
    private async Task<Guid> MakeExportAsync(PorticoApiFactory web, IHost scanner, string slug, StaffSeed admin, Guid tenant)
    {
        var client = Client(web, slug);
        var cookie = await StaffLogin.SignInAsync(client, admin);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/staff/exports") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Cookie", cookie);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        Assert.Equal(1, (await scanner.Services.GetRequiredService<ExportRunner>().RunOnceAsync(default, tenant)).Completed);
        return id;
    }

    private Task AgeAsync(Guid id, string interval) =>
        ExecAsync("update export_job set completed_at = now() - @age::interval, created_at = now() - @age::interval - interval '5 minutes' where id = @id", new { id, age = interval });

    private static string ZipPath(string root, Guid tenant, Guid job) => Path.Combine(root, "exports", tenant.ToString(), job + ".zip");

    private static string PartPath(string root, Guid tenant, Guid job, int attempt) => Path.Combine(root, "exports", tenant.ToString(), $"{job}.{attempt}.zip.part");

    private static async Task<HttpStatusCode> DownloadAsync(PorticoApiFactory web, string slug, StaffSeed admin, Guid id)
    {
        var client = Client(web, slug);
        var cookie = await StaffLogin.SignInAsync(client, admin);
        return (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie)).StatusCode;
    }

    [Fact]
    public async Task An_expired_exports_file_is_gone_the_download_is_410_and_one_export_purged_audit_row_is_written()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        Assert.True(File.Exists(ZipPath(root, fx.LakeForestId, id)));

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.ZipsDeleted);
        Assert.False(File.Exists(ZipPath(root, fx.LakeForestId, id)));
        Assert.Equal(HttpStatusCode.Gone, await DownloadAsync(web, "lakeforest", fx.LakeAdmin, id));
        Assert.NotNull(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged' and actor_type = 'system'", new { id }));
        Assert.Equal(0, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged' and after::text like '%exports/%'", new { id }));

        var again = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);   // a second pass finds nothing: idempotent
        Assert.Equal(new PurgePass(0, 0, 0, 0), again);
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged'", new { id }));
    }

    [Fact]
    public async Task A_download_still_inside_its_window_is_untouched_and_the_purge_boundary_is_the_download_boundary()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var live = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(live, "59 minutes");

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(0, pass.ZipsDeleted);
        Assert.True(File.Exists(ZipPath(root, fx.LakeForestId, live)));
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id = live }));
        Assert.Equal(HttpStatusCode.OK, await DownloadAsync(web, "lakeforest", fx.LakeAdmin, live));

        await AgeAsync(live, "61 minutes");                                                                                 // two minutes later: past the window, so purged AND 410
        var later = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);
        Assert.Equal(1, later.ZipsDeleted);
        Assert.Equal(HttpStatusCode.Gone, await DownloadAsync(web, "lakeforest", fx.LakeAdmin, live));
    }

    [Fact]
    public async Task A_running_attempts_temp_file_is_untouched_and_a_stale_attempts_is_removed()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var expired = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);   // the tenant has a candidate, so this pass lists its directory
        await AgeAsync(expired, "2 hours");
        var client = Client(web, "lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/staff/exports") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Cookie", cookie);
        var id = JsonDocument.Parse(await (await client.SendAsync(request)).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        await ExecAsync("update export_job set status = 'running', attempts = 2, lease_until = now() + interval '2 minutes' where id = @id", new { id });
        Directory.CreateDirectory(Path.GetDirectoryName(PartPath(root, fx.LakeForestId, id, 1))!);
        await File.WriteAllTextAsync(PartPath(root, fx.LakeForestId, id, 1), "stale attempt");
        await File.WriteAllTextAsync(PartPath(root, fx.LakeForestId, id, 2), "the live attempt");

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.ZipsDeleted);
        Assert.Equal(1, pass.PartsDeleted);
        Assert.False(File.Exists(PartPath(root, fx.LakeForestId, id, 1)), "the stale attempt's temp file is removed");
        Assert.True(File.Exists(PartPath(root, fx.LakeForestId, id, 2)), "the running attempt's temp file, its lease live, is not touched");
    }

    [Fact]
    public async Task Another_tenants_files_are_never_touched_by_a_pass_for_one_tenant()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId, fx.OtherCityId);
        using var web = Web(root); using var scanner = Scanner(root);
        var mine = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        var theirs = await MakeExportAsync(web, scanner, "othercity", fx.OtherAdmin, fx.OtherCityId);
        await AgeAsync(mine, "2 hours"); await AgeAsync(theirs, "2 hours");
        var strayPart = PartPath(root, fx.OtherCityId, theirs, 1);
        await File.WriteAllTextAsync(strayPart, "other tenant's stale part");

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.ZipsDeleted);
        Assert.False(File.Exists(ZipPath(root, fx.LakeForestId, mine)));
        Assert.True(File.Exists(ZipPath(root, fx.OtherCityId, theirs)), "a pass for tenant A leaves tenant B's expired export alone");
        Assert.True(File.Exists(strayPart), "and tenant B's stale part");
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id = theirs }));

        var all = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default);                         // the whole sweep reaches tenant B as well
        Assert.False(File.Exists(ZipPath(root, fx.OtherCityId, theirs)));
        Assert.False(File.Exists(strayPart));
        Assert.Equal(1, all.ZipsDeleted);
    }

    [Fact]
    public async Task A_failed_jobs_orphan_ZIP_is_deleted_and_audited()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await ExecAsync("update export_job set status = 'failed', failure_code = 'internal', storage_key = null, completed_at = null, created_at = now() - interval '3 hours' where id = @id", new { id });

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, pass.ZipsDeleted);
        Assert.False(File.Exists(ZipPath(root, fx.LakeForestId, id)));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged'", new { id }));
    }

    [Fact]
    public async Task A_link_is_refused_never_followed_and_nothing_outside_the_tenants_directory_is_deleted()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        var outside = Path.Combine(Path.GetTempPath(), "portico-w53-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.zip");
        await File.WriteAllTextAsync(secret, "secret");
        File.Delete(ZipPath(root, fx.LakeForestId, id));
        File.CreateSymbolicLink(ZipPath(root, fx.LakeForestId, id), secret);                                                 // the expired export's file is now a link to somewhere else

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(0, pass.ZipsDeleted);
        Assert.Equal(1, pass.Refused);
        Assert.True(File.Exists(secret), "the target of the link is untouched");
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));          // not marked: nothing was purged, the next pass sees it again
    }

    [Fact]
    public async Task A_stalled_then_revived_worker_leaves_no_unpurged_unaudited_ZIP()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        // the worker stalled: its attempts are used up and its lease ran out long ago, with its ZIP already renamed into place
        await ExecAsync("update export_job set status = 'running', attempts = 3, lease_until = now() - interval '30 minutes', completed_at = null, created_at = now() - interval '3 hours' where id = @id", new { id });
        var purger = scanner.Services.GetRequiredService<ExportPurger>();

        var first = await purger.RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(new PurgePass(0, 0, 0, 0), first);
        Assert.True(File.Exists(ZipPath(root, fx.LakeForestId, id)), "a running job's file is never deleted: the worker may still revive and complete");
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));

        await ExecAsync("update export_job set status = 'complete', lease_until = null, completed_at = now() - interval '2 hours' where id = @id", new { id });   // it revived and completed
        var second = await purger.RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, second.ZipsDeleted);
        Assert.False(File.Exists(ZipPath(root, fx.LakeForestId, id)));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged'", new { id }));
    }

    [Fact]
    public async Task A_linked_tenant_directory_is_refused_not_empty_and_no_candidate_is_marked_purged()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        var directory = Path.Combine(root, "exports", fx.LakeForestId.ToString());
        Directory.Move(directory, directory + "-moved");
        Directory.CreateSymbolicLink(directory, directory + "-moved");                    // the tenant directory is now a link

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(0, pass.ZipsDeleted);
        Assert.Equal(0, pass.Marked);
        Assert.True(pass.Refused >= 1, "the refusal is counted");
        Assert.True(File.Exists(Path.Combine(directory + "-moved", id + ".zip")), "the file behind the link is untouched");
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));
        Assert.Equal(0, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action like 'export.purge%'", new { id }));
    }

    [Fact]
    public async Task A_linked_exports_directory_is_refused_too()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        var exports = Path.Combine(root, "exports");
        Directory.Move(exports, exports + "-moved");
        Directory.CreateSymbolicLink(exports, exports + "-moved");

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(0, pass.Marked);
        Assert.True(pass.Refused >= 1);
        Assert.True(File.Exists(Path.Combine(exports + "-moved", fx.LakeForestId.ToString(), id + ".zip")), "the file behind the link is untouched");
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));
    }

    [Fact]
    public async Task A_complete_export_whose_file_was_already_gone_is_marked_with_one_purge_file_absent_audit_row()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        File.Delete(ZipPath(root, fx.LakeForestId, id));

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(new PurgePass(0, 0, 1, 0), pass);
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purge_file_absent' and actor_type = 'system'", new { id }));
        Assert.Equal(0, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged'", new { id }));
        var again = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);
        Assert.Equal(new PurgePass(0, 0, 0, 0), again);
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action like 'export.purge%'", new { id }));
    }

    [Fact]
    public async Task A_refused_candidate_does_not_starve_the_ones_after_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root, batchSize: 1);
        var a = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        var b = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(a, "2 hours"); await AgeAsync(b, "2 hours");
        var first = await ScalarAsync<Guid>("select id from export_job where id in (@a, @b) order by id limit 1", new { a, b });   // the page order is the database's id order
        var second = first == a ? b : a;
        var outside = Path.Combine(Path.GetTempPath(), "portico-w53-outside-" + Guid.NewGuid().ToString("N") + ".zip");
        await File.WriteAllTextAsync(outside, "outside");
        File.Delete(ZipPath(root, fx.LakeForestId, first));
        File.CreateSymbolicLink(ZipPath(root, fx.LakeForestId, first), outside);           // the FIRST candidate is stuck (a link)

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);   // a page of one

        Assert.Equal(1, pass.ZipsDeleted);
        Assert.Equal(1, pass.Refused);
        Assert.False(File.Exists(ZipPath(root, fx.LakeForestId, second)), "the candidate after the stuck one was still reached");
        Assert.True(File.Exists(outside));
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id = first }));
        Assert.NotNull(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id = second }));
    }

    [Fact]
    public async Task A_tenant_with_no_candidate_is_not_listed_and_its_stale_part_waits_for_its_jobs_turn()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);   // complete a minute ago: inside the download window, no candidate
        var part = PartPath(root, fx.LakeForestId, id, 1);
        await File.WriteAllTextAsync(part, "a stale attempt's file");

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(new PurgePass(0, 0, 0, 0), pass);
        Assert.True(File.Exists(part), "no directory is listed for a tenant with nothing to purge");

        await AgeAsync(id, "2 hours");                                                                   // its turn: the job is a candidate, the pass lists the directory, the part goes with the ZIP
        var later = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);
        Assert.Equal(1, later.ZipsDeleted);
        Assert.Equal(1, later.PartsDeleted);
        Assert.False(File.Exists(part));
    }

    [Fact]
    public async Task The_store_writes_a_private_marker_file_when_it_creates_exports()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        var marker = Path.Combine(root, "exports", RootMarker);

        Assert.True(File.Exists(marker), "exports/ was created by the store, so the marker is there");
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(marker));
    }

    [Fact]
    public async Task An_exports_directory_without_the_marker_is_refused_like_an_unmounted_volume()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        File.Delete(Path.Combine(root, "exports", RootMarker));                  // an empty volume mounted at exports/, or a restore that lost the marker

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(0, pass.Marked);
        Assert.Equal(0, pass.ZipsDeleted);
        Assert.True(pass.Refused >= 1);
        Assert.True(File.Exists(ZipPath(root, fx.LakeForestId, id)));
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));
        Assert.Equal(0, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action like 'export.purge%'", new { id }));
    }

    [Fact]
    public async Task A_missing_exports_directory_is_refused_not_absent_and_the_pass_recovers_when_it_is_back()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        var exports = Path.Combine(root, "exports");
        Directory.Move(exports, exports + "-away");                              // the volume is not mounted: the mount point has no exports/

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(0, pass.Marked);
        Assert.True(pass.Refused >= 1);
        Assert.Null(await ScalarAsync<DateTime?>("select purged_at from export_job where id = @id", new { id }));
        Assert.Equal(0, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action like 'export.purge%'", new { id }));

        Directory.Move(exports + "-away", exports);                              // mounted again
        var later = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(1, later.ZipsDeleted);
        Assert.False(File.Exists(ZipPath(root, fx.LakeForestId, id)));
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purged'", new { id }));
    }

    [Fact]
    public async Task A_tenant_directory_that_was_never_written_is_absent_so_the_job_is_marked_file_absent()
    {
        var root = NewRoot();
        await ResetAsync(fx.LakeForestId);
        using var web = Web(root); using var scanner = Scanner(root);
        var id = await MakeExportAsync(web, scanner, "lakeforest", fx.LakeAdmin, fx.LakeForestId);
        await AgeAsync(id, "2 hours");
        Directory.Delete(Path.Combine(root, "exports", fx.LakeForestId.ToString()), recursive: true);   // exports/ and its marker are there; this tenant's directory is not

        var pass = await scanner.Services.GetRequiredService<ExportPurger>().RunOnceAsync(default, fx.LakeForestId);

        Assert.Equal(new PurgePass(0, 0, 1, 0), pass);
        Assert.Equal(1, await ScalarAsync<long>("select count(*) from audit_event where entity_id = @id and action = 'export.purge_file_absent'", new { id }));
    }

    [Theory]
    [InlineData("../x.zip")]
    [InlineData("..")]
    [InlineData("x.zip")]
    [InlineData("00000000-0000-0000-0000-000000000000.zip.bak")]
    [InlineData("00000000-0000-0000-0000-000000000000.zip\n")]
    [InlineData("sub/00000000-0000-0000-0000-000000000000.zip")]
    [InlineData("00000000-0000-0000-0000-000000000000.a.zip.part")]
    public void The_store_deletes_only_a_name_that_is_exactly_a_job_zip_or_a_job_attempt_part(string name)
    {
        var root = NewRoot();
        var tenant = Guid.NewGuid();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:StoragePath"] = root }).Build();
        var store = new LocalExportStore(config, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Testing", ContentRootPath = root });
        var dir = Path.Combine(root, "exports", tenant.ToString());
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(root, "exports", RootMarker), "the store's marker: the names below are judged on their own");
        var victim = Path.Combine(root, "exports", "x.zip");
        File.WriteAllText(victim, "not yours");
        File.WriteAllText(Path.Combine(dir, "x.zip"), "also not a job file");

        Assert.False(store.Delete(tenant, name));

        Assert.True(File.Exists(victim));
        Assert.True(File.Exists(Path.Combine(dir, "x.zip")));
    }

    [Fact]
    public async Task The_web_process_holds_no_purger()
    {
        using var web = Web(NewRoot());
        using var _ = web.CreateClient();
        await Task.CompletedTask;
        Assert.Null(web.Services.GetService<ExportPurger>());
    }
}
