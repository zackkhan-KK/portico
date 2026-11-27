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

/// <summary>Endpoint metadata: the least staff role that may call the endpoint (set by RequireStaff).</summary>
public sealed record RequiresStaffRole(StaffRole Minimum);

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
        if (prefix.StartsWith("/api/business/", StringComparison.Ordinal))
        {
            // The business portal's own routes (sign-in lives under /api/auth/business and sets its own headers):
            // a signed-in business's record is per-session, so never stored and keyed on the cookie, and a write
            // must come from this site as JSON (SameOriginWrites). The guard runs first, so a refused write has
            // touched nothing, and it answers the same whether or not the caller is signed in.
            group.AddEndpointFilter(async (ctx, next) =>
            {
                var headers = ctx.HttpContext.Response.Headers;
                headers.CacheControl = "no-store";
                headers.Vary = "Cookie";
                return SameOriginWrites.Check(ctx.HttpContext.Request) ?? await next(ctx);
            });

            // A ceiling per business account (default 60 a minute), the twin of the per-staff one above: every record edit writes a
            // business.updated audit row, and an account with no ceiling can fill the audit log. Counted after the origin guard, so a
            // request another site made cannot spend an account's quota; a refused request writes nothing.
            group.AddEndpointFilter(async (ctx, next) =>
            {
                var session = ctx.HttpContext.RequestServices.GetRequiredService<SessionContext>();
                var limiter = ctx.HttpContext.RequestServices.GetRequiredService<BusinessRequestLimiter>();
                if (session.AccountId is { } accountId && !limiter.TryAcquire(accountId, out var retryAfter))
                {
                    ctx.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return ApiErrors.Of(StatusCodes.Status429TooManyRequests, "rate_limited",
                        "You are making requests faster than this account allows. Wait a moment, then try again. Nothing was changed.");
                }
                return await next(ctx);
            });
        }
        group.AddEndpointFilter(async (ctx, next) =>
        {
            var result = await next(ctx);
            // Commit AND give the connection back before the result is written: a client that reads its response slowly must not
            // keep a portico_app connection checked out for as long as it likes.
            var db = ctx.HttpContext.RequestServices.GetRequiredService<RequestDb>();
            await db.CommitAndReleaseAsync(ctx.HttpContext.RequestAborted);
            return result;
        });
        return group;
    }

    /// <summary>
    /// A group whose endpoints run on the portico_auth connection (AuthDb) and resolve ONLY that: the connection
    /// is opened before the handler (tenant, then actor from session_validate on that connection) and committed
    /// after it returns and before the result is written, once. The app connection's own transaction, opened
    /// by the middleware, is committed empty by MapApiGroup's filter; nothing is ever shared between the two.
    /// </summary>
    public static RouteGroupBuilder MapAuthApiGroup(this IEndpointRouteBuilder app, string prefix)
    {
        var group = app.MapApiGroup(prefix);
        group.AddEndpointFilter(async (ctx, next) =>
        {
            // Sign-in sets cookies, and a claim link is a bearer credential (possession is mailbox control): none of
            // these responses may be stored, and none may leak the URL through a Referer header.
            var headers = ctx.HttpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";

            // The role gate comes FIRST, before any connection work: a caller the endpoint will refuse (not staff, below the
            // minimum) must not cost a portico_auth connection or a throttle slot. RequireStaff left its minimum as endpoint metadata.
            if (ctx.HttpContext.GetEndpoint()?.Metadata.GetMetadata<RequiresStaffRole>() is { } requirement)
            {
                var caller = ctx.HttpContext.RequestServices.GetRequiredService<SessionContext>();
                if (!caller.IsStaff || caller.StaffRole is not { } callerRole) return Http.ApiErrors.Unauthenticated();
                if (callerRole < requirement.Minimum) return Http.ApiErrors.Forbidden();
            }

            // The middleware's own transaction (portico_app) has done its job: it resolved the tenant and validated the
            // cookie, and session_validate may have touched app_session.last_seen_at, a ROW LOCK held until commit.
            // AuthDb validates the same cookie on its own connection and would wait on that lock for the whole
            // command timeout. So the app transaction ends here, before AuthDb begins, and an auth endpoint never
            // uses it again (ArchitectureTests: it resolves only AuthDb). Its connection goes back to the pool too: a
            // sign-in that held it through the password check used two server connection slots where it needs one.
            await ctx.HttpContext.RequestServices.GetRequiredService<RequestDb>().CommitAndReleaseAsync(ctx.HttpContext.RequestAborted);

            var db = ctx.HttpContext.RequestServices.GetRequiredService<AuthDb>();
            await db.OpenAsync(ctx.HttpContext, ctx.HttpContext.RequestAborted);
            var result = await next(ctx);
            // Commit and give the portico_auth connection back before the result is written (a slow reader must not hold one).
            await db.CommitAndReleaseAsync(ctx.HttpContext.RequestAborted);
            return result;
        });
        return group;
    }

    /// <summary>Role gate for the business portal: 401 unless this request is a signed-in business account.</summary>
    public static TBuilder RequireBusiness<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var session = ctx.HttpContext.RequestServices.GetRequiredService<SessionContext>();
            if (!session.IsBusiness || session.AccountId is null) return Http.ApiErrors.Unauthenticated();
            return await next(ctx);
        });
        return builder;
    }

    public static TBuilder RequireStaff<TBuilder>(this TBuilder builder, StaffRole minimum)
        where TBuilder : IEndpointConventionBuilder
    {
        // The minimum is also endpoint METADATA: MapAuthApiGroup reads it to refuse before opening a connection, and an
        // architecture test checks every /api/staff route carries the minimum api/openapi.yaml (x-min-role) says.
        builder.Add(b => b.Metadata.Add(new RequiresStaffRole(minimum)));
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
