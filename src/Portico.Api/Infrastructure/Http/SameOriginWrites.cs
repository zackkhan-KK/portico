// The write guard for every cookie-authenticated JSON write (/api/staff/** and /api/business/**).
//
// The session cookie is SameSite=Strict, which already keeps a cross-site page from sending it. This is the second
// line: a write must say it came from this origin (Sec-Fetch-Site: same-origin, or an Origin that is this host,
// when the browser sends either) and must be JSON, which a plain HTML form cannot send. Both refusals change nothing.
//
// This file is the one copy; W4.2's staff routes use it too.
namespace Portico.Api.Infrastructure;

public static class SameOriginWrites
{
    public static IResult? Check(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            return null;

        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        var origin = request.Headers.Origin.ToString();
        var thisOrigin = $"{request.Scheme}://{request.Host}";

        if ((fetchSite.Length > 0 && fetchSite != "same-origin") || (origin.Length > 0 && !string.Equals(origin, thisOrigin, StringComparison.OrdinalIgnoreCase)))
            return Http.ApiErrors.Of(StatusCodes.Status403Forbidden, "cross_site_request",
                "This request didn't come from this site, so it was refused. Nothing was changed.");

        if (!(request.ContentType is { } type && type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
              && (type.Length == "application/json".Length || type["application/json".Length] is ';' or ' ')))
            return Http.ApiErrors.Of(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type",
                "Send JSON (Content-Type: application/json). Nothing was changed.");

        return null;
    }
}
