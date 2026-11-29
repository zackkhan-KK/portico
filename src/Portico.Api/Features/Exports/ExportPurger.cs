// The export RETENTION sweep (W5.3, PILOT-READINESS gap 26), in the scanner process beside the export worker. A finished export is the whole book of one tenant, downloadable for an hour
// and then useless: this deletes it, and the temp files a killed attempt left behind, on the DATABASE's say-so (db/migrations/013_export_worker.sql, section "RETENTION"):
//
//   * export_purge_tenants names the tenants that have a candidate: no other tenant's directory is listed;
//   * export_purge_candidates names the jobs whose ZIP may go (complete over an hour ago, or failed and an hour old; never a running job), a keyset page at a time;
//   * export_part_purgeable names the <job>.<attempt>.zip.part files that may go (never a running job's live attempt);
//   * export_purge_mark records purged_at and ONE audit row for a complete job (export.purged when a file was really deleted, export.purge_file_absent when none was; system actor,
//     never a key). It re-checks the rule, so a sweep that asks wrongly is refused by the database, not trusted.
// The process does only what the database named: it lists exports/<tenant>/ itself (after the candidates query, and only for a tenant that has one), deletes only names of exactly the two
// shapes, never leaves that directory and never follows a link (IExportStore). A LINK AT exports/ OR AT THE TENANT DIRECTORY IS REFUSED, NOT EMPTY: nothing is marked, the refusal is
// counted, and the next pass sees it again. A file that is itself a link is refused alone: that job is not marked, the cursor moves past it, and the jobs after it are still served.
//
// IDEMPOTENT AND RESUMABLE. purged_at makes a second pass find nothing; the mark is retried when the database was briefly unavailable, and a crash between a delete and its mark leaves
// the job a candidate: the next pass (finding no file) marks it with export.purge_file_absent, so the job still has exactly one audit row (of the other kind). Every pass is bounded
// (Exports:Retention:BatchSize jobs per page, 200 by default, at most 50 pages per tenant). A stale temp file is removed in the pass in which its tenant has a candidate: it is NOT swept on
// its own (listing the directory of every tenant that merely has a running job would widen a pass over a few tenants into a pass over all of them), so it waits for its tenant's next
// candidate, at most about an hour after that tenant's last job ended (docs/RUN-THE-BUILD.md, "How long a stale temp file can stay").
// A REFUSED volume is logged at WARNING (ExportRetentionWorker.LogPass): the only sign that it is not being purged. A volume that held exports before the store wrote its root marker
// is refused until bin/write-export-root-marker.sh is run once (docs/RUN-THE-BUILD.md, "Upgrading an existing export volume").
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;

namespace Portico.Api.Features.Exports;

/// <summary>What one retention pass did: ZIPs deleted, temp files deleted, jobs marked purged, files refused (a link, a file that would not delete).</summary>
public sealed record PurgePass(int ZipsDeleted, int PartsDeleted, int Marked, int Refused);

public sealed class ExportPurger(ScannerDbFactory db, IExportStore store, IConfiguration config, ILogger<ExportPurger> log)
{
    private const int MaxPagesPerTenant = 50;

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
        return [.. await tx.QueryAsync<Guid>("select tenant_id from export_purge_tenants()", null, ct)];   // only the tenants that have a candidate
    }

    private async Task<List<Guid>> CandidatesAsync(Guid tenant, Guid? after, CancellationToken ct)
    {
        await using var tx = await db.OpenForTenantAsync(tenant, ct);
        var page = (await tx.QueryAsync<Guid>("select job_id from export_purge_candidates(@tenant, @limit, @after)", new { tenant, limit = BatchSize, after }, ct)).ToList();
        await tx.CommitAsync(ct);
        return page;
    }

    /// <summary>The mark, retried when the database is briefly unavailable (a transient Npgsql error): the file may already be gone, and the audit row should say so.</summary>
    private async Task<string?> MarkAsync(Guid tenant, Guid job, bool deleted, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var tx = await db.OpenForTenantAsync(tenant, ct);
                var answer = await tx.ExecuteScalarAsync<string>("select export_purge_mark(@tenant, @job, @deleted)", new { tenant, job, deleted }, ct);
                await tx.CommitAsync(ct);
                return answer;
            }
            catch (Npgsql.NpgsqlException e) when (e.IsTransient && attempt < 3 && !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "Marking an export purged failed (attempt {Attempt}); trying again", attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            }
        }
    }

    private async Task<PurgePass> SweepTenantAsync(Guid tenant, CancellationToken ct)
    {
        int zips = 0, parts = 0, marked = 0, refused = 0;
        HashSet<string>? files = null;     // the directory is listed AFTER the first candidates page, and only if there is a candidate

        // 1. Expired ZIPs, a keyset page of candidates at a time. A job with no file (already gone, or a failed job that never wrote one) is marked with deleted = false.
        Guid? after = null;
        for (var page = 0; page < MaxPagesPerTenant; page++)
        {
            var candidates = await CandidatesAsync(tenant, after, ct);
            if (candidates.Count == 0) break;
            if (files is null)
            {
                var listing = store.ListFiles(tenant);
                if (listing.Refused) return new PurgePass(0, 0, 0, 1);   // a link at exports/ or at the tenant directory is REFUSED, not empty: nothing is deleted, marked or swept
                files = listing.Names.ToHashSet(StringComparer.Ordinal);
            }
            foreach (var job in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var name = job.ToString("D") + ".zip";
                var deleted = false;
                if (files.Contains(name))
                {
                    if (!store.Delete(tenant, name)) { refused++; continue; }   // a link, or a file that would not delete: not marked; the cursor moves past it
                    deleted = true; zips++;
                }
                if (await MarkAsync(tenant, job, deleted, ct) == "purged") marked++;
            }
            after = candidates[^1];
            if (candidates.Count < BatchSize) break;
        }
        if (files is null) return new PurgePass(0, 0, 0, 0);   // no candidate: no directory was listed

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

    /// <summary>
    /// What one pass says in the log: nothing when it did nothing, one Information line when it deleted or marked, and a WARNING when it refused anything. A refusal is the only
    /// sign that a volume is not being purged (exports/ missing, a link, or without the marker the store writes), and an Information line is not read by anyone: a volume that
    /// held exports before the marker existed would otherwise never be purged, with nothing to say so.
    /// </summary>
    internal static void LogPass(ILogger log, PurgePass pass)
    {
        if (pass.Refused > 0)
            log.LogWarning(
                "Export retention pass: {Refused} REFUSED (nothing was deleted or marked for them); {Zips} ZIPs and {Parts} temp files deleted, {Marked} jobs marked. A refusal means exports/ is missing, is a link, or has no {Marker} " +
                "(an unmounted or empty volume, or a volume that held exports before the store wrote that marker). On an upgrade, check that the volume is the right one and run bin/write-export-root-marker.sh <storage root> once " +
                "(docs/RUN-THE-BUILD.md, \"Upgrading an existing export volume\").",
                pass.Refused, pass.ZipsDeleted, pass.PartsDeleted, pass.Marked, ExportFiles.RootMarker);
        else if (pass.ZipsDeleted + pass.PartsDeleted > 0)
            log.LogInformation("Export retention pass: {Zips} ZIPs and {Parts} temp files deleted, {Marked} jobs marked", pass.ZipsDeleted, pass.PartsDeleted, pass.Marked);
    }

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
                LogPass(log, pass);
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
