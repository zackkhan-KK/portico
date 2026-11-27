// The hourly sweep for uploads nobody finished (011 request C; W2.2 review item 2).
//
// An upload_intent is issued, its file stored, and public_submit consumes it, all inside one request. One that is still
// unconsumed an hour later belongs to a request that died or was refused, so its row and its file are orphans.
//
// ORDER, which is the point: the ROW is deleted first (delete_unconsumed_upload_keys returns the keys it removed), and
// only for those keys the FILE is deleted after. The database therefore never names a file that is gone, and a crash
// between the two leaves an unreferenced file (harmless, and found next hour by _staging age or left for a later sweep),
// never a row pointing at nothing.
//
// It runs outside any request, so it does what the session-context middleware does by hand: no tenant in the session to
// list the tenants (list_tenant_ids), then a transaction per tenant with that tenant set and no actor. portico_app only.
using Microsoft.Extensions.Hosting;
using Npgsql;
using Dapper;

namespace Portico.Api.Features.Public.Attachments;

public sealed record SweepResult(int IntentsDeleted, int FilesDeleted, int StagingDeleted, int OrphanFilesDeleted = 0);

public sealed class UploadSweep(NpgsqlDataSource dataSource, IAttachmentStore store, ILogger<UploadSweep> log)
{
    /// <summary>0: an intent is swept once its expires_at has passed (its 24 hour life), never merely because it is old.</summary>
    public static readonly TimeSpan IntentAge = TimeSpan.Zero;
    public const int BatchSize = 1000;
    public static readonly TimeSpan StagingAge = TimeSpan.FromHours(1);

    /// <summary>A file this old that no intent and no document names is an orphan (an intent lives 24 hours; this is twice that).</summary>
    public static readonly TimeSpan OrphanAge = TimeSpan.FromHours(48);

    /// <summary>The most files one run of the reconcile pass examines, over all tenants (the next run goes on from where files remain).</summary>
    public int ReconcileFileLimit { get; set; } = 50_000;

    public async Task<SweepResult> RunOnceAsync(CancellationToken ct)
    {
        int intents = 0, files = 0;
        foreach (var tenant in await ListTenantsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // One batch at a time, until a batch comes back short: a tenant with more orphans than a batch is still emptied.
                while (true)
                {
                    var (listed, keys) = await DeleteRowsAsync(tenant, ct);
                    intents += keys.Count;
                    // Only now that the rows are committed gone.
                    foreach (var key in keys)
                    {
                        try { if (File.Exists(store.PathFor(tenant, key))) { await store.DeleteAsync(tenant, key); files++; } }
                        catch (Exception e) { log.LogWarning(e, "Sweep could not delete the file for an intent it deleted: {Key}", key); }
                    }
                    if (listed < BatchSize || keys.Count == 0) break;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Upload sweep failed for tenant {Tenant}; the next run retries", tenant);
            }
        }

        // Reconcile: files that outlived every row that named them (a crash between the row and the file, a rollback that was never seen).
        var orphans = 0;
        var budget = ReconcileFileLimit;
        foreach (var tenant in await ListTenantsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (budget <= 0) break;
            try { orphans += await ReconcileAsync(tenant, ct, () => budget, used => budget -= used); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Upload reconcile failed for tenant {Tenant}; the next run retries", tenant);
            }
        }

        var staging = await store.SweepStagingAsync(StagingAge);
        if (intents + files + staging + orphans > 0)
            log.LogInformation("Upload sweep: {Intents} intents, {Files} files, {Staging} staging files, {Orphans} orphan files removed", intents, files, staging, orphans);
        return new SweepResult(intents, files, staging, orphans);
    }

    /// <summary>
    /// Removes this tenant's files older than OrphanAge that the database knows nothing about. The file's age is read BEFORE the question is
    /// asked and checked again before the delete, so a file stored a moment ago is never judged by an old answer.
    /// </summary>
    private async Task<int> ReconcileAsync(Guid tenant, CancellationToken ct, Func<int> budget, Action<int> spend)
    {
        var cutoff = DateTime.UtcNow - OrphanAge;
        var old = store.EnumerateTenantFiles(tenant).Where(f => f.LastWriteUtc < cutoff).Take(budget()).ToList();
        spend(old.Count);
        var removed = 0;
        foreach (var batch in old.Chunk(500))
        {
            var known = await KnownKeysAsync(tenant, [.. batch.Select(f => f.Key)], ct);
            foreach (var file in batch.Where(f => !known.Contains(f.Key)))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(store.PathFor(tenant, file.Key)) >= cutoff) continue;
                    await store.DeleteAsync(tenant, file.Key);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.LogWarning(e, "Reconcile could not delete {Key}; the next run retries", file.Key);
                }
            }
        }
        return removed;
    }

    private async Task<HashSet<string>> KnownKeysAsync(Guid tenant, string[] keys, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(
            "select set_config('app.tenant_id', @tenant, true), set_config('app.actor_type', '', true), set_config('app.account_id', '', true)",
            new { tenant = tenant.ToString() }, tx);
        var known = (await conn.QueryAsync<string>("select storage_key from known_storage_keys(@tenant, @keys::text[])", new { tenant, keys }, tx)).ToHashSet(StringComparer.Ordinal);
        await tx.CommitAsync(ct);
        return known;
    }

    private async Task<List<Guid>> ListTenantsAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // With NO tenant in the session the definer's tenant policy admits every row: this is the one place that is needed.
        var ids = (await conn.QueryAsync<Guid>("select tenant_id from list_tenant_ids()", transaction: tx)).ToList();
        await tx.CommitAsync(ct);
        return ids;
    }

    private async Task<(int Listed, List<string> Deleted)> DeleteRowsAsync(Guid tenant, CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await conn.ExecuteAsync(
            "select set_config('app.tenant_id', @tenant, true), set_config('app.actor_type', '', true), set_config('app.account_id', '', true)",
            new { tenant = tenant.ToString() }, tx);

        var age = IntentAge;
        var listed = (await conn.QueryAsync<string>(
            "select storage_key from list_unconsumed_upload_keys(@tenant, @age)", new { tenant, age }, tx)).ToList();
        if (listed.Count == 0) { await tx.CommitAsync(ct); return (0, []); }

        var deleted = (await conn.QueryAsync<string>(
            "select storage_key from delete_unconsumed_upload_keys(@tenant, @keys::text[], @age)", new { tenant, keys = listed.ToArray(), age }, tx)).ToList();
        await tx.CommitAsync(ct);                // the rows are gone for good before any file is touched
        return (listed.Count, deleted);
    }
}

/// <summary>Runs the sweep every hour. The first run is delayed so it never competes with start-up or a test.</summary>
public sealed class UploadSweepService(UploadSweep sweep, ILogger<UploadSweepService> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    public static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRunDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try { await sweep.RunOnceAsync(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "Upload sweep run failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
