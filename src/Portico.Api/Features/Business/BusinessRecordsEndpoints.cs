// The business portal's own record and submissions (docs/reviews/W3-contract.md, flow 2).
//
//   GET   /api/business/records/{id}   the record: { id, legal_name, status, updated_at, fields[], version } + ETag
//   PATCH /api/business/records/{id}   nine allow-listed fields, If-Match required, one business.updated audit row
//   GET   /api/business/submissions    the account's own submissions, newest first, keyset paged
//
// Whose record is it? Row-level security says so, not this file: business_access lets a business actor see and
// change only the rows whose account_id is its own, in its own tenant, so there is no "where account_id = ..."
// below. A record that is someone else's, in another tenant, or does not exist is the same 404. The database test
// in BusinessRecordsTests proves that with a raw UPDATE as the application role, so it is the policy under test and
// not this endpoint's good manners.
//
// What may be changed is the allow-list below and nothing else. contact_email is deliberately NOT on it: changing
// it burns the open claim tokens (a trigger from migration 010) and the address is what a claim is bound to, so an
// email change needs its own verified flow, in a later slice. Any other key (status, source, account_id, tenant_id,
// legal_name, naics, business_type, contact_email, a typo) is 400 unknown_field and the whole request is refused:
// a client that sends one must hear that it does nothing here, and the allowed keys beside it are not applied.
//
// Concurrency is the staff queue's: the version is the row's xmin (a shortcut, see the note in
// StaffSubmissionsEndpoints: xmin is cluster-wide and can wrap; a version column is the later fix), served as the
// ETag and required back as If-Match. The change locks the row (FOR UPDATE) before it compares.
//
// The audit row is written on the request transaction, so if it cannot be written nothing is saved.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Features.Staff;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Business;

public sealed class BusinessRecordsEndpoints : IEndpointModule
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
    private const int MaxBodyBytes = 16 * 1024;

    private static readonly HashSet<string> ListParameters = new(StringComparer.Ordinal) { "cursor", "limit" };

    /// <summary>The columns of `business` a business may change, and the longest value each may hold.</summary>
    public static readonly IReadOnlyDictionary<string, int> Editable = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["dba"] = 200,
        ["contact_name"] = 200,
        ["contact_phone"] = 40,
        ["website"] = 300,
        ["address_line1"] = 200,
        ["address_line2"] = 200,
        ["city"] = 100,
        ["state"] = 50,
        ["postal_code"] = 20,
    };

    /// <summary>The fields a record shows, in the order it shows them, with the words used where the tenant's form names none.</summary>
    private static readonly (string Key, string DefaultLabel)[] Shown =
    [
        ("legal_name", "Legal business name"),
        ("dba", "Doing business as"),
        ("contact_name", "Contact name"),
        ("contact_email", "Contact email"),
        ("contact_phone", "Contact phone"),
        ("website", "Website"),
        ("address_line1", "Street address"),
        ("address_line2", "Suite or unit"),
        ("city", "City"),
        ("state", "State"),
        ("postal_code", "ZIP code"),
    ];

    private static readonly Regex Phone = new(@"^\+?[0-9()\-.\s]{6,30}(\s?(x|ext\.?)\s?[0-9]{1,6})?$", RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    public void Map(IEndpointRouteBuilder app)
    {
        var records = app.MapApiGroup("/api/business/records");
        records.MapGet("/{id}", GetAsync).RequireBusiness();
        records.MapMethods("/{id}", ["PATCH"], PatchAsync).RequireBusiness();
        app.MapApiGroup("/api/business/submissions").MapGet("", ListSubmissionsAsync).RequireBusiness();
    }

    public sealed record RecordField(string Key, string Label, string? Value, bool Editable);

    public sealed record BusinessRecord(
        Guid Id, string LegalName, string Status, DateTime UpdatedAt, string Version, IReadOnlyList<RecordField> Fields);

    public sealed record SubmissionItem(Guid Id, string? Reference, string Status, string FormKey, DateTime SubmittedAt, DateTime? DecidedAt);

    public sealed record SubmissionPage(IReadOnlyList<SubmissionItem> Items, string? NextCursor);

    internal sealed record BusinessRow(
        Guid Id, string LegalName, string Status, DateTime UpdatedAt, string Version,
        string? Dba, string? ContactName, string? ContactEmail, string? ContactPhone, string? Website,
        string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode);

    private const string Columns = """
        id, legal_name, status, updated_at, xmin::text as version,
        dba, contact_name, contact_email::text as contact_email, contact_phone, website,
        address_line1, address_line2, city, state, postal_code
        """;

    // ---- GET /api/business/records/{id} --------------------------------------------------------------------

    private static async Task<IResult> GetAsync(string id, HttpContext http, RequestDb db, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFound();
        var row = await db.QuerySingleOrDefaultAsync<BusinessRow>($"select {Columns} from business where id = @businessId", new { businessId }, ct);
        if (row is null) return NotFound();

        http.Response.Headers.ETag = ETag(row.Version);
        return Results.Ok(await ToRecordAsync(row, db, ct));
    }

    // ---- PATCH /api/business/records/{id} ------------------------------------------------------------------

    private static async Task<IResult> PatchAsync(
        string id, HttpContext http, RequestDb db, AuditWriter audit, SessionContext session, CancellationToken ct)
    {
        // Everything that does not depend on whether the row exists comes first, so a record that is someone else's
        // and a record that is not there are indistinguishable.
        var parsed = await ParseAsync(http.Request, ct);
        if (parsed.Error is not null) return parsed.Error;
        var changes = parsed.Values!;

        if (!Guid.TryParse(id, out var businessId)) return NotFound();

        var accountId = session.AccountId ?? throw new InvalidOperationException("A business change has no business account.");
        string? expected = null;
        var malformed = false;
        if (http.Request.Headers.TryGetValue("If-Match", out var ifMatch) && ifMatch.Count > 0)
            malformed = !TryParseVersion(ifMatch.ToString(), out expected);

        var result = await ChangeAsync(db, audit, accountId, businessId, expected, malformed, changes, ct);
        switch (result.Kind)
        {
            case ChangeKind.NotFound: return NotFound();
            case ChangeKind.PreconditionRequired:
                return ApiErrors.Of(StatusCodes.Status428PreconditionRequired, "precondition_required",
                    "Send the version you read in If-Match. Reload your record and try again.");
            case ChangeKind.MalformedVersion:
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_if_match", "If-Match is not a version this API issued.");
            case ChangeKind.Stale:
                return ApiErrors.Of(StatusCodes.Status412PreconditionFailed, "precondition_failed",
                    "Your record changed since you opened it. Reload it and make your change again.");
            default:
                http.Response.Headers.ETag = ETag(result.Record!.Version);
                return Results.Ok(result.Record);
        }
    }

    // ---- the change itself: one implementation, for the JSON endpoint above and the record PAGE ---------------------------------

    internal enum ChangeKind { NotFound, PreconditionRequired, MalformedVersion, Stale, Unchanged, Changed }

    /// <summary>The outcome of a change. <c>Record</c> is the record as it NOW stands (for Stale, as it stands now, not as the caller saw it).</summary>
    internal sealed record ChangeResult(ChangeKind Kind, BusinessRecord? Record);

    /// <summary>The owned record as it stands, or null when it is not this account's, not in this tenant, or not there (one answer).</summary>
    internal static async Task<BusinessRecord?> LoadAsync(RequestDb db, Guid businessId, CancellationToken ct)
    {
        var row = await db.QuerySingleOrDefaultAsync<BusinessRow>($"select {Columns} from business where id = @businessId", new { businessId }, ct);
        return row is null ? null : await ToRecordAsync(row, db, ct);
    }

    /// <summary>
    /// Applies <paramref name="changes"/> (already parsed and validated: only allow-listed keys, null for cleared) to one record.
    /// The row is looked up FIRST, so a record that is not the account's is NotFound whatever else is wrong with the request; then the
    /// version is checked, and the row is locked FOR UPDATE so two changes on one version cannot both win. It writes one
    /// business.updated audit row, as the business actor, in the caller's transaction: if that fails, nothing is saved.
    /// </summary>
    internal static async Task<ChangeResult> ChangeAsync(
        RequestDb db, AuditWriter audit, Guid accountId, Guid businessId, string? expectedVersion, bool malformedVersion,
        IReadOnlyDictionary<string, string?> changes, CancellationToken ct)
    {
        var current = await db.QuerySingleOrDefaultAsync<BusinessRow>($"select {Columns} from business where id = @businessId for update", new { businessId }, ct);
        if (current is null) return new ChangeResult(ChangeKind.NotFound, null);
        if (malformedVersion) return new ChangeResult(ChangeKind.MalformedVersion, null);
        if (expectedVersion is null) return new ChangeResult(ChangeKind.PreconditionRequired, null);
        if (current.Version != expectedVersion) return new ChangeResult(ChangeKind.Stale, await ToRecordAsync(current, db, ct));

        var before = new Dictionary<string, object?>();
        var after = new Dictionary<string, object?>();
        foreach (var (key, value) in changes)
        {
            var old = ValueOf(current, key);
            if (string.Equals(old, value, StringComparison.Ordinal)) continue;
            before[key] = old;
            after[key] = value;
        }
        // Nothing to change: not a write, so no new version and no audit row.
        if (after.Count == 0) return new ChangeResult(ChangeKind.Unchanged, await ToRecordAsync(current, db, ct));

        // The column names come from the Editable dictionary, never from a request.
        var parameters = new DynamicParameters();
        parameters.Add("businessId", businessId);
        var sets = new List<string>();
        var n = 0;
        foreach (var (key, value) in after)
        {
            if (!Editable.ContainsKey(key)) throw new InvalidOperationException($"{key} is not an editable business column.");
            sets.Add($"{key} = @p{n}");
            parameters.Add($"p{n}", value);
            n++;
        }
        var updated = await db.QuerySingleOrDefaultAsync<BusinessRow>(
            $"update business set {string.Join(", ", sets)} where id = @businessId returning {Columns}", parameters, ct)
            ?? throw new InvalidOperationException("The locked business vanished before its change was written.");

        await audit.WriteAsync("business.updated", "business", businessId, before: before, after: after, actor: AuditWriter.Actor.Business(accountId), ct: ct);
        return new ChangeResult(ChangeKind.Changed, await ToRecordAsync(updated, db, ct));
    }

    private readonly record struct Parsed(Dictionary<string, string?>? Values, IResult? Error);

    private static async Task<Parsed> ParseAsync(HttpRequest request, CancellationToken ct)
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
                // Text that is not valid Unicode (a lone surrogate escape) is a bad body, not a server fault.
                return Bad("invalid_body", "The request body is not valid JSON text.");
            }
        }
    }

    private static Parsed Interpret(JsonDocument doc)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return Bad("invalid_body", "The request body must be a JSON object.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new Dictionary<string, string>();
        var raw = new Dictionary<string, JsonElement>();
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return Bad("invalid_body", $"\"{property.Name}\" appears more than once.");
            if (Editable.ContainsKey(property.Name)) raw[property.Name] = property.Value;
            else unknown[property.Name] = "You can't change this here.";
        }
        if (unknown.Count > 0)
            return Bad("unknown_field", $"The request names fields you can't change here: {string.Join(", ", unknown.Keys)}. Nothing was changed.", unknown);
        if (raw.Count == 0)
            return Bad("validation_failed", "Send at least one field to change.");

        var values = new Dictionary<string, string?>();
        var problems = new Dictionary<string, string>();
        foreach (var (key, element) in raw)
        {
            if (element.ValueKind != JsonValueKind.String) { problems[key] = "Send text. Send an empty string to clear it."; continue; }
            var text = element.GetString()!.Trim();
            var problem = Validate(key, text);
            if (problem is not null) { problems[key] = problem; continue; }
            values[key] = text.Length == 0 ? null : text;   // an empty string clears an optional field
        }
        if (problems.Count > 0) return Bad("validation_failed", "Some of what you entered isn't valid. Nothing was changed.", problems);
        return new Parsed(values, null);
    }

    /// <summary>The words for what is wrong with a value, or null when it is fine. Empty is always fine: it clears.</summary>
    internal static string? Validate(string key, string text)
    {
        if (text.Length == 0) return null;
        if (text.Length > Editable[key]) return $"Use at most {Editable[key]} characters.";
        if (text.Any(char.IsControl)) return "Use plain text, on one line.";
        return key switch
        {
            "website" => IsWebAddress(text) ? null : "Enter a web address that starts with http:// or https://.",
            "contact_phone" => IsPhone(text) ? null : "Enter a phone number, for example (555) 010-0100.",
            _ => null,
        };
    }

    private static bool IsWebAddress(string text) =>
        !text.Any(char.IsWhiteSpace)
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && uri.Host.Length > 0;

    private static bool IsPhone(string text)
    {
        try { return Phone.IsMatch(text) && text.Count(char.IsDigit) >= 7; }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static Parsed Bad(string code, string message, IDictionary<string, string>? fields = null) =>
        new(null, Results.Json(new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail(code, message, fields)), statusCode: StatusCodes.Status400BadRequest));

    // ---- GET /api/business/submissions ---------------------------------------------------------------------

    private static async Task<IResult> ListSubmissionsAsync(HttpRequest request, RequestDb db, CancellationToken ct)
    {
        var unknownParameters = request.Query.Keys.Where(k => !ListParameters.Contains(k)).ToList();
        if (unknownParameters.Count > 0)
            return Results.Json(new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail("unknown_parameter",
                "The request has query parameters this list does not accept.", unknownParameters.ToDictionary(k => k, _ => "Not a parameter of this endpoint."))),
                statusCode: StatusCodes.Status400BadRequest);

        var limit = DefaultLimit;
        var rawLimit = request.Query["limit"].ToString();
        if (rawLimit.Length > 0)
        {
            if (!int.TryParse(rawLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_limit", "limit must be a whole number of at least 1.");
            limit = Math.Min(parsed, MaxLimit);
        }

        Guid? afterId = null;
        DateTime? afterAt = null;
        var rawCursor = request.Query["cursor"].ToString();
        if (rawCursor.Length > 0)
        {
            if (!StaffBusinessesEndpoints.Cursor.TryDecode(rawCursor, out var decoded))
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_cursor", "cursor is not valid. Start again from the first page.");
            (afterAt, afterId) = (decoded.CreatedAt, decoded.Id);
        }

        // No account filter: row-level security on submission lets a business actor read only the submissions of the
        // businesses it owns. Only the columns a business may see are selected: no notes, no staff, no submitter.
        var rows = (await db.QueryAsync<SubmissionItem>("""
            select s.id, s.reference, s.status, f.key as form_key, s.submitted_at, s.reviewed_at as decided_at
            from submission s
            join form_definition f on f.id = s.form_definition_id
            where (@afterId::uuid is null or (s.submitted_at, s.id) < (@afterAt::timestamptz, @afterId::uuid))
            order by s.submitted_at desc, s.id desc
            limit @take
            """, new { afterAt, afterId, take = limit + 1 }, ct)).ToList();

        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var next = hasMore ? new StaffBusinessesEndpoints.Cursor(rows[^1].SubmittedAt, rows[^1].Id).Encode() : null;
        return Results.Ok(new SubmissionPage(rows, next));
    }

    // ---- the applications, for the pages: in the form's own words --------------------------------------------------------------

    /// <summary>One application as the pages show it: the status in THIS organisation's words for that form (FormStatuses), the form's title.</summary>
    public sealed record AppItem(Guid Id, string? Reference, string Status, string StatusLabel, string FormKey, string FormTitle, DateTime SubmittedAt, DateTime? DecidedAt);

    private sealed record AppRow(Guid Id, string? Reference, string Status, string FormKey, string? FormTitle, string? StatusesJson, DateTime SubmittedAt, DateTime? DecidedAt);

    /// <summary>
    /// The account's own applications, newest first, keyset paged. Row-level security confines it to the signed-in account's businesses; the
    /// query selects only what a business may see (no notes, no staff, no submitter). Returns the items and the cursor of the next page.
    /// </summary>
    internal static async Task<(IReadOnlyList<AppItem> Items, string? NextCursor)> ListWithWordsAsync(
        RequestDb db, int limit, DateTime? afterAt, Guid? afterId, CancellationToken ct)
    {
        var rows = (await db.QueryAsync<AppRow>("""
            select s.id, s.reference, s.status, f.key as form_key, f.title as form_title, (f.schema->'statuses')::text as statuses_json,
                   s.submitted_at, s.reviewed_at as decided_at
            from submission s
            join form_definition f on f.id = s.form_definition_id
            where (@afterId::uuid is null or (s.submitted_at, s.id) < (@afterAt::timestamptz, @afterId::uuid))
            order by s.submitted_at desc, s.id desc
            limit @take
            """, new { afterAt, afterId, take = limit + 1 }, ct)).ToList();
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        var items = rows.Select(r => new AppItem(
            r.Id, r.Reference, r.Status, FormStatuses.LabelFromStatuses(r.StatusesJson, r.Status), r.FormKey, r.FormTitle ?? r.FormKey,
            r.SubmittedAt, r.DecidedAt)).ToList();
        return (items, hasMore ? new StaffBusinessesEndpoints.Cursor(rows[^1].SubmittedAt, rows[^1].Id).Encode() : null);
    }

    // ---- shared --------------------------------------------------------------------------------------------

    private static async Task<BusinessRecord> ToRecordAsync(BusinessRow row, RequestDb db, CancellationToken ct)
    {
        var labels = await LabelsAsync(db, ct);
        var fields = Shown.Select(s => new RecordField(
            s.Key, labels.TryGetValue(s.Key, out var label) ? label : s.DefaultLabel, ValueOf(row, s.Key), Editable.ContainsKey(s.Key))).ToList();
        return new BusinessRecord(row.Id, row.LegalName, row.Status, row.UpdatedAt, row.Version, fields);
    }

    internal static string? ValueOf(BusinessRow row, string key) => key switch
    {
        "legal_name" => row.LegalName,
        "dba" => row.Dba,
        "contact_name" => row.ContactName,
        "contact_email" => row.ContactEmail,
        "contact_phone" => row.ContactPhone,
        "website" => row.Website,
        "address_line1" => row.AddressLine1,
        "address_line2" => row.AddressLine2,
        "city" => row.City,
        "state" => row.State,
        "postal_code" => row.PostalCode,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Not a field of a business record."),
    };

    /// <summary>
    /// The words the tenant's active forms use for business columns: every field with a maps_to of "business.&lt;column&gt;"
    /// and a label. Forms are read in key order and the first label for a column wins, so the answer is the same on
    /// every request. A schema that is not what it should be gives no labels (the defaults apply); it never throws.
    /// </summary>
    private static async Task<Dictionary<string, string>> LabelsAsync(RequestDb db, CancellationToken ct)
    {
        var schemas = await db.QueryAsync<string>("select schema::text from form_definition where is_active order by key", null, ct);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var schema in schemas)
        {
            try
            {
                using var doc = JsonDocument.Parse(schema);
                Collect(doc.RootElement, labels);
            }
            catch (JsonException) { /* a malformed schema names nothing */ }
        }
        return labels;
    }

    private static void Collect(JsonElement element, Dictionary<string, string> labels)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("maps_to", out var mapsTo) && mapsTo.ValueKind == JsonValueKind.String
                    && mapsTo.GetString() is { } target && target.StartsWith("business.", StringComparison.Ordinal)
                    && element.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String
                    && label.GetString() is { Length: > 0 } words)
                    labels.TryAdd(target["business.".Length..], words);
                foreach (var property in element.EnumerateObject()) Collect(property.Value, labels);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Collect(item, labels);
                break;
        }
    }

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "There is no such record.");

    private static string ETag(string version) => $"\"{version}\"";

    /// <summary>A strong or weak entity tag whose value is the unsigned integer this API issued.</summary>
    internal static bool TryParseVersion(string header, out string version)
    {
        version = "";
        var value = header.Trim();
        if (value.StartsWith("W/", StringComparison.Ordinal)) value = value[2..];
        if (value.Length < 3 || value[0] != '"' || value[^1] != '"') return false;
        if (!uint.TryParse(value[1..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return false;
        version = number.ToString(CultureInfo.InvariantCulture);
        return true;
    }
}
