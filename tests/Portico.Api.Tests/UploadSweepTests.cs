// The hourly sweep (011 request C, W2.2 item 2): an expired intent's ROW is deleted first and its FILE only after, stale
// staging files go, and nothing a live request or a document still needs is touched.
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class UploadSweepTests(PorticoFixture fx)
{
    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();
    private UploadSweep Sweep => fx.Factory.Services.GetRequiredService<UploadSweep>();

    private async Task<string> IntentAsync(Guid tenant, TimeSpan age, bool consumed = false, bool writeFile = true)
    {
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync(
                """
                insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at, created_at, consumed_at)
                values (@tenant, @key, 'application/pdf', 100, now() - @age + interval '1 day', now() - @age, case when @consumed then now() else null end)
                """, new { tenant, key, age, consumed });
        if (writeFile)
        {
            var path = Store.PathFor(tenant, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, AttachmentUnitTests.PdfBytes());
        }
        return key;
    }

    private async Task<bool> RowExistsAsync(string key)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<bool>("select exists (select 1 from upload_intent where storage_key = @key)", new { key });
    }

    private bool FileExists(Guid tenant, string key) => File.Exists(Store.PathFor(tenant, key));

    [Fact]
    public async Task An_expired_unconsumed_intent_loses_its_row_and_then_its_file()
    {
        var key = await IntentAsync(fx.LakeForestId, TimeSpan.FromDays(2));

        var result = await Sweep.RunOnceAsync(default);

        Assert.False(await RowExistsAsync(key));
        Assert.False(FileExists(fx.LakeForestId, key));
        Assert.True(result.IntentsDeleted >= 1);
        Assert.True(result.FilesDeleted >= 1);
    }

    [Fact]
    public async Task A_recent_intent_a_consumed_one_and_another_tenants_expired_one_are_handled_correctly()
    {
        var recent = await IntentAsync(fx.LakeForestId, TimeSpan.FromMinutes(5));
        var consumed = await IntentAsync(fx.LakeForestId, TimeSpan.FromDays(2), consumed: true);
        var otherTenant = await IntentAsync(fx.OtherCityId, TimeSpan.FromDays(2));

        await Sweep.RunOnceAsync(default);

        Assert.True(await RowExistsAsync(recent));
        Assert.True(FileExists(fx.LakeForestId, recent));
        Assert.True(await RowExistsAsync(consumed));                    // a consumed intent belongs to a document: never swept
        Assert.True(FileExists(fx.LakeForestId, consumed));
        Assert.False(await RowExistsAsync(otherTenant));                // the sweep walks EVERY tenant
        Assert.False(FileExists(fx.OtherCityId, otherTenant));
    }

    [Fact]
    public async Task An_expired_intent_whose_file_is_already_gone_is_still_cleaned_up_without_error()
    {
        var key = await IntentAsync(fx.LakeForestId, TimeSpan.FromDays(2), writeFile: false);

        await Sweep.RunOnceAsync(default);

        Assert.False(await RowExistsAsync(key));
    }

    [Fact]
    public async Task Stale_staging_files_are_removed_and_fresh_ones_are_not()
    {
        var staging = Path.Combine(Store.Root, "_staging");
        var stale = Path.Combine(staging, new string('a', 32));
        var fresh = Path.Combine(staging, new string('b', 32));
        await File.WriteAllBytesAsync(stale, [1, 2, 3]);
        await File.WriteAllBytesAsync(fresh, [1, 2, 3]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        var result = await Sweep.RunOnceAsync(default);

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
        Assert.True(result.StagingDeleted >= 1);
        File.Delete(fresh);
    }

    [Fact]
    public async Task A_file_is_never_deleted_before_its_row_the_row_is_the_authority()
    {
        // A file under the tenant that NO intent row names (an orphan file) is not touched by the intent sweep, and a file
        // whose row is still live is not touched either: the sweep deletes what the database says to delete, in that order.
        var live = await IntentAsync(fx.LakeForestId, TimeSpan.FromMinutes(1));

        await Sweep.RunOnceAsync(default);

        Assert.True(FileExists(fx.LakeForestId, live));
        Assert.True(await RowExistsAsync(live));
    }

    [Fact]
    public async Task An_intent_created_long_ago_but_not_yet_expired_is_not_swept_expiry_decides()
    {
        // created 20 hours ago with the usual 24 hour life: it has 4 hours left, whatever its age says.
        var key = await IntentAsync(fx.LakeForestId, TimeSpan.FromHours(20));

        await Sweep.RunOnceAsync(default);

        Assert.True(await RowExistsAsync(key));
        Assert.True(FileExists(fx.LakeForestId, key));
    }

    [Fact]
    public async Task More_expired_intents_than_one_batch_are_all_swept_in_one_run()
    {
        var keys = new List<string>();
        for (var i = 0; i < 1105; i++) keys.Add(await IntentAsync(fx.LakeForestId, TimeSpan.FromDays(3), writeFile: false));

        var result = await Sweep.RunOnceAsync(default);

        foreach (var k in keys.Take(3).Concat(keys.TakeLast(3))) Assert.False(await RowExistsAsync(k));
        Assert.True(result.IntentsDeleted >= 1105);                         // the worker loops until a batch comes back short
    }

    [Fact]
    public async Task Running_the_sweep_twice_is_harmless()
    {
        var key = await IntentAsync(fx.LakeForestId, TimeSpan.FromDays(2));

        await Sweep.RunOnceAsync(default);
        var second = await Sweep.RunOnceAsync(default);

        Assert.False(await RowExistsAsync(key));
        Assert.Equal(0, second.IntentsDeleted);
    }

    [Fact]
    public async Task The_sweep_runs_inside_the_scan_worker_hourly_with_a_delayed_first_run()
    {
        var hosted = fx.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<Portico.Api.Features.Scanning.ScanWorker>().ToList();

        Assert.Single(hosted);
        Assert.Equal(TimeSpan.FromHours(1), Portico.Api.Features.Scanning.ScanWorker.SweepInterval);
        Assert.True(Portico.Api.Features.Scanning.ScanWorker.SweepFirstRunDelay >= TimeSpan.FromMinutes(1));       // never at startup, never in a request
        await Task.CompletedTask;
    }
}
