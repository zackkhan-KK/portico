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
