// Endpoint plumbing shared by every module.
//
//  - IEndpointModule: each feature maps its own routes; Program discovers modules
//    from DI. Tests add probe modules the same way.
//  - MapApiGroup: every API route gets the unit-of-work filter, which commits the
//    request transaction after the handler returns and before the result writes
//    the response. Handler throws -> no commit -> rollback on dispose -> 500.
//  - RequireStaff(min): role gate using the role the middleware read from the
//    database this request. 401 when not staff, 403 when below the minimum.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Authorization/
// HasPermissionAttribute.cs + PermissionAuthorizationHandler.cs took the
// "declare the requirement on the endpoint" shape. Portico's roles are a strict
// order of three, so it is a comparison rather than a permission catalogue.
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Infrastructure;

public interface IEndpointModule
{
    void Map(IEndpointRouteBuilder app);
}

public static class ApiRouting
{
    public static RouteGroupBuilder MapApiGroup(this IEndpointRouteBuilder app, string prefix)
    {
        if (!prefix.StartsWith("/api/", StringComparison.Ordinal))
            throw new ArgumentException("API groups live under /api so the session-context middleware covers them.", nameof(prefix));

        var group = app.MapGroup(prefix);
        if (prefix.StartsWith("/api/staff/", StringComparison.Ordinal))
        {
            // Staff responses carry submitter PII and are per-session: never stored by a browser or a
            // shared proxy, and any cache that does see them must key on the cookie. Set before the
            // handler runs so 401, 403 and error bodies carry it too.
            group.AddEndpointFilter(async (ctx, next) =>
            {
                var headers = ctx.HttpContext.Response.Headers;
                headers.CacheControl = "no-store";
                headers.Vary = "Cookie";
                return await next(ctx);
            });

            // Tenants are sibling subdomains of one site, so SameSite cookies do not keep one tenant's pages from
            // making a browser send a staff cookie to another's. Every write under /api/staff must be JSON and must
            // say it came from this origin (see SameOriginWrites).
            group.AddEndpointFilter(async (ctx, next) =>
                SameOriginWrites.Check(ctx.HttpContext.Request) ?? await next(ctx));

            // A ceiling per staff member (default 60 a minute) so the audit rows these routes write cannot be flooded.
            // The middleware has already refused anyone who is not signed-in staff, so the id is always there.
            group.AddEndpointFilter(async (ctx, next) =>
            {
                var session = ctx.HttpContext.RequestServices.GetRequiredService<SessionContext>();
                var limiter = ctx.HttpContext.RequestServices.GetRequiredService<StaffRequestLimiter>();
                if (session.StaffId is { } staffId && !limiter.TryAcquire(staffId, out var retryAfter))
                {
                    ctx.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return ApiErrors.Of(StatusCodes.Status429TooManyRequests, "rate_limited",
                        "You are making requests faster than this console allows. Wait a moment, then try again. Nothing was changed.");
                }
                return await next(ctx);
            });
        }
        group.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);
            var db = ctx.HttpContext.RequestServices.GetRequiredService<RequestDb>();
            await db.CommitAsync(ctx.HttpContext.RequestAborted);
            return result;
        });
        return group;
    }

    public static TBuilder RequireStaff<TBuilder>(this TBuilder builder, StaffRole minimum)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var session = ctx.HttpContext.RequestServices.GetRequiredService<SessionContext>();
            if (!session.IsStaff || session.StaffRole is not { } role) return Http.ApiErrors.Unauthenticated();
            if (role < minimum) return Http.ApiErrors.Forbidden();
            return await next(ctx);
        });
        return builder;
    }
}

/// <summary>
/// The write guard for /api/staff (W4.2 round 1, item 7).
///
///   Content-Type must be application/json                  else 415 unsupported_media_type
///   Sec-Fetch-Site, when sent, must be same-origin         else 403 cross_site_request ("same-site" is NOT enough:
///                                                          a sibling tenant's subdomain is same-site)
///   Origin, when sent, must equal this request's origin    else 403 cross_site_request
///   neither header (a script, curl, a test client)         allowed: a cross-site BROWSER write always sends one
///
/// Reads (GET, HEAD, OPTIONS) are never checked. Returns null when the request may go on, or the refusal.
/// </summary>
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
            return Portico.Api.Infrastructure.Http.ApiErrors.Of(StatusCodes.Status403Forbidden, "cross_site_request",
                "This request didn't come from this site, so it was refused. Nothing was changed.");

        if (!(request.ContentType is { } type && type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
              && (type.Length == "application/json".Length || type["application/json".Length] is ';' or ' ')))
            return Portico.Api.Infrastructure.Http.ApiErrors.Of(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type",
                "Send JSON (Content-Type: application/json). Nothing was changed.");

        return null;
    }
}
