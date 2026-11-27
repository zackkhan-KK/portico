// Staff access to an uploaded file. The rule is one line: a file is served only when its scan_status is 'clean'.
//   GET  /api/staff/documents/{id}/download   min staff_viewer   403 unless clean; a pending file wakes the scan worker
//   POST /api/staff/documents/{id}/scan       min staff_reviewer 202 for a pending file (the worker is woken), 409 scan_already_decided for a terminal one
//
// The request path never scans and never records a verdict: the scan worker does, on its own database login (ScanWorker, ScanRunner). Asking
// for a pending file only wakes it.
//
// Fail closed: pending, infected and skipped are all 403 `document_not_released`, and the message says which kind of
// "no" it is in plain words (it never leaks the scanner's detail, which is in the audit row). A served file is an
// attachment with nosniff and no-store, so the browser downloads it and never runs or caches it.
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Features.Scanning;

public sealed class DocumentEndpoints : IEndpointModule
{
    private static readonly HashSet<string> ServedTypes = new(StringComparer.Ordinal)
    {
        "application/pdf", "image/jpeg", "image/png",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    };

    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapApiGroup("/api/staff/documents");
        group.MapGet("/{id}/download", DownloadAsync).RequireStaff(StaffRole.Viewer);
        group.MapPost("/{id}/scan", ScanAsync).RequireStaff(StaffRole.Reviewer);
    }

    private static async Task<IResult> DownloadAsync(string id, HttpContext http, DocumentScanService scans, AuditWriter audit, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var documentId)) return NotFound();
        var doc = await scans.FindAsync(documentId, ct);
        if (doc is null) return NotFound();

        if (doc.ScanStatus == "pending") scans.RequestScan();       // the worker will look; this request does not wait for it

        if (doc.ScanStatus != "clean")
            return ApiErrors.Of(StatusCodes.Status403Forbidden, "document_not_released", doc.ScanStatus switch
            {
                "infected" => "This file was flagged as unsafe and cannot be opened.",
                "skipped" => "This file was not checked and cannot be opened.",
                _ => "This file has not been checked for viruses yet, so it cannot be opened. It is being checked; try again in a minute.",
            });

        var path = scans.PathFor(doc);
        if (!File.Exists(path)) return ApiErrors.Of(StatusCodes.Status404NotFound, "file_missing", "The file for this document is not available.");

        // 'clean' was a verdict about the bytes that were scanned. Before they are handed out, they are compared with the checksum stored at upload once more, so a file
        // changed on disk AFTER its scan is never served on the strength of that scan.
        if (doc.Checksum.Length > 0 && !await ChecksumMatchesAsync(path, doc.Checksum, ct))
        {
            await audit.WriteAsync("document.download_blocked", "submission_document", doc.Id, after: new { reason = "checksum_mismatch" }, ct: ct);
            return ApiErrors.Of(StatusCodes.Status403Forbidden, "document_not_released", "This file no longer matches what was uploaded, so it cannot be opened.");
        }

        await audit.WriteAsync("document.downloaded", "submission_document", doc.Id, ct: ct);

        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.CacheControl = "no-store";
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Results.File(stream, ServedTypes.Contains(doc.ContentType) ? doc.ContentType : "application/octet-stream",
            fileDownloadName: DownloadName(doc.Filename), enableRangeProcessing: false);
    }

    private static async Task<IResult> ScanAsync(string id, DocumentScanService scans, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var documentId)) return NotFound();
        var doc = await scans.FindAsync(documentId, ct);
        if (doc is null) return NotFound();

        if (doc.ScanStatus != "pending")
            return ApiErrors.Of(StatusCodes.Status409Conflict, "scan_already_decided", doc.ScanStatus == "skipped"
                ? "This file was not checked, and it cannot be checked again here."
                : "This file has already been checked and its result cannot change.");

        scans.RequestScan();
        return Results.Accepted(value: new { status = doc.ScanStatus, queued = true });
    }

    private static IResult NotFound() => ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "No such document.");

    /// <summary>The name a browser saves as: no path or markup characters, whatever the visitor called it.</summary>
    internal static string DownloadName(string stored)
    {
        // The same reduction every file name gets (last path segment, no control, formatting or separator characters, at most 100), then the characters a file system refuses.
        var name = new string(FileNames.Sanitize(stored).Select(c => "<>:\"|?*".Contains(c) ? '_' : c).ToArray()).Trim();
        return name.Length == 0 ? "document" : name;
    }

    private static async Task<bool> ChecksumMatchesAsync(string path, string expected, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(file, ct);
        return string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase);
    }
}
