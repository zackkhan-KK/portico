// W2.2 round 4, security 7: the reconcile pass is capped (50 000 files a run), and a cap that always starts from the same place never reaches what lies past it.
// With the files the database KNOWS about at the front of the enumeration, every run examined those and none reached an orphan behind them. Each tenant now has a
// cursor: a run goes on from where the last one stopped, wraps at the end, and so every file is examined within a few runs however many files there are.
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round4ReconcileTests(PorticoFixture fx) : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "portico-r4-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }

    private static string KnownKey(int i) => $"0000000{i:x}-0000-4000-8000-000000000000/0000000{i:x}-0000-4000-8000-000000000001";
    private static string OrphanKey(int i) => $"f000000{i:x}-ffff-4fff-8fff-ffffffffffff/f000000{i:x}-ffff-4fff-8fff-fffffffffffe";

    [Fact]
    public async Task Orphans_behind_a_wall_of_known_files_are_reached_because_each_run_goes_on_from_where_the_last_stopped()
    {
        // Its own store (a temporary root) and its own tenant. 12 old files the database KNOWS (consumed intents) sort first; 3 old orphans sort last. The cap is 3
        // files a run, so a run that always began at the start would look at the same three known files for ever.
        var store = new LocalDiskAttachmentStore(Path.Combine(_tmp, "store"), Path.Combine(_tmp, "app"));
        var sweep = new UploadSweep(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), store, NullLogger<UploadSweep>.Instance) { ReconcileFileLimit = 3 };
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Cursor Town') returning id", new { slug = $"cur-{Guid.NewGuid():N}"[..14] });

        var known = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            var key = KnownKey(i);
            await WriteOldAsync(store, tenant, key);
            await using var db = await fx.OpenPrivilegedAsync();
            await db.ExecuteAsync(
                "insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at, created_at, consumed_at) values (@tenant, @key, 'application/pdf', 100, now() - interval '4 days', now() - interval '5 days', now() - interval '5 days')",
                new { tenant, key });
            known.Add(store.PathFor(tenant, key));
        }
        var orphans = new List<string>();
        for (var i = 0; i < 3; i++) { await WriteOldAsync(store, tenant, OrphanKey(i)); orphans.Add(store.PathFor(tenant, OrphanKey(i))); }

        // 15 files, 3 a run: five runs cover all of them once. Allow a margin of one for the wrap.
        for (var run = 0; run < 6; run++) await sweep.RunOnceAsync(default);

        Assert.Empty(orphans.Where(File.Exists));                         // every orphan was reached and removed
        Assert.All(known, k => Assert.True(File.Exists(k), "a file the database knows must never be removed"));
    }

    [Fact]
    public async Task A_run_that_reaches_the_end_of_a_tenants_files_wraps_to_the_start_so_new_orphans_are_found_too()
    {
        var store = new LocalDiskAttachmentStore(Path.Combine(_tmp, "store2"), Path.Combine(_tmp, "app2"));
        var sweep = new UploadSweep(fx.Scanner.Services.GetRequiredService<ScannerDbFactory>(), store, NullLogger<UploadSweep>.Instance) { ReconcileFileLimit = 2 };
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Wrap Town') returning id", new { slug = $"wrap-{Guid.NewGuid():N}"[..14] });
        await WriteOldAsync(store, tenant, OrphanKey(0));
        await WriteOldAsync(store, tenant, OrphanKey(1));
        await sweep.RunOnceAsync(default);                                // both gone: the cursor has run off the end
        Assert.Empty(store.EnumerateTenantFiles(tenant));

        await WriteOldAsync(store, tenant, KnownKeyLike(0));              // a NEW old orphan, sorting before where the cursor was
        await sweep.RunOnceAsync(default);

        Assert.Empty(store.EnumerateTenantFiles(tenant));
    }

    private static string KnownKeyLike(int i) => $"0000000{i:x}-1111-4111-8111-111111111111/0000000{i:x}-1111-4111-8111-111111111112";

    private static async Task WriteOldAsync(LocalDiskAttachmentStore store, Guid tenant, string key)
    {
        var path = store.PathFor(tenant, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, AttachmentUnitTests.PdfBytes());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TimeSpan.FromDays(5));
    }
}
