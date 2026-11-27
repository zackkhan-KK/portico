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
// A download is a read of the file itself, so it writes a submission_document.downloaded audit row in the same
// transaction, BEFORE any byte is returned. If the audit insert fails the request fails and nothing is sent.
//
// Bytes come through IStaffDocumentSource. This slice owns that seam so the gate and the audit do not wait on the
// storage workstream. Until storage registers an implementation, a clean file is answered 503 (fail closed):
// downloads stay off, rather than the endpoint guessing a path on disk.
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
/// IAttachmentStore); this slice only needs "open this tenant's file by its database-issued key".
/// </summary>
public interface IStaffDocumentSource
{
    /// <summary>The file's content, or null when storage no longer holds it. The caller disposes the stream.</summary>
    Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct);
}

public sealed class StaffDocumentsEndpoints : IEndpointModule
{
    private const int MaxDownloadNameLength = 150;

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

        // The gate. Everything but 'clean' is refused before storage is touched.
        if (document.ScanStatus != "clean") return NotClean(document.ScanStatus);

        // Optional on purpose: storage registers the seam when it is ready, and until then downloads stay off.
        // (An unregistered service parameter would be inferred as a request body, so it is looked up here.)
        var source = http.RequestServices.GetService<IStaffDocumentSource>();
        if (source is null)
            return ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "downloads_unavailable",
                "File downloads aren't switched on yet. Nothing was changed. Ask an administrator to switch them on.");

        var stream = await source.OpenReadAsync(session.TenantId, document.StorageKey, ct);
        if (stream is null)
            return ApiErrors.Of(StatusCodes.Status404NotFound, "document_missing",
                "This file is no longer in storage. Nothing was changed. Tell an administrator so it can be restored.");

        try
        {
            // Accountable before any byte leaves: if this insert fails the stream is dropped and the request fails.
            await audit.WriteAsync("submission_document.downloaded", "submission_document", document.Id, ct: ct);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }

        // Never rendered by the browser, never sniffed into something else: always an attachment of opaque bytes.
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Stream(stream, "application/octet-stream", fileDownloadName: SafeName(document.Filename));
    }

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
    /// The name a browser saves the file under. The visitor chose the original, so it is untrusted: control
    /// characters, quotes, path separators and header delimiters are dropped, and the length is capped.
    /// </summary>
    internal static string SafeName(string original)
    {
        var cleaned = new StringBuilder(original.Length);
        foreach (var c in original)
        {
            if (char.IsControl(c) || c is '"' or '\\' or '/' or ':' or ';' or '<' or '>' or '|' or '?' or '*') continue;
            cleaned.Append(c);
        }
        var name = cleaned.ToString().Trim().TrimStart('.');
        if (name.Length > MaxDownloadNameLength) name = name[..MaxDownloadNameLength];
        return name.Length == 0 ? "document" : name;
    }
}
