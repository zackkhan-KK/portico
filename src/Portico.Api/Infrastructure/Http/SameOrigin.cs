// Same-origin check for state-changing and counted requests (W5.1 round 2, security). The session cookie is sent on any request the browser
// makes to this host, including one a page on another site causes, so a request that WRITES or COUNTS something must show it came from
// this origin. W4.2 has the same rule as `SameOriginWrites`; until that is on main this is the local equivalent, keyed the same way, so this
// branch is safe on its own (the merge takes W4.2's and deletes this).
//
//   Sec-Fetch-Site present (every current browser sends it):  same-origin, or none (a typed address or a clicked link: a plain navigation)
//                                                             is accepted; same-site (a SIBLING subdomain), cross-site and anything else is not.
//   no Sec-Fetch-Site, but an Origin header:                  it must be exactly this request's scheme://host[:port]; "null" is refused.
//   neither header:                                           not a browser (curl, a server-to-server call, the test client): accepted. The cookie
//                                                             is what authenticates, and a script that can send a cookie is not the attack.
// A PREFETCH (Sec-Purpose: prefetch, which a browser sends when a page asks it to fetch a link ahead of a click) is refused on these routes too:
// it is a same-origin GET, so the check above would let it through, and the counted download would be spent by a request nobody clicked.
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Infrastructure;

public static class SameOrigin
{
    public static bool IsAccepted(HttpRequest request)
    {
        var site = request.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0) return site is "same-origin" or "none";

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;
        return string.Equals(origin, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for a request the browser made speculatively (Sec-Purpose: prefetch, or prefetch;prerender).</summary>
    public static bool IsPrefetch(HttpRequest request) =>
        request.Headers["Sec-Purpose"].ToString().Contains("prefetch", StringComparison.OrdinalIgnoreCase);

    /// <summary>An endpoint filter that refuses a cross-origin request, or a prefetch, with 403 BEFORE the handler runs, so nothing is read, counted or written.</summary>
    public static TBuilder RequireSameOrigin<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        builder.AddEndpointFilter(async (ctx, next) => IsAccepted(ctx.HttpContext.Request) && !IsPrefetch(ctx.HttpContext.Request) ? await next(ctx) : ApiErrors.Forbidden());
        return builder;
    }
}
