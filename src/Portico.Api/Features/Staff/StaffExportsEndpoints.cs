// The export API, REQUEST HALF (W5.1 round 1, item 12). The rules live in the database (export_request, export_download_open: role, tenant,
// window, prefix, abandoned jobs, one open export per tenant); this layer maps them to HTTP and adds what the database cannot see.
//
//   POST /api/staff/exports                 staff_admin. Body optional: { scope: "full", format: "csv" } (anything else is 400); unknown members are 400.
//                                           202 { id, status, already_open }. A repeat while one is open returns THAT job. Capped: Exports:MaxRequestsPer24h
//                                           (default 3) NEW exports per tenant per 24 h, counted in audit_event, otherwise 429 retry_later.
//   GET  /api/staff/exports/{id}            any staff. The status columns only: never a storage key, attempts or lease. Unknown and another tenant's: the same 404.
//   POST /api/staff/exports/{id}/download   staff_admin. export_download_open, then the transaction is COMMITTED, then the file streams: a failed
//                                           commit means no download. Unknown, foreign and not complete: the same 404. Past the one-hour window: 410 export_expired.
//                                           Capped: Exports:MaxDownloadOpensPerJob (default 5) opens per job, counted in audit_event, otherwise 429.
//
// REFUSALS ARE AUDITED HERE. A database refusal is an exception, which aborts the transaction and rolls back anything the function wrote,
// including any audit row it meant to write. So after the refusal the transaction is restarted and THIS layer writes the audit row
// (export.request_refused / export.download_refused, with the reason), through the ordinary request-path audit writer. Rate-limit
// refusals are audited the same way.
//
// NOT IN THIS SLICE (recorded in PILOT-READINESS): a recent-MFA step-up before a download, and notifying the other admins of a tenant.
// The session is already MFA-verified: a pending-MFA cookie is not a staff session at all.
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

public sealed class StaffExportsEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapApiGroup("/api/staff/exports");
        group.MapPost("", CreateAsync).RequireStaff(StaffRole.Admin);
        group.MapGet("/{id}", GetAsync).RequireStaff(StaffRole.Viewer);
        group.MapPost("/{id}/download", DownloadAsync).RequireStaff(StaffRole.Admin);
    }

    private sealed record CreateBody(string? Scope, string? Format);
    private sealed record Created(Guid JobId, string Status, bool AlreadyOpen);
    private sealed record StatusRow(Guid Id, string Scope, string Format, string Status, long? RowCount, DateTime CreatedAt, DateTime? CompletedAt, string? FailureCode);
    private sealed record Opened(string StorageKey, long? RowCount);

    private static IResult NotFound() => ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "No such export.");

    private static IResult RetryLater(HttpContext ctx, TimeSpan after)
    {
        ctx.Response.Headers.RetryAfter = ((int)after.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ApiErrors.Of(StatusCodes.Status429TooManyRequests, "retry_later", "Too many export requests just now. Try again later.");
    }

    /// <summary>Maps a refusal the export functions raise. Null when it is not one of theirs.</summary>
    private static IResult? Refusal(PostgresException ex) => ex.MessageText switch
    {
        "insufficient_role" => ApiErrors.Forbidden(),
        "not_authenticated" or "tenant_mismatch" => ApiErrors.Unauthenticated(),
        "export_unsupported" => ApiBody.Invalid("scope", "Only a full export in CSV is available."),
        "export_not_available" => NotFound(),
        "export_expired" => ApiErrors.Of(StatusCodes.Status410Gone, "export_expired", "This export is no longer available. Request a new one."),
        _ => null,
    };

    private static async Task<IResult> CreateAsync(
        HttpRequest request, HttpContext ctx, RequestDb db, SessionContext session, AuditWriter audit, IConfiguration config, CancellationToken ct)
    {
        CreateBody body;
        if (request.ContentLength is 0 || !request.HasJsonContentType()) body = new CreateBody(null, null);
        else if (await ApiBody.ReadAsync<CreateBody>(request, ct) is { } read) body = read;
        else return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_body", "The request body is not valid.");

        // New exports per tenant per 24 h. A request that would only return the job already open is not a new export.
        var cap = Math.Max(1, config.GetValue("Exports:MaxRequestsPer24h", 3));
        var open = await db.ExecuteScalarAsync<bool>("select exists (select 1 from export_job where scope = 'full' and format = 'csv' and status in ('queued', 'running'))", null, ct);
        var made = await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.requested' and created_at > now() - interval '24 hours'", null, ct);
        if (!open && made >= cap)
        {
            await audit.WriteAsync("export.request_refused", "export_job", null, after: new { reason = "rate_limit" }, ct: ct);
            return RetryLater(ctx, TimeSpan.FromHours(1));
        }

        try
        {
            var created = await db.QuerySingleOrDefaultAsync<Created>(
                "select job_id, status, already_open from export_request(@tenantId, @scope, @format)",
                new { tenantId = session.TenantId, scope = body.Scope ?? "full", format = body.Format ?? "csv" }, ct);
            return Results.Json(new { id = created!.JobId, status = created.Status, already_open = created.AlreadyOpen }, statusCode: StatusCodes.Status202Accepted);
        }
        catch (PostgresException ex) when (Refusal(ex) is not null)
        {
            await db.RollbackAndRestartAsync(ct);   // the refusal aborted the transaction (and with it anything the function wrote)
            await audit.WriteAsync("export.request_refused", "export_job", null, after: new { reason = ex.MessageText }, ct: ct);
            return Refusal(ex)!;
        }
    }

    private static async Task<IResult> GetAsync(string id, RequestDb db, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var jobId)) return NotFound();
        // No tenant filter and no storage_key/attempts/lease_until: row-level security scopes the tenant, and column privileges scope the columns.
        var row = await db.QuerySingleOrDefaultAsync<StatusRow>(
            "select id, scope, format, status, row_count, created_at, completed_at, failure_code from export_job where id = @jobId", new { jobId }, ct);
        return row is null
            ? NotFound()
            : Results.Json(new { id = row.Id, scope = row.Scope, format = row.Format, status = row.Status, row_count = row.RowCount,
                                 created_at = row.CreatedAt, completed_at = row.CompletedAt, failure_code = row.FailureCode });
    }

    private static async Task<IResult> DownloadAsync(
        string id, HttpContext ctx, RequestDb db, SessionContext session, AuditWriter audit, IExportStore store, IConfiguration config, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var jobId)) return NotFound();

        var maxOpens = Math.Max(1, config.GetValue("Exports:MaxDownloadOpensPerJob", 5));
        var opens = await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @jobId", new { jobId }, ct);
        if (opens >= maxOpens)
        {
            await audit.WriteAsync("export.download_refused", "export_job", jobId, after: new { reason = "open_cap" }, ct: ct);
            return RetryLater(ctx, TimeSpan.FromHours(1));
        }

        Opened? opened;
        try
        {
            opened = await db.QuerySingleOrDefaultAsync<Opened>(
                "select storage_key, row_count from export_download_open(@tenantId, @jobId)", new { tenantId = session.TenantId, jobId }, ct);
        }
        catch (PostgresException ex) when (Refusal(ex) is not null)
        {
            await db.RollbackAndRestartAsync(ct);
            await audit.WriteAsync("export.download_refused", "export_job", jobId, after: new { reason = ex.MessageText }, ct: ct);
            return Refusal(ex)!;
        }

        // The open (and its audit row) is made durable BEFORE a byte is streamed: a commit that fails means there is no download.
        await db.CommitAndReleaseAsync(ct);

        var stream = store.OpenRead(session.TenantId, opened!.StorageKey);
        return stream is null
            ? NotFound()   // the row says complete but the object is gone: an operational fault, not something to describe to the caller
            : Results.File(stream, "text/csv", $"portico-export-{jobId}.csv");
    }
}
