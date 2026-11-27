// GET /api/staff/submissions/{id}/documents/{documentId}/download: min role staff_viewer.
//
// THE RULE: a file is downloaded only when its scan_status is 'clean'. Attachments are stored 'pending' and
// nothing marks them clean until the owner chooses a scanner, so today this endpoint refuses every real file.
// That is the intended behaviour, not a gap. The refusal is made here, from the database row, before storage is
// asked for anything: a pending, infected or skipped file is answered with 409 and a JSON error, the file is
// never opened, and no byte of it is sent. Hiding a link in the page is a courtesy; this is the control.
//
// Tenant scoping is row-level security on submission_document, as everywhere: there is no tenant filter here,
// and a document in another tenant, or one that belongs to a different submission than the URL names, reads as
// 404, identical to an id that never existed.
//
// Audit, in the request transaction:
//   a download         submission_document.downloaded       written BEFORE any byte is returned; if the insert
//                                                           fails the request fails and nothing is sent
//   a refused download submission_document.download_refused with the reason (pending, infected, skipped or
//                                                           no_source), so an attempt to take an unscanned file
//                                                           is on the record (ruling R4)
//
// The scan status is checked twice: before storage is asked for the file, and again after it is open and before the
// first byte. A scanner that marks the file infected between the two is caught by the second check. (A row lock
// would close the window completely, but the application role may not lock submission_document rows: migration 009
// restricts that table's writes to the scanner's column. If the scanner is given a lock-friendly path later, this
// can become FOR SHARE.)
//
// Bytes come through IStaffDocumentSource. This slice owns that seam so the gate and the audit do not wait on the
// storage workstream. Until storage registers an implementation, a clean file is answered 503 (fail closed):
// downloads stay off, rather than the endpoint guessing a path on disk.
//
// Content type (ruling R6): always application/octet-stream with Content-Disposition attachment and nosniff,
// never the stored type, so a browser can never render an uploaded file inline.
using System.Globalization;
using System.Text;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

/// <summary>
/// How a staff download reads a stored file. The storage workstream supplies the implementation (for example over
/// IAttachmentStore).
///
/// CONTRACT for an implementation: <c>storageKey</c> is OPAQUE and DATABASE-ISSUED, and it is always scoped by
/// <c>tenantId</c>. It is never a path the caller chose. The endpoint refuses any key that is empty, rooted, holds
/// a backslash or a control character, or has a "." or ".." or empty segment, before calling this; an
/// implementation must still treat its input as untrusted and resolve it only inside that tenant's own area.
/// </summary>
public interface IStaffDocumentSource
{
    /// <summary>The file's content, or null when storage no longer holds it. The caller disposes the stream.</summary>
    Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct);
}

public sealed class StaffDocumentsEndpoints : IEndpointModule
{
    private const int MaxDownloadNameLength = 150;
    private const int MaxKeyLength = 512;

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/staff/submissions")
            .MapGet("/{id}/documents/{documentId}/download", DownloadAsync)
            .RequireStaff(StaffRole.Viewer);
    }

    private sealed record DocumentRow(Guid Id, string Filename, string ScanStatus, string StorageKey);

    private static async Task<IResult> DownloadAsync(
        string id, string documentId, HttpContext http, RequestDb db, AuditWriter audit, SessionContext session,
        CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var submissionId) || !Guid.TryParse(documentId, out var docId)) return NotFound();

        var document = await db.QuerySingleOrDefaultAsync<DocumentRow>("""
            select id, filename, scan_status, storage_key
            from submission_document
            where id = @docId and submission_id = @submissionId
            """, new { docId, submissionId }, ct);
        if (document is null) return NotFound();

        // The gate. Everything but 'clean' is refused before storage is touched, and the refusal is recorded.
        if (document.ScanStatus != "clean")
        {
            await Refused(audit, document, document.ScanStatus, document.ScanStatus, ct);
            return NotClean(document.ScanStatus);
        }

        // Optional on purpose: storage registers the seam when it is ready, and until then downloads stay off.
        // (An unregistered service parameter would be inferred as a request body, so it is looked up here.)
        var source = http.RequestServices.GetService<IStaffDocumentSource>();
        if (source is null)
        {
            await Refused(audit, document, "no_source", document.ScanStatus, ct);
            return ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "downloads_unavailable",
                "File downloads aren't switched on yet. Nothing was changed. Ask an administrator to switch them on.");
        }

        // A key the database would never issue is not passed to storage at all.
        var stream = IsPlainRelativeKey(document.StorageKey)
            ? await source.OpenReadAsync(session.TenantId, document.StorageKey, ct)
            : null;
        if (stream is null)
            return ApiErrors.Of(StatusCodes.Status404NotFound, "document_missing",
                "This file is no longer in storage. Nothing was changed. Tell an administrator so it can be restored.");

        try
        {
            // Second check, with the file open and before any byte: the scan result may have changed meanwhile. It
            // is inside this try so that anything that goes wrong here, or in the audit insert below, drops the stream.
            var current = await db.QuerySingleOrDefaultAsync<string>(
                "select scan_status from submission_document where id = @id", new { id = document.Id }, ct);
            if (current is null)
            {
                await stream.DisposeAsync();
                return NotFound();
            }
            if (current != "clean")
            {
                await stream.DisposeAsync();
                await Refused(audit, document, "changed_during_request", current, ct);
                return NotClean(current);   // what the file IS now, not what it was
            }

            // Accountable before any byte leaves: if this insert fails the stream is dropped and the request fails.
            await audit.WriteAsync("submission_document.downloaded", "submission_document", document.Id, ct: ct);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        // The stream is disposed when the response is done, however it ends.
        http.Response.RegisterForDispose(stream);

        // Never rendered by the browser, never sniffed into something else: always an attachment of opaque bytes.
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Stream(stream, "application/octet-stream", fileDownloadName: SafeName(document.Filename));
    }

    /// <summary>The refusal row says why (reason) and what the file's scan status was when it refused (status): for a change during the request that is the status it HAD by then.</summary>
    private static Task Refused(AuditWriter audit, DocumentRow document, string reason, string status, CancellationToken ct) =>
        audit.WriteAsync("submission_document.download_refused", "submission_document", document.Id, after: new { reason, status }, ct: ct);

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "There is no such file on this application.");

    private static IResult NotClean(string scanStatus) => scanStatus switch
    {
        "pending" => ApiErrors.Of(StatusCodes.Status409Conflict, "document_not_clean",
            "This file is awaiting a virus scan, so it can't be downloaded yet. Nothing was changed."),
        "infected" => ApiErrors.Of(StatusCodes.Status409Conflict, "document_not_clean",
            "This file was blocked by the virus scan, so it can't be downloaded. Nothing was changed."),
        _ => ApiErrors.Of(StatusCodes.Status409Conflict, "document_not_clean",
            "This file wasn't scanned, so it can't be downloaded. Nothing was changed."),
    };

    /// <summary>
    /// True for a key that looks like what the database issues: a plain relative path of ordinary segments. False
    /// for empty, over-long, rooted, backslashed, control-character keys and any ".", ".." or empty segment.
    /// </summary>
    public static bool IsPlainRelativeKey(string key)
    {
        if (key.Length is 0 or > MaxKeyLength) return false;
        if (key[0] is '/' or '\\' || key.Contains('\\') || key.Any(char.IsControl)) return false;
        return key.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");
    }

    /// <summary>
    /// The name a browser saves the file under. The visitor chose the original, so it is untrusted. Dropped:
    /// control characters, format characters (zero-width and bidirectional overrides, which can make
    /// "invoice(RLO)fdp.exe" read as "invoiceexe.pdf"), line and paragraph separators, quotes, path separators and
    /// header delimiters. Leading dots go, the length is capped, and an empty result is "document".
    /// </summary>
    public static string SafeName(string original)
    {
        var cleaned = new StringBuilder(original.Length);
        foreach (var c in original)
        {
            var category = char.GetUnicodeCategory(c);
            if (char.IsControl(c)
                || category is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                || c is '"' or '\\' or '/' or ':' or ';' or '<' or '>' or '|' or '?' or '*') continue;
            cleaned.Append(c);
        }
        var name = cleaned.ToString().Trim().TrimStart('.');
        if (name.Length > MaxDownloadNameLength) name = name[..MaxDownloadNameLength];
        return name.Length == 0 ? "document" : name;
    }
}
