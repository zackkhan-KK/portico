// Turns a clamd answer into a recorded verdict, and decides what a staff member may be given.
//
// WHY SCAN ON FIRST STAFF ACCESS, not during the upload: public_submit does not return document ids and the
// anonymous role cannot read submission_document, so the upload request has no way to name the document it just
// created (set_document_scan_status takes a document id). A staff session can read the document, so the scan runs when a
// document is first needed: the download endpoint scans a pending file, and a reviewer can force a scan. Nothing is ever
// served until a scan has said clean; failing to scan leaves the file pending and blocked. (Scanning at upload needs
// public_submit to return document ids: a contract change, offered in the W2.3 report.)
//
// Every verdict, and every failed attempt, is audited by set_document_scan_status (011). A failed attempt has no
// verdict to record, so it is sent as a request for 'pending', which the function REFUSES (rejected_invalid_status) and
// audits with the reason in `detail`: "scan_failed: unreachable: ...". The status never moves.
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Scanning;

public sealed record DocumentRow(Guid Id, string StorageKey, string ScanStatus, string Filename, string ContentType);

/// <summary>A terminal document asked to change state again, or a verdict the database refused.</summary>
public sealed class ScanTransitionException(string outcome) : Exception(outcome)
{
    public string Outcome { get; } = outcome;
}

public enum ScanAttempt { Applied, Failed, FileMissing }

public sealed class DocumentScanService(RequestDb db, SessionContext session, IAttachmentStore store, ClamdClient clamd, ILogger<DocumentScanService> log)
{
    public const string ScanFailedPrefix = "scan_failed: ";

    public Task<DocumentRow?> FindAsync(Guid id, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<DocumentRow>(
            "select id, storage_key, scan_status, filename, content_type from submission_document where id = @id", new { id }, ct);

    public string PathFor(DocumentRow doc) => store.PathFor(session.TenantId, doc.StorageKey);

    /// <summary>
    /// Scans a PENDING document. Throws ScanTransitionException for one that is not pending (a second scan of a
    /// terminal document raises), and when the database refuses the verdict.
    /// </summary>
    public async Task<ScanAttempt> ScanAsync(DocumentRow doc, CancellationToken ct)
    {
        if (!string.Equals(doc.ScanStatus, "pending", StringComparison.Ordinal))
            throw new ScanTransitionException("rejected_terminal");

        var path = PathFor(doc);
        if (!File.Exists(path)) return ScanAttempt.FileMissing;

        ScanResult result;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            result = await clamd.ScanAsync(file, ct);

        switch (result.Verdict)
        {
            case ScanVerdict.Clean:
                await SetAsync(doc.Id, "clean", result.Detail, ct);
                return ScanAttempt.Applied;
            case ScanVerdict.Infected:
                await SetAsync(doc.Id, "infected", result.Detail, ct);
                return ScanAttempt.Applied;
            default:
                // No verdict: ask for 'pending', which the function refuses and audits. The file stays pending and blocked.
                log.LogWarning("Scan of document {Document} failed closed: {Detail}", doc.Id, result.Detail);
                var refused = await db.QuerySingleOrDefaultAsync<Result>(
                    "select outcome as \"Outcome\", status as \"Status\" from set_document_scan_status(@id, 'pending', @detail)",
                    new { id = doc.Id, detail = ScanFailedPrefix + result.Detail }, ct);
                if (refused is not { Outcome: "rejected_invalid_status" })
                    throw new InvalidOperationException($"A failed scan must be refused as rejected_invalid_status, got {refused?.Outcome}.");
                return ScanAttempt.Failed;
        }
    }

    private async Task SetAsync(Guid id, string status, string detail, CancellationToken ct)
    {
        var result = await db.QuerySingleOrDefaultAsync<Result>(
            "select outcome as \"Outcome\", status as \"Status\" from set_document_scan_status(@id, @status, @detail)",
            new { id, status, detail }, ct);
        if (result is not { Outcome: "applied" }) throw new ScanTransitionException(result?.Outcome ?? "no_result");
    }

    private sealed record Result(string Outcome, string Status);
}
