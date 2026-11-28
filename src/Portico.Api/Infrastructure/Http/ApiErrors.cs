// The one error shape, per api/openapi.yaml components.responses.Error:
//   { "error": { "code": "machine_readable", "message": "...", "fields"?: {...} } }
// Codes are stable strings. Stack traces and database errors never reach a body.
namespace Portico.Api.Infrastructure.Http;

public static class ApiErrors
{
    public sealed record ErrorBody(ErrorDetail Error);
    public sealed record ErrorDetail(
        string Code,
        string Message,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IDictionary<string, string>? Fields = null);

    public static IResult Of(int status, string code, string message) =>
        Results.Json(new ErrorBody(new ErrorDetail(code, message)), statusCode: status);

    public static IResult Unauthenticated() =>
        Of(StatusCodes.Status401Unauthorized, "unauthenticated", "Sign in to continue.");

    public static IResult Forbidden() =>
        Of(StatusCodes.Status403Forbidden, "forbidden", "Your role does not allow this.");

    /// <summary>429 for a throttled action (not the sign-in limiter, whose code is rate_limited). The caller can try again after the wait.</summary>
    public static IResult RetryLater(HttpContext ctx, TimeSpan wait, string message = "Too many invitations just now. Try again later.")
    {
        ctx.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Of(StatusCodes.Status429TooManyRequests, "retry_later", message);
    }

    /// <summary>429 for too many requests IN FLIGHT from one client (ConcurrencyCapMiddleware). The caller sets Retry-After.</summary>
    public static IResult TooManyRequests() =>
        Of(StatusCodes.Status429TooManyRequests, "retry_later", "Too many requests at once from your network. Try again in a moment.");

    /// <summary>429 for too many uploads STARTED by one client in a minute (UploadRateLimitMiddleware). The caller sets Retry-After.</summary>
    public static IResult UploadRate() =>
        Of(StatusCodes.Status429TooManyRequests, "retry_later", "You have sent a lot of uploads in the last minute. Nothing was saved. Wait a minute and try again.");

    public static IResult PayloadTooLarge() =>
        Of(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "That request is too large.");

    public static IResult RequestTimeout() =>
        Of(StatusCodes.Status408RequestTimeout, "request_timeout", "The request took too long to arrive.");

    /// <summary>The Host header is not one label under the configured base domain (see PublicUrls). No tenant was looked up.</summary>
    public static IResult InvalidHost() =>
        Of(StatusCodes.Status400BadRequest, "invalid_host", "This address is not served here.");

    public static IResult TenantNotFound() =>
        Of(StatusCodes.Status404NotFound, "tenant_not_found", "No organisation is served at this address.");

    public static IResult Internal() =>
        Of(StatusCodes.Status500InternalServerError, "internal_error", "Something went wrong. Nothing was saved.");

    /// <summary>
    /// No database connection was available: the server refused one (SQLSTATE 53300, too_many_connections) or this host's
    /// own pool had none free for its whole wait. Nothing ran, so the caller may simply try again.
    /// </summary>
    public static bool IsOutOfConnections(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is Npgsql.PostgresException { SqlState: "53300" }) return true;
            if (e is Npgsql.NpgsqlException && e.Message.StartsWith("The connection pool has been exhausted", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static IResult TemporarilyUnavailable(HttpContext ctx) =>
        TemporarilyUnavailable(ctx, "Busy right now. Nothing was saved. Try again in a moment.", 2);

    /// <summary>503 temporarily_unavailable with its own message and the seconds to wait (Retry-After).</summary>
    public static IResult TemporarilyUnavailable(HttpContext ctx, string message, int retryAfterSeconds)
    {
        ctx.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Of(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", message);
    }
}
