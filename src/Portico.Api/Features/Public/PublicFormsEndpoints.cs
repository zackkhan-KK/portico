// The public JSON surface in api/openapi.yaml:
//   GET  /api/public/forms/{key}   the active form, for clients that render it themselves
//   POST /api/public/submissions   the same validator and the same public_submit as the page
//
// Both ride the API session-context middleware (anonymous actor unless a staff cookie is present,
// which grants nothing here) and the unit-of-work filter of MapApiGroup. Rate limiting (5/hour and
// 20/day per IP in the contract) is NOT here yet; see the W2.1 report.
using System.Text.Json;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Public;

public sealed class PublicFormsEndpoints : IEndpointModule
{
    private const int MaxBodyBytes = 256 * 1024;

    public void Map(IEndpointRouteBuilder app)
    {
        var api = app.MapApiGroup("/api/public");

        api.MapGet("/forms/{key}", async (string key, PublicFormService forms, HttpContext http) =>
        {
            var lookup = await forms.GetActiveAsync(key, http.RequestAborted);
            return lookup.Status switch
            {
                FormLookupStatus.Found => Results.Json(new
                {
                    key = lookup.Form!.Key,
                    version = lookup.Form.Version,
                    title = lookup.Form.Title,
                    schema = JsonSerializer.Deserialize<JsonElement>(lookup.Form.Schema.Json),
                }),
                FormLookupStatus.Unavailable => ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "form_unavailable", "This form is temporarily unavailable."),
                _ => ApiErrors.Of(StatusCodes.Status404NotFound, "form_not_found", "No active form with that key."),
            };
        });

        api.MapPost("/submissions", async (HttpContext http, PublicFormService forms, SessionContext session) =>
        {
            var ct = http.RequestAborted;

            var idem = http.Request.Headers["Idempotency-Key"].ToString();
            if (idem.Length == 0) idem = PublicFormService.NewIdempotencyKey();   // no header: no dedupe, still a valid key
            else if (!PublicFormService.IsClientKeyShape(idem))
                return ApiErrors.Of(StatusCodes.Status400BadRequest, "invalid_idempotency_key",
                    "Idempotency-Key must be 8 to 200 letters, digits, '-', '_', '.' or ':'.");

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

                var lookup = await forms.GetActiveAsync(formEl.GetString()!, ct);
                if (lookup.Status == FormLookupStatus.NotFound)
                    return ApiErrors.Of(StatusCodes.Status404NotFound, "form_not_found", "No active form with that key.");
                if (lookup.Status == FormLookupStatus.Unavailable)
                    return ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "form_unavailable", "This form is temporarily unavailable.");
                var form = lookup.Form!;

                if (root.TryGetProperty("version", out var versionEl)
                    && !(versionEl.ValueKind == JsonValueKind.Number && versionEl.TryGetInt32(out var v) && v == form.Version))
                    return ApiErrors.Of(StatusCodes.Status409Conflict, "form_version_changed", "The form has changed. Fetch it again.");

                var pairs = new List<KeyValuePair<string, string?>>();
                var invalid = new List<FieldError>();
                foreach (var p in dataEl.EnumerateObject())
                {
                    switch (p.Value.ValueKind)
                    {
                        case JsonValueKind.String: pairs.Add(new(p.Name, p.Value.GetString())); break;
                        case JsonValueKind.Number: pairs.Add(new(p.Name, p.Value.GetRawText())); break;
                        case JsonValueKind.True: pairs.Add(new(p.Name, "true")); break;
                        case JsonValueKind.False: pairs.Add(new(p.Name, "false")); break;
                        case JsonValueKind.Null: pairs.Add(new(p.Name, null)); break;
                        default: invalid.Add(new(p.Name, "Must be a string, number or boolean.")); break;
                    }
                }

                var outcome = FormValidator.Validate(form.Schema, pairs);
                var errors = invalid.Concat(outcome.Errors).ToList();
                if (errors.Count > 0)
                {
                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var e in errors)
                    {
                        // An unknown field is reported under its own name so the caller can see exactly what was refused.
                        var name = e.FieldKey ?? UnknownName(e.Message);
                        fields.TryAdd(name, e.Message);
                    }
                    return Results.Json(
                        new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail("validation_failed", "The submission was not accepted.", fields)),
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var reference = await forms.SubmitAsync(form, outcome.Data, idem, http.Connection.RemoteIpAddress?.ToString(), ct);
                return Results.Json(new { reference }, statusCode: StatusCodes.Status201Created);
            }
        });
    }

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
