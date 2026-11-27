// The public JSON surface in api/openapi.yaml:
//   GET  /api/public/forms/{key}   the active form, for clients that render it themselves
//   POST /api/public/submissions   the same validator and the same public_submit as the page
//
// Both ride the API session-context middleware (anonymous actor unless a staff cookie is present,
// which grants nothing here) and the unit-of-work filter of MapApiGroup. Rate limiting (5/hour and
// 20/day per IP in the contract) is NOT here; the review assigns it to W1.1b.
//
// NOT here either: binding an Idempotency-Key to its payload so a reused key with different content
// gives 409 idempotency_conflict (review item 12). public_submit returns the existing row for a key
// and the anonymous role cannot read submission, so there is nowhere app-side to keep or compare a
// payload hash. That needs a migration, which this slice may not write; see the W2.1 report.
using System.Net.Mime;
using System.Text.Json;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Features.Public;

public sealed class PublicFormsEndpoints : IEndpointModule
{
    private const int MaxBodyBytes = 256 * 1024;

    public void Map(IEndpointRouteBuilder app)
    {
        var api = app.MapApiGroup("/api/public");

        api.MapGet("/forms/{key}", async (string key, PublicFormService forms, HttpContext http) =>
        {
            // The tenant comes from the Host header, so a shared cache keyed on the URL alone could serve one
            // city's form to another. Never cacheable.
            http.Response.Headers.CacheControl = "no-store";
            var lookup = await forms.GetActiveAsync(key, http.RequestAborted);
            return lookup.Status switch
            {
                FormLookupStatus.Found => Results.Json(new
                {
                    key = lookup.Form!.Key,
                    version = lookup.Form.Version,
                    title = lookup.Form.Title,
                    schema = PublicFormProjection.Build(lookup.Form.Schema),
                }),
                FormLookupStatus.Unavailable => ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "form_unavailable", "This form is temporarily unavailable."),
                _ => ApiErrors.Of(StatusCodes.Status404NotFound, "form_not_found", "No active form with that key."),
            };
        });

        api.MapPost("/submissions", async (HttpContext http, PublicFormService forms) =>
        {
            var ct = http.RequestAborted;

            if (!IsJson(http.Request.ContentType))
                return ApiErrors.Of(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type", "Send the submission as application/json.");

            var idem = http.Request.Headers["Idempotency-Key"].ToString();
            if (idem.Length == 0) idem = PublicFormService.NewIdempotencyKey();   // no header: no dedupe, still a valid key
            else if (!PublicFormService.IsClientKeyShape(idem))
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_idempotency_key",
                    "Idempotency-Key must be 22 to 200 letters, digits, '-', '_', '.' or ':'.");

            var body = await ReadBoundedAsync(http.Request, ct);
            if (body is null) return ApiErrors.Of(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The request body is too large.");

            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException) { return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_json", "The request body is not valid JSON."); }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("form", out var formEl) || formEl.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object)
                    return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_request", "Expected { form, version, data }.");

                string formKey;
                try { formKey = formEl.GetString()!; }
                catch (InvalidOperationException) { return Malformed(); }

                var lookup = await forms.GetActiveAsync(formKey, ct);
                if (lookup.Status == FormLookupStatus.NotFound)
                    return ApiErrors.Of(StatusCodes.Status404NotFound, "form_not_found", "No active form with that key.");
                if (lookup.Status == FormLookupStatus.Unavailable)
                    return ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "form_unavailable", "This form is temporarily unavailable.");
                var form = lookup.Form!;

                if (root.TryGetProperty("version", out var versionEl)
                    && !(versionEl.ValueKind == JsonValueKind.Number && versionEl.TryGetInt32(out var v) && v == form.Version))
                    return ApiErrors.Of(StatusCodes.Status409Conflict, "form_version_changed", "The form has changed. Fetch it again.");

                var read = SubmissionJson.Read(dataEl);
                if (read.Malformed) return Malformed();

                // JSON cannot carry files. A form that REQUIRES one is refused, so this endpoint is never a way
                // around the file checks the web form applies.
                var needsFiles = form.Schema.Fields.Where(f => f.IsFile && f.Required)
                    .Select(f => new FieldError(f.Key, $"{f.Label} must be attached through the web form, not as JSON.")).ToList();
                if (needsFiles.Count > 0)
                    return Results.Json(
                        new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail("validation_failed", "The submission was not accepted.",
                            needsFiles.ToDictionary(e => e.FieldKey!, e => e.Message))),
                        statusCode: StatusCodes.Status400BadRequest);

                var outcome = FormValidator.Validate(form.Schema, read.Pairs);
                // One cap over EVERYTHING the client is told: values of the wrong shape and validation errors together.
                var errors = FormValidator.Cap(read.Invalid.Concat(outcome.AllErrors).ToList());
                if (errors.Count > 0)
                {
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var e in errors)
                    {
                        // An unknown field is reported under its own (clipped) name so the caller sees what was refused.
                        var name = e.FieldKey ?? UnknownName(e.Message);
                        fields.TryAdd(name, e.Message);
                    }
                    return Results.Json(
                        new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail("validation_failed", "The submission was not accepted.", fields)),
                        statusCode: StatusCodes.Status400BadRequest);
                }

                try
                {
                    var result = await forms.SubmitAsync(form, outcome.Data, idem, PublicFormService.ClientIp(http.Connection.RemoteIpAddress), ct);
                    return Results.Json(new { reference = result.Reference }, statusCode: StatusCodes.Status201Created);
                }
                catch (IdempotencyConflictException)
                {
                    // The reference of the earlier submission is NOT in this answer: it goes only to an identical replay.
                    return ApiErrors.Of(StatusCodes.Status409Conflict, "idempotency_conflict",
                        "This Idempotency-Key was already used for a different submission. Use a new key for new answers.");
                }
                catch (FormVersionChangedException)
                {
                    return ApiErrors.Of(StatusCodes.Status409Conflict, "form_version_changed", "The form has changed. Fetch it again.");
                }
            }
        });
    }

    private static IResult Malformed() =>
        ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_json", "The request body holds text that is not valid Unicode.");

    private static bool IsJson(string? contentType) =>
        contentType is not null
        && System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var parsed)
        && string.Equals(parsed.MediaType, MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase);

    private static string UnknownName(string message)
    {
        var prefix = FormValidator.UnknownFieldMessage("");
        return message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : "_form";
    }

    /// <summary>The body, or null if it exceeds the cap. Never buffers more than the cap.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes) return null;
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > MaxBodyBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }
}
