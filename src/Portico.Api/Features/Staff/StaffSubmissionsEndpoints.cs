// The staff review queue.
//
//   GET   /api/staff/submissions        min staff_viewer    keyset list, status/form filters
//   GET   /api/staff/submissions/{id}   min staff_viewer    one submission with its documents' metadata
//   PATCH /api/staff/submissions/{id}   min staff_reviewer  the decision: { status, note? }
//
// Like StaffBusinessesEndpoints there is no "where tenant_id = ..." anywhere: tenant scoping is row-level
// security on submission, driven by app.tenant_id from the verified session. A submission in another
// tenant is simply not there, so it reads as 404, byte-identical to an id that never existed.
//
// Audit, all on the request transaction (an audit failure fails the request and rolls everything back):
//   list     one submission.read row per record returned
//   detail   one submission.read row
//   decision one submission.decided row with before/after, plus the optional internal note
//
// reviewed_by and reviewed_at mean DECIDED: they are set only when the status becomes accepted or declined.
// in_review and needs_info are working states and leave them as they were (null on the way to a decision).
//
// Internal notes (ruling R5): a decision's note is shown in the history to EVERY staff role, a viewer included, for
// the demo. This is UNVERIFIED against the proposal's role matrix (owner ruling 7). If the matrix says notes are
// reviewer-only, the history query in GetAsync is the one place to filter.
//
// shortcut: xmin exposes cluster-wide xid and repeat wraparound; upgrade version column in later migration.
//
// Concurrency. submission has no version column and this slice has no migration, so the version is the
// row's xmin: it changes on every UPDATE of the row and on nothing else (row locks live in xmax). It is
// served as the ETag and required back as If-Match. The decision locks the row (FOR UPDATE) before it
// compares, so two simultaneous decisions on one version cannot both pass: the loser waits, re-reads
// the new xmin, and gets 412.
//
// Decisions are staff writes. They do not depend on any business-side write privilege.
//
// Adapted from KynexOne: no direct source. Pagination follows StaffBusinessesEndpoints.
using System.Text.Json;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

public sealed class StaffSubmissionsEndpoints : IEndpointModule
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
    public const int MaxNoteLength = 2000;
    public const int MaxAuditEntries = 100;
    private const int MaxBodyBytes = 16 * 1024;
    private const int MaxFormKeyLength = 100;

    /// <summary>The closed set of submission.status values (001_schema.sql check constraint).</summary>
    private static readonly HashSet<string> ListParameters = new(StringComparer.Ordinal) { "cursor", "limit", "status", "form" };

    public static readonly IReadOnlyList<string> Statuses = ["submitted", "in_review", "needs_info", "accepted", "declined"];

    /// <summary>
    /// The only legal moves. Anything not listed is 409 invalid_transition, including staying where you
    /// are. accepted and declined are terminal: a decision is not quietly reversed, and there is no
    /// reopen path in this slice.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Transitions =
        new Dictionary<string, IReadOnlySet<string>>
        {
            ["submitted"] = new HashSet<string> { "in_review", "needs_info", "accepted", "declined" },
            ["in_review"] = new HashSet<string> { "needs_info", "accepted", "declined" },
            ["needs_info"] = new HashSet<string> { "in_review", "accepted", "declined" },
            ["accepted"] = new HashSet<string>(),
            ["declined"] = new HashSet<string>(),
        };

    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapApiGroup("/api/staff/submissions");
        group.MapGet("", ListAsync).RequireStaff(StaffRole.Viewer);
        group.MapGet("/{id}", GetAsync).RequireStaff(StaffRole.Viewer);
        group.MapMethods("/{id}", ["PATCH"], DecideAsync).RequireStaff(StaffRole.Reviewer);
    }

    public sealed record SubmissionSummary(
        Guid Id, string? Reference, string Status, string? StatusLabel, string FormKey, string? FormTitle, int FormVersion,
        Guid? BusinessId, string? BusinessName, string? SubmitterEmail,
        DateTime SubmittedAt, DateTime? ReviewedAt);

    public sealed record Page(IReadOnlyList<SubmissionSummary> Items, string? NextCursor);

    private sealed record ListRow(
        Guid Id, string? Reference, string Status, string? StatusesJson, string FormKey, string? FormTitle, int FormVersion,
        Guid? BusinessId, string? BusinessName, string? SubmitterEmail, DateTime SubmittedAt, DateTime? ReviewedAt);

    public sealed record DocumentMetadata(
        Guid Id, [property: System.Text.Json.Serialization.JsonIgnore] string Filename, string ContentType, long ByteSize, string ScanStatus,
        DateTime UploadedAt, bool Downloadable, string DownloadName);

    public sealed record SubmissionDetail(
        Guid Id, string? Reference, string Status, string StatusLabel, string FormKey, string FormTitle, int FormVersion,
        IReadOnlyList<StatusLabel> FormStatuses,
        Guid? BusinessId, string? BusinessName, string? SubmitterEmail, Guid? AssignedTo,
        DateTime SubmittedAt, DateTime? ReviewedAt, Guid? ReviewedBy, string Version,
        JsonElement Data, IReadOnlyList<AnswerEntry> Answers, IReadOnlyList<DocumentMetadata> Documents,
        IReadOnlyList<string> AllowedDecisions, IReadOnlyList<AuditEntry> Audit);

    public sealed record AuditActor(string Type, string? Name);

    public sealed record AuditEntry(
        string Action, DateTime At, AuditActor Actor, string? FromStatus, string? ToStatus, string? Note);

    private sealed record AuditRow(
        string Action, DateTime At, string ActorType, string? ActorName, string? FromStatus, string? ToStatus, string? Note);

    public sealed record DecisionResult(Guid Id, string Status, Guid? ReviewedBy, DateTime? ReviewedAt, string Version, Guid? NoteId);

    private sealed record DetailRow(
        Guid Id, string? Reference, string Status, string FormKey, string FormTitle, int FormVersion,
        Guid? BusinessId, string? BusinessName, string? SubmitterEmail, Guid? AssignedTo,
        DateTime SubmittedAt, DateTime? ReviewedAt, Guid? ReviewedBy, string Version, string Data, string? FormSchema);

    private sealed record UpdatedRow(Guid? ReviewedBy, DateTime? ReviewedAt, string Version);

    private sealed record LockedRow(string Status, Guid? ReviewedBy, DateTime? ReviewedAt, string Version);

    // ---- GET /api/staff/submissions ------------------------------------------------------------

    private static async Task<IResult> ListAsync(
        HttpRequest request, RequestDb db, AuditWriter audit, CancellationToken ct)
    {
        // A typo such as ?statuss= must not silently widen an audited read.
        var unknownParameters = request.Query.Keys.Where(k => !ListParameters.Contains(k)).ToList();
        if (unknownParameters.Count > 0)
            return BadRequest("unknown_parameter", "The request has query parameters this list does not accept.",
                unknownParameters.ToDictionary(k => k, _ => "Not a parameter of this endpoint."));

        if (!TryLimit(request.Query["limit"], out var limit))
            return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_limit", "limit must be a whole number of at least 1.");

        Guid? afterId = null;
        DateTime? afterAt = null;
        var rawCursor = request.Query["cursor"].ToString();
        if (rawCursor.Length > 0)
        {
            if (!StaffBusinessesEndpoints.Cursor.TryDecode(rawCursor, out var decoded))
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_cursor", "cursor is not valid. Start again from the first page.");
            (afterAt, afterId) = (decoded.CreatedAt, decoded.Id);
        }

        string? status = null;
        if (request.Query.ContainsKey("status"))
        {
            status = request.Query["status"].ToString();
            if (!Statuses.Contains(status))
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_status",
                    $"status must be one of: {string.Join(", ", Statuses)}.");
        }

        string? form = null;
        if (request.Query.ContainsKey("form"))
        {
            form = request.Query["form"].ToString();
            // The closed set is the form keys this tenant has (RLS scopes form_definition to it). A key
            // that is not one of them is a bad request, not an empty result.
            var known = form.Length is > 0 and <= MaxFormKeyLength
                && await db.ExecuteScalarAsync<bool>("select exists (select 1 from form_definition where key = @form)", new { form }, ct);
            if (!known)
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_form", "form is not a form this organisation has.");
        }

        var fetched = (await db.QueryAsync<ListRow>("""
            select s.id, s.reference, s.status,
                   (f.schema->'statuses')::text as statuses_json,
                   f.key as form_key, f.title as form_title, s.form_version,
                   s.business_id, b.legal_name as business_name, s.submitter_email::text as submitter_email,
                   s.submitted_at, s.reviewed_at
            from submission s
            join form_definition f on f.id = s.form_definition_id
            left join business b on b.id = s.business_id
            where (@status::text is null or s.status = @status)
              and (@form::text is null or f.key = @form)
              and (@afterId::uuid is null or (s.submitted_at, s.id) < (@afterAt::timestamptz, @afterId::uuid))
            order by s.submitted_at desc, s.id desc
            limit @take
            """,
            new { status, form, afterAt, afterId, take = limit + 1 }, ct)).ToList();

        var hasMore = fetched.Count > limit;
        if (hasMore) fetched.RemoveAt(fetched.Count - 1);
        // A form that names no word for a status gets the plain default, so the console never shows a blank. The label is
        // decided in ONE place (FormStatuses), the same reader the detail and the forms list use: there is no SQL copy of it.
        var rows = fetched.Select(r => new SubmissionSummary(
            r.Id, r.Reference, r.Status, FormStatuses.LabelFromStatuses(r.StatusesJson, r.Status), r.FormKey, r.FormTitle, r.FormVersion,
            r.BusinessId, r.BusinessName, r.SubmitterEmail, r.SubmittedAt, r.ReviewedAt)).ToList();

        await audit.WriteManyAsync("submission.read", "submission", rows.Select(r => r.Id).ToList(), ct);

        var next = hasMore ? new StaffBusinessesEndpoints.Cursor(rows[^1].SubmittedAt, rows[^1].Id).Encode() : null;
        return Results.Ok(new Page(rows, next));
    }

    // ---- GET /api/staff/submissions/{id} -------------------------------------------------------

    private static async Task<IResult> GetAsync(
        string id, HttpContext http, RequestDb db, AuditWriter audit, SessionContext session, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var submissionId)) return NotFound();

        var row = await db.QuerySingleOrDefaultAsync<DetailRow>("""
            select s.id, s.reference, s.status, f.key as form_key, f.title as form_title, s.form_version,
                   s.business_id, b.legal_name as business_name, s.submitter_email::text as submitter_email,
                   s.assigned_to, s.submitted_at, s.reviewed_at, s.reviewed_by,
                   s.xmin::text as version, s.data::text as data, f.schema::text as form_schema
            from submission s
            join form_definition f on f.id = s.form_definition_id
            left join business b on b.id = s.business_id
            where s.id = @id
            """, new { id = submissionId }, ct);
        if (row is null) return NotFound();

        var documents = (await db.QueryAsync<DocumentMetadata>("""
            select id, filename, content_type, byte_size, scan_status, uploaded_at,
                   scan_status = 'clean' as downloadable, filename as download_name
            from submission_document
            where submission_id = @id
            order by uploaded_at, id
            """, new { id = submissionId }, ct))
            // The name a browser saves a file under is cleaned here, once, so no client ever uses the raw one.
            .Select(d => d with { DownloadName = StaffDocumentsEndpoints.SafeName(d.Filename) })
            .ToList();

        // The history is the creation and each decision. submission.read rows are left out on purpose: each
        // view would add itself to the list it is showing. staff_user is read under RLS, so a name is only
        // ever one from this tenant.
        var history = (await db.QueryAsync<AuditRow>("""
            select action, at, actor_type, actor_name, from_status, to_status, note
            from (
                select a.id, a.action, a.created_at as at, a.actor_type, u.display_name as actor_name,
                       a.before->>'status' as from_status, a.after->>'status' as to_status, n.body as note
                from audit_event a
                left join staff_user u on a.actor_type = 'staff' and u.id = a.actor_id
                left join submission_note n on n.id = nullif(a.after->>'note_id', '')::uuid
                where a.entity_type = 'submission' and a.entity_id = @id
                  and a.action in ('submission.created', 'submission.decided')
                order by a.created_at desc, a.id desc
                limit @cap
            ) recent
            order by at, id
            """, new { id = submissionId, cap = MaxAuditEntries }, ct))
            .Select(r => new AuditEntry(r.Action, r.At, new AuditActor(r.ActorType, r.ActorName), r.FromStatus, r.ToStatus, r.Note))
            .ToList();

        await audit.WriteAsync("submission.read", "submission", submissionId, ct: ct);

        http.Response.Headers.ETag = ETag(row.Version);
        using var data = JsonDocument.Parse(row.Data);
        var formStatuses = FormStatuses.For(row.FormSchema);
        return Results.Ok(new SubmissionDetail(
            row.Id, row.Reference, row.Status, formStatuses.First(x => x.Key == row.Status).Label, row.FormKey, row.FormTitle, row.FormVersion, formStatuses,
            row.BusinessId, row.BusinessName, row.SubmitterEmail, row.AssignedTo,
            row.SubmittedAt, row.ReviewedAt, row.ReviewedBy, row.Version,
            data.RootElement.Clone(), StaffAnswers.Build(row.FormSchema, row.Data), documents,
            AllowedDecisionsFor(session, row.Status), history));
    }

    /// <summary>
    /// What this staff member may move a submission in this status to. The single place the role rule and the
    /// transition table meet, so a client never needs a copy of either. Order is the order a reviewer works in.
    /// </summary>
    private static IReadOnlyList<string> AllowedDecisionsFor(SessionContext session, string status) =>
        session.StaffRole is { } role && role >= StaffRole.Reviewer && Transitions.TryGetValue(status, out var next)
            ? DecisionOrder.Where(next.Contains).ToList()
            : [];

    private static readonly string[] DecisionOrder = ["in_review", "needs_info", "accepted", "declined"];

    // ---- PATCH /api/staff/submissions/{id} -----------------------------------------------------

    private static async Task<IResult> DecideAsync(
        string id, HttpContext http, RequestDb db, AuditWriter audit, SessionContext session, CancellationToken ct)
    {
        // Everything that does not depend on whether the row exists comes first, so a cross-tenant id
        // and a missing id are indistinguishable.
        var parsed = await ParseDecisionAsync(http.Request, ct);
        if (parsed.Error is not null) return parsed.Error;
        var (newStatus, note) = (parsed.Status!, parsed.Note);

        if (!Guid.TryParse(id, out var submissionId)) return NotFound();

        if (!http.Request.Headers.TryGetValue("If-Match", out var ifMatch) || ifMatch.Count == 0)
            return ApiErrors.Of(StatusCodes.Status428PreconditionRequired, "precondition_required",
                "Send the version you read in If-Match. Reload the submission and try again.");
        if (!TryParseVersion(ifMatch.ToString(), out var expectedVersion))
            return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_if_match", "If-Match is not a version this API issued.");

        var actor = session.StaffId ?? throw new InvalidOperationException("A staff decision has no staff actor.");

        // FOR UPDATE: the check below and the write that follows cannot be interleaved with another decision.
        var current = await db.QuerySingleOrDefaultAsync<LockedRow>("""
            select status, reviewed_by, reviewed_at, xmin::text as version
            from submission where id = @id for update
            """, new { id = submissionId }, ct);
        if (current is null) return NotFound();

        if (current.Version != expectedVersion)
            return ApiErrors.Of(StatusCodes.Status412PreconditionFailed, "precondition_failed",
                "Someone else changed this submission. Reload it and decide again.");

        if (!Transitions[current.Status].Contains(newStatus))
            return ApiErrors.Of(StatusCodes.Status409Conflict, "invalid_transition",
                $"A submission that is {current.Status} cannot become {newStatus}.");

        var updated = await db.QuerySingleOrDefaultAsync<UpdatedRow>("""
            update submission set status = @status,
                   reviewed_by = case when @status in ('accepted', 'declined') then @actor else reviewed_by end,
                   reviewed_at = case when @status in ('accepted', 'declined') then now() else reviewed_at end
            where id = @id
            returning reviewed_by, reviewed_at, xmin::text as version
            """, new { id = submissionId, status = newStatus, actor }, ct)
            ?? throw new InvalidOperationException("The locked submission vanished before its decision was written.");

        Guid? noteId = null;
        if (note is not null)
            noteId = await db.ExecuteScalarAsync<Guid>("""
                insert into submission_note (tenant_id, submission_id, author_id, body, visibility)
                values (app_tenant(), @id, @actor, @body, 'internal')
                returning id
                """, new { id = submissionId, actor, body = note }, ct);

        await audit.WriteAsync("submission.decided", "submission", submissionId,
            before: new Dictionary<string, object?>
            {
                ["status"] = current.Status,
                ["reviewed_by"] = current.ReviewedBy,
                ["reviewed_at"] = current.ReviewedAt,
            },
            after: new Dictionary<string, object?>
            {
                ["status"] = newStatus,
                ["reviewed_by"] = updated.ReviewedBy,
                ["reviewed_at"] = updated.ReviewedAt,
                ["note_id"] = noteId,
            }, ct: ct);

        http.Response.Headers.ETag = ETag(updated.Version);
        return Results.Ok(new DecisionResult(submissionId, newStatus, updated.ReviewedBy, updated.ReviewedAt, updated.Version, noteId));
    }

    private readonly record struct Decision(string? Status, string? Note, IResult? Error);

    /// <summary>
    /// The body is exactly { status, note? }. Unknown or duplicate members are refused, never ignored:
    /// a client that sends assigned_to or reviewed_by must hear that it does nothing here.
    /// </summary>
    private static async Task<Decision> ParseDecisionAsync(HttpRequest request, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes) return Bad("invalid_body", "The request body is too large.");
                buffer.Write(chunk, 0, read);
            }
            doc = JsonDocument.Parse(buffer.ToArray());
        }
        catch (JsonException)
        {
            return Bad("invalid_body", "The request body must be a JSON object.");
        }

        using (doc)
        {
            try
            {
                return Interpret(doc);
            }
            catch (InvalidOperationException)
            {
                // JsonElement.GetString / property names throw on text that is not valid Unicode,
                // e.g. a lone surrogate escape. That is a bad body, not a server fault.
                return Bad("invalid_body", "The request body is not valid JSON text.");
            }
        }
    }

    private static Decision Interpret(JsonDocument doc)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return Bad("invalid_body", "The request body must be a JSON object.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new Dictionary<string, string>();
        JsonElement? status = null, note = null;
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return Bad("invalid_body", $"\"{property.Name}\" appears more than once.");
            switch (property.Name)
            {
                case "status": status = property.Value; break;
                case "note": note = property.Value; break;
                default: unknown[property.Name] = "Not a field of a decision."; break;
            }
        }
        if (unknown.Count > 0) return Bad("unknown_field", "The request has fields a decision does not accept.", unknown);

        if (status is not { ValueKind: JsonValueKind.String } s || !Statuses.Contains(s.GetString()!))
            return Bad("validation_failed", "The request is not valid.",
                new Dictionary<string, string> { ["status"] = $"Required. One of: {string.Join(", ", Statuses)}." });

        string? noteText = null;
        if (note is { } n && n.ValueKind != JsonValueKind.Null)
        {
            noteText = n.ValueKind == JsonValueKind.String ? n.GetString()!.Trim() : null;
            // NUL cannot be stored in a Postgres text column; refuse it here rather than fail the insert.
            if (noteText is null || noteText.Length == 0 || noteText.Length > MaxNoteLength || noteText.Contains('\0'))
                return Bad("validation_failed", "The request is not valid.",
                    new Dictionary<string, string> { ["note"] = $"Text of 1 to {MaxNoteLength} characters, without NUL." });
        }

        return new Decision(s.GetString(), noteText, null);
    }

    private static Decision Bad(string code, string message, IDictionary<string, string>? fields = null) =>
        new(null, null, BadRequest(code, message, fields));

    private static IResult BadRequest(string code, string message, IDictionary<string, string>? fields = null) =>
        Results.Json(
            new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail(code, message, fields)),
            statusCode: StatusCodes.Status400BadRequest);

    // ---- shared --------------------------------------------------------------------------------

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "There is no such submission.");

    private static string ETag(string version) => $"\"{version}\"";

    /// <summary>A strong or weak entity tag whose value is the unsigned integer this API issued.</summary>
    private static bool TryParseVersion(string header, out string version)
    {
        version = "";
        var value = header.Trim();
        if (value.StartsWith("W/", StringComparison.Ordinal)) value = value[2..];
        if (value.Length < 3 || value[0] != '"' || value[^1] != '"') return false;
        var inner = value[1..^1];
        if (!uint.TryParse(inner, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)) return false;
        version = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>Absent -> default. Non-integer or below 1 -> invalid. Above the cap -> the cap.</summary>
    private static bool TryLimit(string? raw, out int limit)
    {
        limit = DefaultLimit;
        if (string.IsNullOrEmpty(raw)) return true;
        if (!int.TryParse(raw, out var parsed) || parsed < 1) return false;
        limit = Math.Min(parsed, MaxLimit);
        return true;
    }
}
