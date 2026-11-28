// One pass of the scan worker: every tenant's pending documents get a verdict, recorded by set_document_scan_status on the
// portico_scanner connection. Nothing on a request ever scans (the request path cannot record a verdict: 990 pins the function to
// portico_scanner, and the function checks session_user itself).
//
// The rules, in the order they bite:
//   * FAIL CLOSED. Only "clamd said OK AND the SHA-256 of the bytes it was sent equals the checksum stored at upload" is clean. A clamd that
//     is down, slow, cut off or confused, a file that is missing, and a file that is not the file that was uploaded are all NO verdict:
//     the document stays pending (audited as scan_failed, with the reason) and is never released.
//   * A clean answer is only as good as the daemon that gave it (W2.9.1). The canaries passed at the start of the pass, but the daemon that answers the batch may be another one
//     (behind a load balancer, during a rolling restart). So a tenant's batch of CLEAN answers is HELD, not recorded, until the canaries pass again AFTER the batch; if they do
//     not, none of the batch is clean: its documents stay pending (scan_failed, scan_paused, spending nothing of the document's patience) and scanning is paused. An INFECTED
//     answer is recorded at once: a refusal is safe from any daemon. Behind a load balancer the endpoint must still be a single clamd instance (docs/RUN-THE-BUILD.md).
//   * Bounded. At most BatchPerTenant documents per tenant and MaxPerPass in all, per pass; a pass that left work behind says so
//     (MoreWaiting) and the worker comes straight back for it. Tenants take TURNS (each pass starts one tenant later), so the first never uses up every pass, and each
//     document has a time budget of its own (Scanner:Worker:DocumentSeconds, 60 s) on top of clamd's.
//   * Patient. A failed document is not tried again for ScanFailureLedger.Pause (so one outage is one audit row a minute, not one per
//     pass) and is given up on as 'skipped' (not checked, still never released) after ScanFailureLedger.GiveUpAfter failures.
//   * Idempotent and race-safe. Two workers (a second instance, a rolling deploy) may reach the same document: the database decides
//     once (row lock, pending -> terminal only), and the loser's 'rejected_terminal' is the normal sign that someone else got there first.
//   * Cancellation-safe. Cancelling mid-stream records nothing and leaves the document pending; a verdict is one short transaction
//     that either commits whole or not at all.
using Dapper;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Features.Scanning;

public sealed record PendingDocument(Guid Id, string StorageKey, long ByteSize, string Checksum, DateTime UploadedAt);

/// <summary>Narrows a pass to one tenant and/or one document (an operator's one-off, and the tests); nothing narrows the hosted worker's.</summary>
public sealed record ScanScope(Guid? Tenant = null, Guid? Document = null, IReadOnlyList<Guid>? Tenants = null);

/// <summary>What one pass did. MoreWaiting means a bound was reached with documents still pending.</summary>
public sealed record ScanPass(int Examined, int Clean, int Infected, int Failed, int Skipped, int LostRace, bool MoreWaiting);

public sealed class ScanRunner(ScannerDbFactory db, IAttachmentStore store, ClamdClient clamd, ScanFailureLedger ledger, IConfiguration config, ILogger<ScanRunner> log, ScanCanaryGate? gate = null)
{
    private readonly ScanCanaryGate? _gate = gate;
    public const int DefaultBatchPerTenant = 20;
    public const int DefaultMaxPerPass = 100;

    private int _turn;
    private int DocumentSeconds => Math.Max(1, config.GetValue("Scanner:Worker:DocumentSeconds", 60));
    private int BatchPerTenant => Math.Max(1, config.GetValue("Scanner:Worker:BatchPerTenant", DefaultBatchPerTenant));
    private int MaxPerPass => Math.Max(1, config.GetValue("Scanner:Worker:MaxPerPass", DefaultMaxPerPass));

    /// <param name="scope">Scan only this tenant and/or document (the same code path, for a test or an operator's one-off); null scans whatever is pending.</param>
    public async Task<ScanPass> RunOnceAsync(CancellationToken ct, ScanScope? scope = null)
    {
        int examined = 0, clean = 0, infected = 0, failed = 0, skipped = 0, lost = 0;
        var more = false;

        var tenants = (await ListTenantsAsync(ct)).Where(t => (scope?.Tenant is null || t == scope.Tenant) && (scope?.Tenants is null || scope.Tenants.Contains(t))).ToList();
        if (tenants.Count > 1) { var start = (int)((uint)Interlocked.Increment(ref _turn) % (uint)tenants.Count); tenants = [.. tenants.Skip(start), .. tenants.Take(start)]; }
        var timedOut = new List<(PendingDocument Doc, Guid Tenant, FailureCounts Counts, string Detail)>();
        // The canaries are asked again at the start of every pass that has something pending (ScanCanaryGate), BEFORE the documents are listed: when clamd has just passed them again after a
        // pause, the documents held back only by the outage are lifted from their pause now, so this very pass looks at them.
        if (tenants.Count > 0 && _gate is not null)
        {
            var passing = await _gate.AllowsScanningAsync(atPassStart: true, ct);
            if (passing && _gate.ConsumeRecovered()) ledger.ClearInfrastructurePauses();
        }
        foreach (var tenant in tenants)
        {
            ct.ThrowIfCancellationRequested();
            if (examined >= MaxPerPass) { more = true; break; }

            var take = Math.Min(BatchPerTenant, MaxPerPass - examined);
            List<PendingDocument> eligible;
            try { eligible = await ListEligibleAsync(tenant, scope, take + 1, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Could not list the pending documents of tenant {Tenant}; the next pass retries", tenant);
                continue;
            }
            if (eligible.Count > take) more = true;
            var held = _gate is { Enabled: true } ? new List<(PendingDocument Doc, string Detail)>() : null;      // no gate, no canary: a clean answer is recorded as it always was
            foreach (var doc in eligible.Take(take))
            {
                ct.ThrowIfCancellationRequested();
                examined++;
                try
                {
                    // May this document be sent to clamd at all? Not while clamd fails the canaries: it would answer OK to a file it cannot read (ScanCanaryGate).
                    var allowed = _gate is null || await _gate.AllowsScanningAsync(atPassStart: false, ct);       // asked again here only if a clamd failure came since, or the answer is old
                    switch (await ScanOneAsync(tenant, doc, timedOut, allowed, held, ct))
                    {
                        case Outcome.Held: break;                                  // counted when the canary after the batch lets it through
                        case Outcome.Clean: clean++; break;
                        case Outcome.Infected: infected++; break;
                        case Outcome.Failed: failed++; break;
                        case Outcome.Skipped: skipped++; break;
                        case Outcome.LostRace: lost++; break;
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The verdict could not be recorded (the database was unreachable, say): the document stays pending, and the pass goes on. It still waits its
                    // turn before the next attempt, so a document that throws cannot take the head of the queue on every pass.
                    failed++;
                    ledger.RecordFailure(doc.Id, deterministic: false);            // the verdict could not be recorded (the database): infrastructure, it spends nothing
                    log.LogError(e, "Could not scan or record the verdict for document {Document}; it stays pending", doc.Id);
                }
            }
            if (held is { Count: > 0 })
            {
                var released = await ReleaseHeldAsync(tenant, held, ct);
                clean += released.Clean; failed += released.Failed; lost += released.Lost;
            }
        }

        // A document that has now timed out three passes running, while OTHER files in the pass were scanned fine, is the document's problem and not the daemon's.
        // Only THEN is a timeout the document's: until other files in the pass were scanned fine a timeout is the daemon's (it spent nothing when it happened, W2.9), and now it is counted.
        if (clean + infected > 0)
            foreach (var (doc, tenantOf, _, detail) in timedOut)
                try
                {
                    var counts = ledger.Record(doc.Id, FailureKind.Timeout);
                    if (counts.Timeouts < ScanFailureLedger.TimeoutsBeforeSkip) continue;
                    var outcome = await SetAsync(tenantOf, doc.Id, "skipped", $"scan_unavailable: timed out {counts.Timeouts} times in a row while other files were scanned; last: {detail}", ct);
                    ledger.Forget(doc.Id);
                    if (outcome == "applied") { skipped++; failed--; }
                }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "Could not mark document {Document} skipped", doc.Id); }
        return new ScanPass(examined, clean, infected, failed, skipped, lost, more);
    }

    /// <summary>A failure that trying again cannot change: the file is not the one that was stored, or it is a size clamd refuses. An outage, a timeout and a missing file are not.</summary>
    public static bool IsDeterministic(string detail) =>
        detail.StartsWith("checksum_mismatch", StringComparison.Ordinal) || detail.StartsWith("size_exceeded", StringComparison.Ordinal)
        || detail.StartsWith("storage_key_invalid", StringComparison.Ordinal);

    private enum Outcome { Clean, Infected, Failed, Skipped, LostRace, Held }

    private async Task<Outcome> ScanOneAsync(Guid tenant, PendingDocument doc, List<(PendingDocument, Guid, FailureCounts, string)> timedOut, bool allowed, List<(PendingDocument Doc, string Detail)>? held, CancellationToken ct)
    {
        // Paused: the file is not read and not sent. It stays pending (scan_failed is an audit row, never a verdict), once a minute like any failure, with the reason.
        var result = allowed ? await ScanFileAsync(tenant, doc, ct) : new ScanResult(ScanVerdict.Failed, $"scan_paused: {_gate!.Reason}");

        switch (result.Verdict)
        {
            case ScanVerdict.Clean:
                if (held is not null) { held.Add((doc, result.Detail)); return Outcome.Held; }          // not yet: see ReleaseHeldAsync
                return await RecordAsync(tenant, doc, "clean", result.Detail, Outcome.Clean, ct);
            case ScanVerdict.Infected:
                return await RecordAsync(tenant, doc, "infected", result.Detail, Outcome.Infected, ct);
            default:
                log.LogWarning("Scan of document {Document} failed closed: {Detail}", doc.Id, result.Detail);
                var asked = await SetAsync(tenant, doc.Id, "scan_failed", result.Detail, ct);
                if (asked != "scan_failed") return Settle(doc, asked);                   // somebody else decided it meanwhile
                var kind = IsDeterministic(result.Detail) ? FailureKind.Deterministic
                         : result.Detail.StartsWith("timeout", StringComparison.Ordinal) ? FailureKind.Timeout
                         : result.Detail.StartsWith("file_missing", StringComparison.Ordinal) ? FailureKind.Missing : FailureKind.Infrastructure;
                // A clamd that did not answer (down, reset, timed out, empty): it may have been restarted, so the next document waits for a fresh canary.
                if (allowed && (kind == FailureKind.Infrastructure || kind == FailureKind.Timeout)) _gate?.ClamdFailed();
                // Whose fault? Only what is the DOCUMENT's spends attempts (ScanFailureLedger). A timeout is counted against the document only once other files in the pass scanned fine
                // (end of the pass); until then it is the daemon's, like an outage or a pause, and spends nothing.
                var counts = ledger.Record(doc.Id, kind == FailureKind.Timeout ? FailureKind.Infrastructure : kind);
                if (kind == FailureKind.Timeout) timedOut.Add((doc, tenant, counts, result.Detail));
                if (kind == FailureKind.Missing && (counts.Missing >= ScanFailureLedger.MissingGiveUpAfter
                    || (counts.Missing >= ScanFailureLedger.MissingGiveUpAfterWhenOld && DateTime.UtcNow - doc.UploadedAt > ScanFailureLedger.OldDocument)))
                {
                    var gone = await SetAsync(tenant, doc.Id, "skipped", $"scan_unavailable: the stored file is missing ({counts.Missing} attempts)", ct);
                    ledger.Forget(doc.Id);
                    return gone == "applied" ? Outcome.Skipped : Settle(doc, gone);
                }
                if (counts.Deterministic >= ScanFailureLedger.GiveUpAfter)
                {
                    // Five attempts that could never succeed (the file is not the one that was uploaded, or clamd refuses its size): stop asking. 'skipped' means not
                    // checked, so still never released. A clamd outage never gets here: it is not the document's fault, and the document stays pending.
                    var gaveUp = await SetAsync(tenant, doc.Id, "skipped",
                        $"scan_unavailable: gave up after {ScanFailureLedger.GiveUpAfter} failed attempts; last: {result.Detail}", ct);
                    ledger.Forget(doc.Id);
                    return gaveUp == "applied" ? Outcome.Skipped : Settle(doc, gaveUp);
                }
                return Outcome.Failed;
        }
    }

    /// <summary>Streams the file to clamd, hashing exactly the bytes sent, and compares with the checksum stored at upload.</summary>
    private async Task<ScanResult> ScanFileAsync(Guid tenant, PendingDocument doc, CancellationToken ct)
    {
        string path;
        try { path = store.PathFor(tenant, doc.StorageKey); }
        catch (ArgumentException) { return new ScanResult(ScanVerdict.Failed, "storage_key_invalid: the stored key is not one this system issues, so there is no file to read"); }
        if (!File.Exists(path)) return new ScanResult(ScanVerdict.Failed, "file_missing: the stored file is not on disk");

        ScanResult result;
        string sha256;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var hashing = new HashingReadStream(file))
        {
            // A time budget for THIS document, on top of the daemon's own timeout: one slow stream cannot hold a whole pass.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(DocumentSeconds));
            try { result = await clamd.ScanAsync(hashing, budget.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new ScanResult(ScanVerdict.Failed, $"timeout: the document's time budget of {DocumentSeconds} s ran out"); }
            sha256 = hashing.Hex();
        }

        // What clamd cleared and what was stored at upload are compared on the same bytes: a file swapped or altered on disk after upload is
        // never cleared by a scan of something else. A document with no stored checksum cannot be shown to be the uploaded file either.
        if (result.Verdict == ScanVerdict.Clean && !string.Equals(sha256, doc.Checksum, StringComparison.OrdinalIgnoreCase))
            return new ScanResult(ScanVerdict.Failed, doc.Checksum.Length == 0
                ? "checksum_mismatch: no checksum was stored for this file, so what was scanned cannot be shown to be what was uploaded"
                : "checksum_mismatch: the file on disk is not the file that was stored at upload");
        return result;
    }

    private async Task<Outcome> RecordAsync(Guid tenant, PendingDocument doc, string status, string detail, Outcome applied, CancellationToken ct)
    {
        var outcome = await SetAsync(tenant, doc.Id, status, detail, ct);
        if (outcome == "applied") { ledger.Forget(doc.Id); return applied; }
        return Settle(doc, outcome);
    }

    /// <summary>
    /// The canaries are asked again NOW, after the batch, whatever the age of the last answer (the daemon that answered the batch may not be the one that passed them at the start). Passing: every
    /// held clean answer is recorded. Failing: none is, and each document is left pending with a scan_failed row that says why (an outage spends nothing of the document's patience, W2.9).
    /// </summary>
    private async Task<(int Clean, int Failed, int Lost)> ReleaseHeldAsync(Guid tenant, List<(PendingDocument Doc, string Detail)> held, CancellationToken ct)
    {
        var trusted = await _gate!.AllowsScanningAsync(atPassStart: true, ct);
        int clean = 0, failed = 0, lost = 0;
        foreach (var (doc, detail) in held)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (trusted)
                {
                    if (await RecordAsync(tenant, doc, "clean", detail, Outcome.Clean, ct) == Outcome.Clean) clean++; else lost++;
                    continue;
                }
                var why = $"scan_paused: {_gate.Reason} (clamd said OK to this document, but it no longer passes the canaries, so that answer is not trusted)";
                var asked = await SetAsync(tenant, doc.Id, "scan_failed", why, ct);
                if (asked != "scan_failed") { Settle(doc, asked); lost++; continue; }                // somebody else decided it meanwhile
                ledger.Record(doc.Id, FailureKind.Infrastructure);
                log.LogWarning("Document {Document} was answered OK by a clamd that no longer passes the canaries; the answer is not recorded and the document stays pending", doc.Id);
                failed++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed++;
                ledger.RecordFailure(doc.Id, deterministic: false);
                log.LogError(e, "Could not record the verdict for document {Document}; it stays pending", doc.Id);
            }
        }
        return (clean, failed, lost);
    }

    /// <summary>The database refused the verdict: another worker got there first (terminal), or the document is gone. Neither is an error.</summary>
    private Outcome Settle(PendingDocument doc, string outcome)
    {
        ledger.Forget(doc.Id);
        if (outcome is "rejected_terminal" or "not_found") { log.LogInformation("Document {Document} was already decided ({Outcome})", doc.Id, outcome); return Outcome.LostRace; }
        throw new InvalidOperationException($"set_document_scan_status refused the verdict for {doc.Id}: {outcome}");
    }

    private async Task<string> SetAsync(Guid tenant, Guid id, string status, string detail, CancellationToken ct)
    {
        await using var session = await db.OpenForTenantAsync(tenant, ct);
        var row = await session.QuerySingleOrDefaultAsync<Verdict>(
            "select outcome as \"Outcome\", status as \"Status\" from set_document_scan_status(@id, @status, @detail)", new { id, status, detail }, ct);
        await session.CommitAsync(ct);                  // the audit row and the verdict land together, or not at all
        return row?.Outcome ?? "no_result";
    }

    private async Task<List<Guid>> ListTenantsAsync(CancellationToken ct)
    {
        await using var session = await db.OpenAsync(ct);
        var ids = (await session.QueryAsync<Guid>("select tenant_id from list_tenants_with_pending()", null, ct)).ToList();
        await session.CommitAsync(ct);
        return ids;
    }

    /// <summary>The most pages of the queue (200 documents each) one listing walks: a bound on the work, not a limit on the queue.</summary>
    public const int MaxPages = 10;

    /// <summary>
    /// The documents the worker may attempt now, oldest first: it walks the queue page by page, skipping what failed a moment ago (the ledger), until it has
    /// <paramref name="want"/> of them or the queue ends, so a page full of documents that cannot be scanned right now never hides the ones behind it.
    /// </summary>
    private async Task<List<PendingDocument>> ListEligibleAsync(Guid tenant, ScanScope? scope, int want, CancellationToken ct)
    {
        var eligible = new List<PendingDocument>();
        DateTime? at = null;
        Guid? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            await using var session = await db.OpenForTenantAsync(tenant, ct);
            var rows = (await session.QueryAsync<PendingDocument>(
                "select id, storage_key, byte_size, checksum, uploaded_at from list_pending_documents(@tenant, @at::timestamptz, @after::uuid)",
                new { tenant, at, after }, ct)).ToList();
            await session.CommitAsync(ct);

            eligible.AddRange(rows.Where(d => (scope?.Document is null || d.Id == scope.Document) && ledger.MayAttempt(d.Id)));
            if (eligible.Count >= want || rows.Count < 200) break;
            (at, after) = (rows[^1].UploadedAt, rows[^1].Id);
        }
        return eligible;
    }

    private sealed record Verdict(string Outcome, string Status);
}
