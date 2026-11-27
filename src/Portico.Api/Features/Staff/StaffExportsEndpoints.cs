// The export API, REQUEST HALF (W5.1 rounds 1 and 2). The rules live in the database (export_request, export_download_open: role, tenant, window,
// prefix, abandoned jobs, one open export per tenant, and BOTH caps, atomically); this layer maps them to HTTP and adds what the database cannot see.
//
//   POST /api/staff/exports                 staff_admin, same-origin only. Body optional: JSON { scope: "full", format: "csv" }. A body that is present
//                                           must be application/json (else 415); only a truly empty body means the defaults; an unknown member is 400
//                                           unknown_field (named); another scope or format is 400. 202 { id, status, already_open } with Location and
//                                           Retry-After: 5. At most Exports:MaxRequestsPer24h (default 3) NEW exports per tenant per 24 h: the DATABASE
//                                           counts and refuses (export_rate_limited), this maps it to 429 retry_later with Retry-After from the oldest job.
//   GET  /api/staff/exports                 any staff. The latest five jobs of the tenant, so a console can resume after a reload.
//   GET  /api/staff/exports/{id}            any staff. Status columns plus expires_at; never a storage key, attempts, lease or opens. Unknown and another
//                                           tenant's: the same 404.
//   GET  /api/staff/exports/{id}/download   staff_admin, same-origin or a plain navigation (Sec-Fetch-Site same-origin or none), so a link on a page works
//                                           without JavaScript. The cross-site check runs BEFORE anything is counted. The DATABASE opens it (and counts the
//                                           open against Exports:MaxDownloadOpensPerJob, default 5: export_open_limit, 429 with NO Retry-After, "request a
//                                           new export"). Unknown, foreign and not complete: the same 404. Past the window: 410 export_expired. A prefetch
//                                           (Sec-Purpose: prefetch) is refused with the cross-site requests, before anything is counted.
//
// COMMIT ORDER AND THE MISSING FILE. The open (its count and its audit row) is made inside the request transaction. The store is opened BEFORE the
// commit: if the object is missing (reason object_missing) or cannot be read (an IOException or UnauthorizedAccessException: reason object_unreadable) the
// transaction is ROLLED BACK (so the open and its audit row are reversed: such a file is never counted as a download), `export.download_failed` is audited
// (at most one per job and reason per minute), and the answer is 503 temporarily_unavailable with Retry-After. Only when the file opens is the
// transaction COMMITTED, and only then does a byte stream: a commit that fails means there is no download.
//
// THE ONE-HOUR WINDOW lives in two places: export_download_open decides the 410, and StatusColumns computes expires_at. The test
// The_status_expiry_and_the_410_boundary_are_the_same_hour pins them together at the boundary (59 and 61 minutes).
//
// AUDIT OF REFUSALS. A database refusal is an exception, which aborts the transaction, so this layer restarts it and writes the audit row itself
// (export.request_refused / export.download_refused, with the reason), at most one per (staff, job, reason) per minute so a loop cannot flood the
// trail. export_busy (SQLSTATE 40001: the database asks the caller to retry) is a 503 with Retry-After, never a 500. A ROLE-DENIED request (a signed-in viewer or reviewer on an admin route) is audited the same way with the reason insufficient_role (gap 23). A
// caller who is not staff has no actor to name and is 401, not audited; a same-origin refusal is not audited here either (the check runs on the request alone).
//
// NOT IN THIS SLICE (recorded in PILOT-READINESS): a recent-MFA step-up before a download, and notifying the other admins of a tenant.
using System.Text.Json;
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

/// <summary>The two caps, clamped to a documented range. The effective values are logged at startup.</summary>
public static class ExportLimits
{
    public const int MaxRequestsPer24hCeiling = 20;
    public const int MaxOpensPerJobCeiling = 50;

    public static int RequestsPer24h(IConfiguration c) => Math.Clamp(c.GetValue("Exports:MaxRequestsPer24h", 3), 1, MaxRequestsPer24hCeiling);
    public static int OpensPerJob(IConfiguration c) => Math.Clamp(c.GetValue("Exports:MaxDownloadOpensPerJob", 5), 1, MaxOpensPerJobCeiling);
}

public sealed class StaffExportsEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapApiGroup("/api/staff/exports");
        // AuditRoleDenied runs BEFORE RequireStaff's own gate (filters run in the order they are added): a signed-in staff member below the minimum is audited, then refused.
        group.MapPost("", CreateAsync).AddEndpointFilter(AuditRoleDenied(StaffRole.Admin, "export.request_refused", withJob: false)).RequireStaff(StaffRole.Admin).RequireSameOrigin();
        group.MapGet("", ListAsync).RequireStaff(StaffRole.Viewer);
        group.MapGet("/{id}", GetAsync).RequireStaff(StaffRole.Viewer);
        group.MapGet("/{id}/download", DownloadAsync).AddEndpointFilter(AuditRoleDenied(StaffRole.Admin, "export.download_refused", withJob: true)).RequireStaff(StaffRole.Admin).RequireSameOrigin();
    }

    private sealed record Created(Guid JobId, string Status, bool AlreadyOpen);
    private sealed record StatusRow(Guid Id, string Scope, string Format, string Status, long? RowCount, DateTime CreatedAt, DateTime? CompletedAt, string? FailureCode, DateTime? ExpiresAt);
    private sealed record Opened(string StorageKey, long? RowCount);

    private const string StatusColumns = "id, scope, format, status, row_count, created_at, completed_at, failure_code, " +
                                         "case when status = 'complete' and completed_at is not null then completed_at + interval '1 hour' end as expires_at";   // the window of export_download_open

    private static IResult NotFound() => ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "No such export.");

    private static object Json(StatusRow r) => new
    {
        id = r.Id, scope = r.Scope, format = r.Format, status = r.Status, row_count = r.RowCount,
        created_at = r.CreatedAt, completed_at = r.CompletedAt, failure_code = r.FailureCode, expires_at = r.ExpiresAt,
    };

    /// <summary>Maps a refusal the export functions raise. Null when it is not one of theirs.</summary>
    internal static IResult? Refusal(HttpContext ctx, PostgresException ex) => ex.MessageText switch
    {
        "insufficient_role" => ApiErrors.Forbidden(),
        "not_authenticated" or "tenant_mismatch" => ApiErrors.Unauthenticated(),
        "export_unsupported" => ApiBody.Invalid("scope", "Only a full export in CSV is available."),
        "export_busy" => ApiErrors.TemporarilyUnavailable(ctx),
        "export_not_available" => NotFound(),
        "export_expired" => ApiErrors.Of(StatusCodes.Status410Gone, "export_expired", "This export is no longer available. Request a new one."),
        "export_rate_limited" => ApiErrors.RetryLater(ctx, TimeSpan.FromSeconds(long.TryParse(ex.Hint ?? ex.Detail, out var seconds) ? seconds : 3600),
                                                       "You have reached the limit of new exports for today. Try again later."),
        "export_open_limit" => ApiErrors.Of(StatusCodes.Status429TooManyRequests, "export_open_limit", "This export has been opened as many times as allowed. Request a new export."),
        _ => null,
    };

    /// <summary>Audits a refusal or a failure at most once per (staff, job, reason) per minute.</summary>
    private static async Task AuditRefusalAsync(RequestDb db, AuditWriter audit, SessionContext session, string action, Guid? jobId, string reason, CancellationToken ct)
    {
        var seen = await db.ExecuteScalarAsync<bool>(
            "select exists (select 1 from audit_event where action = @action and actor_id = @staff and entity_id is not distinct from @jobId " +
            "and (after->>'reason') = @reason and created_at > now() - interval '1 minute')",
            new { action, staff = session.StaffId, jobId, reason }, ct);
        if (!seen) await audit.WriteAsync(action, "export_job", jobId, after: new { reason }, ct: ct);
    }

    /// <summary>
    /// A role-denied request (a viewer or reviewer on an admin route) is audited like every other refusal here: the staff member's own id, the reason
    /// insufficient_role, the job when the route names one, and at most once per (staff, job, reason) per minute. A caller who is not staff has no actor
    /// to name and is not audited (401).
    /// </summary>
    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> AuditRoleDenied(StaffRole minimum, string action, bool withJob) =>
        async (context, next) =>
        {
            var http = context.HttpContext;
            var session = http.RequestServices.GetRequiredService<SessionContext>();
            if (session.IsStaff && session.StaffRole is { } role && role < minimum)
            {
                Guid? job = withJob && Guid.TryParse(http.GetRouteValue("id") as string, out var parsed) ? parsed : null;
                await AuditRefusalAsync(http.RequestServices.GetRequiredService<RequestDb>(), http.RequestServices.GetRequiredService<AuditWriter>(), session, action, job, "insufficient_role", http.RequestAborted);
                return ApiErrors.Forbidden();
            }
            return await next(context);
        };

    private static async Task<IResult> CreateAsync(
        HttpRequest request, HttpContext ctx, RequestDb db, SessionContext session, AuditWriter audit, IConfiguration config, CancellationToken ct)
    {
        string scope = "full", format = "csv";
        using var reader = new StreamReader(request.Body, System.Text.Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct);
        if (text.Trim().Length > 0)
        {
            if (!request.HasJsonContentType())
                return ApiErrors.Of(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "Send the request as application/json.");
            JsonDocument doc;
            try { doc = JsonDocument.Parse(text); }
            catch (JsonException) { return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_body", "The request body is not valid JSON."); }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_body", "The request body must be a JSON object.");
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    switch (property.Name)
                    {
                        case "scope" when property.Value.ValueKind == JsonValueKind.String: scope = property.Value.GetString()!; break;
                        case "format" when property.Value.ValueKind == JsonValueKind.String: format = property.Value.GetString()!; break;
                        case "scope" or "format": return ApiBody.Invalid(property.Name, "Must be a string.");
                        default:
                            return ApiErrors.UnknownField(property.Name);
                    }
                }
            }
        }

        try
        {
            var created = await db.QuerySingleOrDefaultAsync<Created>(
                "select job_id, status, already_open from export_request(@tenantId, @scope, @format, @cap)",
                new { tenantId = session.TenantId, scope, format, cap = ExportLimits.RequestsPer24h(config) }, ct);
            ctx.Response.Headers.Location = $"/api/staff/exports/{created!.JobId}";
            ctx.Response.Headers.RetryAfter = "5";   // how soon a poller should look at the status
            return Results.Json(new { id = created.JobId, status = created.Status, already_open = created.AlreadyOpen }, statusCode: StatusCodes.Status202Accepted);
        }
        catch (PostgresException ex) when (Refusal(ctx, ex) is not null)
        {
            await db.RollbackAndRestartAsync(ct);   // the refusal aborted the transaction (and with it anything the function wrote)
            await AuditRefusalAsync(db, audit, session, "export.request_refused", null, ex.MessageText, ct);
            return Refusal(ctx, ex)!;
        }
    }

    private static async Task<IResult> ListAsync(RequestDb db, CancellationToken ct)
    {
        var rows = await db.QueryAsync<StatusRow>($"select {StatusColumns} from export_job order by created_at desc, id desc limit 5", null, ct);
        return Results.Json(new { items = rows.Select(Json) });
    }

    private static async Task<IResult> GetAsync(string id, RequestDb db, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var jobId)) return NotFound();
        // No tenant filter and no storage_key/attempts/lease_until/opens: row-level security scopes the tenant, column privileges scope the columns.
        var row = await db.QuerySingleOrDefaultAsync<StatusRow>($"select {StatusColumns} from export_job where id = @jobId", new { jobId }, ct);
        return row is null ? NotFound() : Results.Json(Json(row));
    }

    private static async Task<IResult> DownloadAsync(
        string id, HttpContext ctx, RequestDb db, SessionContext session, AuditWriter audit, IExportStore store, IConfiguration config, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var jobId)) return NotFound();

        Opened? opened;
        try
        {
            opened = await db.QuerySingleOrDefaultAsync<Opened>(
                "select storage_key, row_count from export_download_open(@tenantId, @jobId, @cap)",
                new { tenantId = session.TenantId, jobId, cap = ExportLimits.OpensPerJob(config) }, ct);
        }
        catch (PostgresException ex) when (Refusal(ctx, ex) is not null)
        {
            await db.RollbackAndRestartAsync(ct);
            await AuditRefusalAsync(db, audit, session, "export.download_refused", jobId, ex.MessageText, ct);
            return Refusal(ctx, ex)!;
        }

        // The object is opened BEFORE the commit. Missing or unreadable: roll the open (and its audit row) back, audit the failure (throttled), answer 503
        // with Retry-After. Never counted.
        Stream? stream;
        var reason = "object_missing";
        try { stream = store.OpenRead(session.TenantId, opened!.StorageKey); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { stream = null; reason = "object_unreadable"; }
        if (stream is null)
        {
            await db.RollbackAndRestartAsync(ct);
            await AuditRefusalAsync(db, audit, session, "export.download_failed", jobId, reason, ct);
            return ApiErrors.TemporarilyUnavailable(ctx, "This export cannot be read right now. Try again in a moment.", 5);
        }

        try
        {
            await db.CommitAndReleaseAsync(ct);   // durable BEFORE a byte is streamed: a commit that fails means there is no download
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
        return Results.File(stream, "application/zip", $"portico-export-{jobId}.zip");   // ONE ZIP: businesses.csv, submissions.csv, manifest.csv (supervisor decision 8)
    }
}
