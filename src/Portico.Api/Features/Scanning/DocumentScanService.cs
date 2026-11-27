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
// verdict to record, so it is reported as the outcome 'scan_failed' (011): the document stays pending, and the audit row
// (action document.scan_failed) carries the reason in `detail`, for example "unreachable: ...", "timeout: ..." or
// "size_exceeded: ...". The status never moves.
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Scanning;

public sealed record DocumentRow(Guid Id, string StorageKey, string ScanStatus, string Filename, string ContentType, string Checksum = "");

/// <summary>A terminal document asked to change state again, or a verdict the database refused.</summary>
public sealed class ScanTransitionException(string outcome) : Exception(outcome)
{
    public string Outcome { get; } = outcome;
}

public enum ScanAttempt { Applied, Failed, FileMissing }

public sealed class DocumentScanService(RequestDb db, SessionContext session, IAttachmentStore store, ClamdClient clamd, ScanFailureLedger ledger, ILogger<DocumentScanService> log)
{
    public const string ScanFailedPrefix = "scan_failed: ";

    public Task<DocumentRow?> FindAsync(Guid id, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<DocumentRow>(
            "select id, storage_key, scan_status, filename, content_type, checksum from submission_document where id = @id", new { id }, ct);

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
        if (!ledger.MayAttempt(doc.Id)) return ScanAttempt.Failed;            // it failed a moment ago: no second attempt, and no second audit row, for the same outage

        // The SHA-256 is taken from the very bytes handed to clamd, as they are read, so "what clamd cleared" and "what was stored at upload"
        // are compared on the same bytes: a file swapped or altered on disk after upload is never cleared by a scan of something else.
        ScanResult result;
        string sha256;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var hashing = new HashingReadStream(file))
        {
            result = await clamd.ScanAsync(hashing, ct);
            sha256 = hashing.Hex();
        }
        if (result.Verdict == ScanVerdict.Clean && !string.Equals(sha256, doc.Checksum, StringComparison.OrdinalIgnoreCase))
            result = new ScanResult(ScanVerdict.Failed, doc.Checksum.Length == 0
                ? "checksum_mismatch: no checksum was stored for this file, so what was scanned cannot be shown to be what was uploaded"
                : "checksum_mismatch: the file on disk is not the file that was stored at upload");

        switch (result.Verdict)
        {
            case ScanVerdict.Clean:
                await SetAsync(doc.Id, "clean", result.Detail, ct);
                ledger.Forget(doc.Id);
                return ScanAttempt.Applied;
            case ScanVerdict.Infected:
                await SetAsync(doc.Id, "infected", result.Detail, ct);
                ledger.Forget(doc.Id);
                return ScanAttempt.Applied;
            default:
                // No verdict: ask for 'pending', which the function refuses and audits. The file stays pending and blocked.
                log.LogWarning("Scan of document {Document} failed closed: {Detail}", doc.Id, result.Detail);
                var failed = await db.QuerySingleOrDefaultAsync<Result>(
                    "select outcome as \"Outcome\", status as \"Status\" from set_document_scan_status(@id, 'scan_failed', @detail)",
                    new { id = doc.Id, detail = result.Detail }, ct);
                if (failed is not { Outcome: "scan_failed" })
                    throw new ScanTransitionException(failed?.Outcome ?? "no_result");
                if (ledger.RecordFailure(doc.Id) >= ScanFailureLedger.GiveUpAfter)
                {
                    // Five attempts spread over time and none could scan it: stop asking. Skipped means "not checked": it is still never released.
                    await SetAsync(doc.Id, "skipped", $"scan_unavailable: gave up after {ScanFailureLedger.GiveUpAfter} failed attempts; last: {result.Detail}", ct);
                    ledger.Forget(doc.Id);
                    return ScanAttempt.Applied;
                }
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

/// <summary>Passes reads through and takes the SHA-256 of exactly the bytes that were read.</summary>
internal sealed class HashingReadStream(Stream inner) : Stream
{
    private readonly System.Security.Cryptography.IncrementalHash _hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
    private string? _hex;

    public string Hex() => _hex ??= Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, count);
        if (n > 0) _hash.AppendData(buffer, offset, n);
        return n;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = await inner.ReadAsync(buffer, ct);
        if (n > 0) _hash.AppendData(buffer.Span[..n]);
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
}
