// Request bodies for the auth endpoints: strict. Unknown members are an error, never silently dropped,
// so a caller that sends `account_id` to claim/complete (the exploit 008 closed) gets a visible 400.
using System.Text.Json;

namespace Portico.Api.Infrastructure.Http;

public static class ApiBody
{
    private const long MaxBytes = 16 * 1024;

    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>The body as <typeparamref name="T"/>, or null when it is missing, too large, malformed or has an unknown member.</summary>
    public static async Task<T?> ReadAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        if (request.ContentLength is > MaxBytes) return null;
        try
        {
            return await request.ReadFromJsonAsync<T>(Strict, ct);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }   // wrong content type
    }

    public static IResult Invalid(string field, string message) =>
        Results.Json(
            new ApiErrors.ErrorBody(new ApiErrors.ErrorDetail("validation_failed", "The request is not valid.",
                new Dictionary<string, string> { [field] = message })),
            statusCode: StatusCodes.Status400BadRequest);
}
