// One pass of the export worker: every tenant with a queued (or crashed) export job gets its job claimed, its ZIP written and the job completed, all as the
// portico_scanner login through the seven functions of migration 013 (db/migrations/013_export_worker.sql explains each rule; this file is how the application plays its part).
//
//   * CLAIM. export_claim (FOR UPDATE SKIP LOCKED) hands out a job once, with a lease and an attempt number. The attempt number is the FENCING TOKEN every later call presents.
//   * WRITE. One ZIP, businesses.csv then submissions.csv then manifest.csv, each UTF-8 with a BOM, streamed page by page (keyset pages: at most Exports:Worker:PageSize rows in
//     memory, 500 by default) into the store's temp file. THE LEASE IS RENEWED BEFORE EVERY PAGE (and a page read needs a live lease in the database), so a stalled worker is cut
//     off by the database, not by its own good manners; a worker that finds its job claimed by another stops at once, deletes its temp file and records nothing (LeaseLost).
//   * PUBLISH. The lease is checked once more, the temp file is flushed and renamed over the final name (atomic), and only then is export_complete called with the derived key and the
//     row count. A crash before the rename leaves a temp file the next claim overwrites; a crash between the rename and the completion leaves a complete file the next claim
//     rewrites in place: a job NEVER produces two completed files, and a completion repeated is 'already_complete'.
//   * FAIL. Anything else records export_fail with the code the database allows a worker (FailureCode): storage_error (the store: IOException, UnauthorizedAccessException,
//     InvalidDataException), source_error (the database: NpgsqlException and PostgresException) and internal (anything else). attempts_exhausted and abandoned are the database's own.
//     Cancellation (shutdown) records nothing: the lease runs out and the job is claimed again.
//   * IDEMPOTENT AND RACE-SAFE. Two workers (a second instance, a rolling deploy, a test) may reach the same job: the database gives it to one.
//
// ExportWorker is the loop around this; tests drive RunOnceAsync directly (the Testing environment switches the loop off), with Hook to stop the process at a named stage.
using System.IO.Compression;
using System.Text;
using Npgsql;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;

namespace Portico.Api.Features.Exports;

/// <summary>Where a test may stop the runner ("the process dies here"): the hook throws <see cref="ExportCrash"/> and nothing is recorded.</summary>
public enum ExportStage { Claimed, PageWritten, BeforeRename, AfterRename }

/// <summary>Thrown by a test hook to simulate the process dying: the runner does not catch it, so no failure is recorded and the lease is left to expire.</summary>
public sealed class ExportCrash(string where) : Exception($"simulated crash at {where}");

public sealed record ExportPass(int Claimed, int Completed, int Failed, int LeaseLost, bool MoreWaiting);

public sealed class ExportRunner(ScannerDbFactory db, IExportStore store, IConfiguration config, ILogger<ExportRunner> log)
{
    public const int DefaultPageSize = 500;
    public const int MaxJobsPerPass = 20;

    private int PageSize => Math.Clamp(config.GetValue("Exports:Worker:PageSize", DefaultPageSize), 1, 1000);
    private int LeaseSeconds => Math.Clamp(config.GetValue("Exports:Worker:LeaseSeconds", 120), 10, 900);

    /// <summary>False when ConnectionStrings:Scanner is not configured (allowed in Development and Testing only): then there is no worker.</summary>
    public bool CanRun => db.IsConfigured;

    /// <summary>Test hook: called at each stage with the number of the page just written (0 when none). Production leaves it null.</summary>
    public Func<ExportStage, int, Task>? Hook { get; set; }

    private enum Outcome { Completed, Failed, LeaseLost }

    private sealed record Claim(Guid JobId, int Attempt);

    private sealed class LeaseLost : Exception;

    /// <summary>The failure_code the database allows a worker to write for this exception.</summary>
    public static string FailureCode(Exception e) => e switch
    {
        NpgsqlException => "source_error",    // includes PostgresException
        IOException or UnauthorizedAccessException or InvalidDataException => "storage_error",
        _ => "internal",
    };

    /// <param name="onlyTenant">Narrows a pass to one tenant (a test, an operator's one-off); null takes whatever has work.</param>
    public async Task<ExportPass> RunOnceAsync(CancellationToken ct, Guid? onlyTenant = null)
    {
        int claimed = 0, completed = 0, failed = 0, lost = 0;
        var more = false;
        foreach (var tenant in (await TenantsWithWorkAsync(ct)).Where(t => onlyTenant is null || t == onlyTenant))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (claimed >= MaxJobsPerPass) { more = true; break; }
                var claim = await ClaimAsync(tenant, ct);
                if (claim is null) break;
                claimed++;
                switch (await RunJobAsync(tenant, claim, ct))
                {
                    case Outcome.Completed: completed++; break;
                    case Outcome.Failed: failed++; break;
                    case Outcome.LeaseLost: lost++; break;
                }
            }
            if (more) break;
        }
        return new ExportPass(claimed, completed, failed, lost, more);
    }

    private async Task<List<Guid>> TenantsWithWorkAsync(CancellationToken ct)
    {
        await using var tx = await db.OpenAsync(ct);
        return [.. await tx.QueryAsync<Guid>("select tenant_id as \"TenantId\" from export_tenants_with_work()", null, ct)];
    }

    private async Task<Claim?> ClaimAsync(Guid tenant, CancellationToken ct)
    {
        await using var tx = await db.OpenForTenantAsync(tenant, ct);
        var claim = await tx.QuerySingleOrDefaultAsync<Claim>(
            "select job_id as JobId, attempt as Attempt from export_claim(@tenant, @lease)", new { tenant, lease = LeaseSeconds }, ct);
        await tx.CommitAsync(ct);
        return claim;
    }

    private async Task<Outcome> RunJobAsync(Guid tenant, Claim claim, CancellationToken ct)
    {
        try
        {
            await StageAsync(ExportStage.Claimed, 0);
            long businesses, submissions;
            await using (var writer = store.BeginWrite(tenant, claim.JobId, claim.Attempt))
            {
                var page = 0;
                using (var zip = new ZipArchive(writer.Stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    businesses = await WriteEntryAsync(zip, ExportFiles.Businesses, ExportCsv.BusinessColumns, "export_businesses_page", tenant, claim, () => ++page, ct);
                    submissions = await WriteEntryAsync(zip, ExportFiles.Submissions, ExportCsv.SubmissionColumns, "export_submissions_page", tenant, claim, () => ++page, ct);
                    WriteManifest(zip, businesses, submissions);
                }
                if (!await RenewAsync(tenant, claim, ct)) throw new LeaseLost();   // the last look before the file appears under its final name
                await StageAsync(ExportStage.BeforeRename, page);
                await writer.CommitAsync(ct);
            }
            await StageAsync(ExportStage.AfterRename, 0);
            await CompleteAsync(tenant, claim, businesses + submissions, ct);
            return Outcome.Completed;
        }
        catch (LeaseLost) { log.LogWarning("Export job {Job} (attempt {Attempt}) is no longer this worker's; it stopped and recorded nothing", claim.JobId, claim.Attempt); return Outcome.LeaseLost; }
        catch (PostgresException e) when (e.MessageText == "export_lease_lost") { log.LogWarning("Export job {Job} (attempt {Attempt}) was claimed by another worker; stopped", claim.JobId, claim.Attempt); return Outcome.LeaseLost; }
        catch (Exception e) when (e is OperationCanceledException or ExportCrash) { throw; }   // shutdown, or a simulated death: record nothing, the lease runs out
        catch (Exception e)
        {
            var code = FailureCode(e);
            log.LogError(e, "Export job {Job} (attempt {Attempt}) failed with {Code}", claim.JobId, claim.Attempt, code);
            try { await FailAsync(tenant, claim, code, ct); }
            catch (Exception f) when (f is not OperationCanceledException) { log.LogError(f, "Could not record the failure of export job {Job}; its lease will run out and it will be claimed again", claim.JobId); }
            return Outcome.Failed;
        }
    }

    private Task StageAsync(ExportStage stage, int page) => Hook is { } hook ? hook(stage, page) : Task.CompletedTask;

    /// <summary>Writes one CSV entry of the ZIP, a page at a time. Returns its data-row count.</summary>
    private async Task<long> WriteEntryAsync(ZipArchive zip, string name, string[] columns, string function, Guid tenant, Claim claim, Func<int> nextPage, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var text = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true);   // the BOM: Excel renders accents
        await text.WriteAsync(ExportCsv.Row(columns) + ExportCsv.LineEnd);
        var dbNames = columns.Select(c => c.EndsWith("_utc", StringComparison.Ordinal) ? c[..^4] : c).ToArray();   // the page functions return created_at where the file says created_at_utc
        long rows = 0;
        Guid? after = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await ReadPageAsync(function, tenant, claim, after, ct);
            if (page.Count == 0) break;
            foreach (var row in page)
            {
                await text.WriteAsync(ExportCsv.Row(dbNames.Select(n => ExportCsv.Value(row[n]))) + ExportCsv.LineEnd);
                rows++;
            }
            after = (Guid)page[^1]["id"]!;
            await text.FlushAsync(ct);
            await StageAsync(ExportStage.PageWritten, nextPage());
            if (page.Count < PageSize) break;
        }
        return rows;
    }

    private void WriteManifest(ZipArchive zip, long businesses, long submissions)
    {
        var made = ExportCsv.Timestamp(DateTime.UtcNow);
        var entry = zip.CreateEntry(ExportFiles.Manifest, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var text = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        text.Write(ExportCsv.Row(ExportCsv.ManifestColumns) + ExportCsv.LineEnd);
        text.Write(ExportCsv.Row([ExportFiles.Businesses, businesses.ToString(), made, ExportCsv.ManifestNote]) + ExportCsv.LineEnd);
        text.Write(ExportCsv.Row([ExportFiles.Submissions, submissions.ToString(), made, ExportCsv.ManifestNote]) + ExportCsv.LineEnd);
    }

    /// <summary>Renews the lease and reads one page in ONE transaction: a worker that is not the holder any more gets false/an error here, before it reads another row.</summary>
    private async Task<List<IDictionary<string, object?>>> ReadPageAsync(string function, Guid tenant, Claim claim, Guid? after, CancellationToken ct)
    {
        await using var tx = await db.OpenForTenantAsync(tenant, ct);
        if (!await tx.ExecuteScalarAsync<bool>("select export_renew_lease(@tenant, @job, @attempt, @lease)", new { tenant, job = claim.JobId, attempt = claim.Attempt, lease = LeaseSeconds }, ct))
            throw new LeaseLost();
        var rows = await tx.QueryAsync<dynamic>($"select * from {function}(@tenant, @job, @attempt, @after, @limit)",
            new { tenant, job = claim.JobId, attempt = claim.Attempt, after, limit = PageSize }, ct);
        var page = rows.Select(r => (IDictionary<string, object?>)r).ToList();
        await tx.CommitAsync(ct);
        return page;
    }

    private async Task<bool> RenewAsync(Guid tenant, Claim claim, CancellationToken ct)
    {
        await using var tx = await db.OpenForTenantAsync(tenant, ct);
        var held = await tx.ExecuteScalarAsync<bool>("select export_renew_lease(@tenant, @job, @attempt, @lease)", new { tenant, job = claim.JobId, attempt = claim.Attempt, lease = LeaseSeconds }, ct);
        await tx.CommitAsync(ct);
        return held;
    }

    private async Task CompleteAsync(Guid tenant, Claim claim, long rows, CancellationToken ct)
    {
        await using var tx = await db.OpenForTenantAsync(tenant, ct);
        await tx.ExecuteScalarAsync<string>("select export_complete(@tenant, @job, @attempt, @key, @rows)",
            new { tenant, job = claim.JobId, attempt = claim.Attempt, key = ExportFiles.KeyFor(tenant, claim.JobId), rows }, ct);
        await tx.CommitAsync(ct);
    }

    private async Task FailAsync(Guid tenant, Claim claim, string code, CancellationToken ct)
    {
        await using var tx = await db.OpenForTenantAsync(tenant, ct);
        try { await tx.ExecuteScalarAsync<string>("select export_fail(@tenant, @job, @attempt, @code)", new { tenant, job = claim.JobId, attempt = claim.Attempt, code }, ct); }
        catch (PostgresException e) when (e.MessageText == "export_lease_lost") { return; }   // the job is another worker's now: nothing to record
        await tx.CommitAsync(ct);
    }
}
