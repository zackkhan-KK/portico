// The same-origin guard for the cookie-authenticated API (/api/staff/**, and /api/business/** when W3 lands).
//
// Tenants are sibling subdomains of one site, so SameSite cookies do not keep one tenant's page from making a browser
// send a staff cookie to another tenant's API: the cookie is sent, and the request is "same-site" but not ours.
//
//   WRITES (anything but GET, HEAD, OPTIONS)
//     Content-Type must be application/json                  else 415 unsupported_media_type
//     Sec-Fetch-Site, when sent, must be same-origin         else 403 cross_site_request ("same-site" is NOT enough)
//     Origin, when sent, must equal this request's origin    else 403 cross_site_request
//   READS
//     Sec-Fetch-Site, when sent, must be same-origin or none (a person typing or following an address)
//     Origin, when sent, must equal this request's origin
//       A foreign read is refused BEFORE the per-staff ceiling counts it and before anything is read or audited, so a page
//       on another tenant's host cannot spend a staff member's quota or fill the audit log with their reads.
//     Sec-Purpose, Purpose or X-Moz with the token "prefetch"   refused: the browser fetched it ahead of a click, so nobody asked for it (W1.2; reads only)
//   neither header (a script, curl, a test client)           allowed: a cross-site BROWSER request always sends one
//
// Returns null when the request may go on, or the refusal. This file is the one copy.
namespace Portico.Api.Infrastructure;

public static class SameOriginWrites
{
    public static IResult? Check(HttpRequest request)
    {
        var refused = CheckOrigin(request);
        if (refused is not null) return refused;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)) return null;

        if (!(request.ContentType is { } type && type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
              && (type.Length == "application/json".Length || type["application/json".Length] is ';' or ' ')))
            return Http.ApiErrors.Of(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type",
                "Send JSON (Content-Type: application/json). Nothing was changed.");
        return null;
    }

    /// <summary>The origin half alone, for a route that takes no body (sign-out): where the request came from, not what it carries.</summary>
    public static IResult? CheckOrigin(HttpRequest request)
    {
        var read = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method);
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        var origin = request.Headers.Origin.ToString();
        var thisOrigin = $"{request.Scheme}://{request.Host}";

        var siteOk = fetchSite.Length == 0 || fetchSite == "same-origin" || (read && fetchSite == "none");
        var originOk = origin.Length == 0 || string.Equals(origin, thisOrigin, StringComparison.OrdinalIgnoreCase);
        // A PREFETCH is a read the browser makes AHEAD of a click, when a page asks it to (<link rel=prefetch>, speculation rules). It is same-origin, so the
        // two checks above let it through, and it would spend what a read spends (the per-staff ceiling, an audit row, a download) for a request nobody made.
        // Reads only: a write is never speculative.
        var prefetch = read && IsPrefetch(request);
        return siteOk && originOk && !prefetch
            ? null
            : Http.ApiErrors.Of(StatusCodes.Status403Forbidden, "cross_site_request",
                "This request didn't come from this site, so it was refused. Nothing was changed.");
    }

    // The three spellings a browser uses: Sec-Purpose (current; "prefetch" or "prefetch;prerender"), Purpose (older Chrome and Safari) and X-Moz (Firefox).
    // Each value is split into its tokens on ';' and ',' and a token is matched WHOLE, ignoring case and padding: "prefetch" and "prerender;prefetch" count,
    // "prefetching" does not.
    private static readonly string[] PurposeHeaders = ["Sec-Purpose", "Purpose", "X-Moz"];

    private static bool IsPrefetch(HttpRequest request)
    {
        foreach (var header in PurposeHeaders)
            foreach (var value in request.Headers[header])
                foreach (var token in (value ?? "").Split(new[] { ';', ',' }, StringSplitOptions.TrimEntries))
                    if (string.Equals(token, "prefetch", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
