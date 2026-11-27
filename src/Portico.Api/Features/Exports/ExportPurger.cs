// The export RETENTION sweep (W5.3, PILOT-READINESS gap 26), in the scanner process beside the export worker. A finished export is the whole book of one tenant, downloadable for an hour
// and then useless: this deletes it, and the temp files a killed attempt left behind, on the DATABASE's say-so (db/migrations/013_export_worker.sql, section "RETENTION"):
//
//   * export_purge_candidates names the jobs whose ZIP may go (complete over an hour ago, failed and an hour old, or running with its attempts used up and a lease long gone);
//   * export_part_purgeable names the <job>.<attempt>.zip.part files that may go (never a running job's live attempt);
//   * export_purge_mark records purged_at and, when a file was really deleted, ONE export.purged audit row (system actor, never a key). It re-checks the rule, so a sweep that
//     asks wrongly is refused by the database, not trusted.
// The process does only what the database named: it lists exports/<tenant>/ itself, deletes only names of exactly the two shapes, never leaves that directory and never follows a link
// (IExportStore.Delete). A link is REFUSED and counted, the job is not marked, and the next pass sees it again.
//
// IDEMPOTENT AND RESUMABLE. purged_at makes a second pass find nothing; a crash between a delete and its mark leaves the job a candidate, and the next pass (finding no file) marks it
// without an audit row (known limit: that one export.purged row is then never written). Every pass is bounded (Exports:Retention:BatchSize jobs per tenant, 200 by default).
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;

namespace Portico.Api.Features.Exports;

/// <summary>What one retention pass did: ZIPs deleted, temp files deleted, jobs marked purged, files refused (a link, a file that would not delete).</summary>
public sealed record PurgePass(int ZipsDeleted, int PartsDeleted, int Marked, int Refused);

public sealed class ExportPurger(ScannerDbFactory db, IExportStore store, IConfiguration config, ILogger<ExportPurger> log)
{
    private int BatchSize => Math.Clamp(config.GetValue("Exports:Retention:BatchSize", 200), 1, 1000);

    /// <summary>False when ConnectionStrings:Scanner is not configured (allowed in Development and Testing only).</summary>
    public bool CanRun => db.IsConfigured;

    /// <param name="onlyTenant">Narrows a pass to one tenant (a test, an operator's one-off); null sweeps every tenant.</param>
    public async Task<PurgePass> RunOnceAsync(CancellationToken ct, Guid? onlyTenant = null)
    {
        int zips = 0, parts = 0, marked = 0, refused = 0;
        foreach (var tenant in onlyTenant is { } one ? [one] : await TenantsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var p = await SweepTenantAsync(tenant, ct);
                zips += p.ZipsDeleted; parts += p.PartsDeleted; marked += p.Marked; refused += p.Refused;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                log.LogError(e, "The export retention pass failed for tenant {Tenant}; the other tenants go on", tenant);   // never a file name or a key in the log
            }
        }
        return new PurgePass(zips, parts, marked, refused);
    }

    private async Task<List<Guid>> TenantsAsync(CancellationToken ct)
    {
        await using var tx = await db.OpenAsync(ct);
        return [.. await tx.QueryAsync<Guid>("select tenant_id from list_tenant_ids()", null, ct)];
    }

    private async Task<PurgePass> SweepTenantAsync(Guid tenant, CancellationToken ct)
    {
        int zips = 0, parts = 0, marked = 0, refused = 0;
        var files = store.ListFiles(tenant).ToHashSet(StringComparer.Ordinal);

        // 1. Expired ZIPs. The job may have no file (a failed job that never wrote one): then it is marked without an audit row.
        List<Guid> candidates;
        await using (var tx = await db.OpenForTenantAsync(tenant, ct))
        {
            candidates = [.. await tx.QueryAsync<Guid>("select job_id from export_purge_candidates(@tenant, @limit)", new { tenant, limit = BatchSize }, ct)];
            await tx.CommitAsync(ct);
        }
        foreach (var job in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var name = job.ToString("D") + ".zip";
            var deleted = false;
            if (files.Contains(name))
            {
                if (!store.Delete(tenant, name)) { refused++; continue; }   // a link, or a file that would not delete: not marked, seen again next pass
                deleted = true; zips++;
            }
            await using var tx = await db.OpenForTenantAsync(tenant, ct);
            var answer = await tx.ExecuteScalarAsync<string>("select export_purge_mark(@tenant, @job, @deleted)", new { tenant, job, deleted }, ct);
            await tx.CommitAsync(ct);
            if (answer == "purged") marked++;
        }

        // 2. Stale temp files: the database names which of the names it was shown may go.
        var partNames = files.Where(n => n.EndsWith(".zip.part", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        foreach (var batch in partNames.Chunk(1000))
        {
            ct.ThrowIfCancellationRequested();
            List<string> purgeable;
            await using (var tx = await db.OpenForTenantAsync(tenant, ct))
            {
                purgeable = [.. await tx.QueryAsync<string>("select n from export_part_purgeable(@tenant, @names) n", new { tenant, names = batch }, ct)];
                await tx.CommitAsync(ct);
            }
            foreach (var name in purgeable)
            {
                if (store.Delete(tenant, name)) parts++; else refused++;
            }
        }
        return new PurgePass(zips, parts, marked, refused);
    }
}

/// <summary>
/// The hosted loop around <see cref="ExportPurger"/>, in the scanner process: one pass every Exports:Retention:IntervalSeconds (300 by default; the window it enforces is an hour), the
/// scan worker's exponential backoff when a pass throws. Exports:Retention:Enabled switches it off; the default is on everywhere except the Testing environment, whose tests drive the purger directly.
/// </summary>
public sealed class ExportRetentionWorker(ExportPurger purger, IConfiguration config, IHostEnvironment env, ILogger<ExportRetentionWorker> log) : BackgroundService
{
    public bool Enabled => IsEnabled(config, env);

    public static bool IsEnabled(IConfiguration config, IHostEnvironment env) => config.GetValue("Exports:Retention:Enabled", !env.IsEnvironment("Testing"));

    private TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(5, config.GetValue("Exports:Retention:IntervalSeconds", 300)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) { log.LogInformation("The export retention sweep is switched off (Exports:Retention:Enabled): finished exports stay on disk."); return; }
        if (!purger.CanRun) { log.LogWarning("ConnectionStrings:Scanner is not configured (allowed in {Environment} only): no export is purged.", env.EnvironmentName); return; }
        TimeSpan? backoff = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var pass = await purger.RunOnceAsync(stoppingToken);
                backoff = null;
                wait = Interval;
                if (pass.ZipsDeleted + pass.PartsDeleted + pass.Refused > 0)
                    log.LogInformation("Export retention pass: {Zips} ZIPs and {Parts} temp files deleted, {Marked} jobs marked, {Refused} refused", pass.ZipsDeleted, pass.PartsDeleted, pass.Marked, pass.Refused);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                backoff = ScanWorker.NextBackoff(backoff);
                wait = backoff.Value;
                log.LogError(e, "The export retention pass failed; trying again in {Seconds} s", (int)wait.TotalSeconds);
            }
            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
