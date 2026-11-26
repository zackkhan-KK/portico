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

    public static IResult TenantNotFound() =>
        Of(StatusCodes.Status404NotFound, "tenant_not_found", "No organisation is served at this address.");

    public static IResult Internal() =>
        Of(StatusCodes.Status500InternalServerError, "internal_error", "Something went wrong. Nothing was saved.");
}
