// THE session-context middleware. Every /api request passes through here exactly once.
//
//  1. Resolve the tenant from the request host via resolve_tenant(slug). This is
//     the one query that runs before tenant context exists: tenant is itself under
//     RLS, and resolve_tenant is the security-definer bootstrap (docs/NOTES.md #2).
//  2. Open the request transaction as portico_app.
//  3. Establish the actor ONLY from the verified, server-issued staff cookie. A
//     staff session is honoured only on the tenant that issued it, only within its
//     absolute lifetime, and only if staff_user still says active. The role comes
//     from the database on every request, not from the cookie, so a demotion or
//     suspension takes effect immediately.
//  4. set_config('app.tenant_id' | 'app.actor_type' | 'app.account_id', ..., true)
//     transaction-local. Nothing from a header, query string or body is ever read.
//  5. Default-deny: anything under /api/staff without a staff actor is a 401
//     before routing reaches a handler, so a forgotten role gate cannot expose data.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/
// TenantSessionSecurity.cs took the rule that a session is re-validated against
// the database on every request (KynexOne compares a session stamp; Portico has no
// stamp column so it re-reads status and role). KynexOne isolates tenants with EF
// query filters; Portico uses Postgres RLS, so the set_config handshake is new.
using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Infrastructure.Session;

public sealed partial class SessionContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx, NpgsqlDataSource dataSource, RequestDb db, SessionContext session)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api"))
        {
            await next(ctx);
            return;
        }

        var slug = TenantSlug(ctx.Request.Host.Host);
        if (slug is null)
        {
            await ApiErrors.TenantNotFound().ExecuteAsync(ctx);
            return;
        }

        var ct = ctx.RequestAborted;
        await db.BeginAsync(dataSource, ct);

        var tenantId = await db.QuerySingleOrDefaultAsync<Guid?>(
            "select id from resolve_tenant(@slug)", new { slug }, ct);
        if (tenantId is null)
        {
            await ApiErrors.TenantNotFound().ExecuteAsync(ctx);
            return;
        }

        var staff = await VerifiedStaffAsync(ctx, db, tenantId.Value, ct);

        if (staff is { } s) session.SetStaff(tenantId.Value, slug, s.Id, s.Role);
        else session.SetAnonymous(tenantId.Value, slug);

        await db.ExecuteAsync("""
            select set_config('app.tenant_id',  @tenant,  true),
                   set_config('app.actor_type', @actor,   true),
                   set_config('app.account_id', @account, true)
            """,
            new
            {
                tenant = tenantId.Value.ToString(),
                actor = session.IsStaff ? "staff" : "",
                account = "",
            }, ct);

        if (ctx.Request.Path.StartsWithSegments("/api/staff") && !session.IsStaff)
        {
            await ApiErrors.Unauthenticated().ExecuteAsync(ctx);
            return;
        }

        await next(ctx);
    }

    /// <summary>
    /// The staff identity from the authenticated cookie, if and only if it is still valid.
    /// Runs with app.tenant_id set so the staff_user lookup is itself RLS-scoped.
    /// </summary>
    private static async Task<(Guid Id, StaffRole Role)?> VerifiedStaffAsync(
        HttpContext ctx, RequestDb db, Guid hostTenantId, CancellationToken ct)
    {
        var principal = ctx.User;
        if (principal.Identity is not { IsAuthenticated: true, AuthenticationType: AuthSchemes.Staff })
            return null;

        if (!Guid.TryParse(principal.FindFirstValue(AuthSchemes.TenantIdClaim), out var tenantId)
            || !Guid.TryParse(principal.FindFirstValue(AuthSchemes.StaffIdClaim), out var staffId)
            || !long.TryParse(principal.FindFirstValue(AuthSchemes.AuthTimeClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var authTime))
            return await RejectAsync(ctx);

        // A session is only valid on the tenant that issued it.
        if (tenantId != hostTenantId) return await RejectAsync(ctx);

        if (DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(authTime) > AuthSchemes.StaffAbsoluteLifetime)
            return await RejectAsync(ctx);

        await db.ExecuteAsync(
            "select set_config('app.tenant_id', @tenant, true), set_config('app.actor_type', 'staff', true)",
            new { tenant = tenantId.ToString() }, ct);

        var row = await db.QuerySingleOrDefaultAsync<StaffRow>(
            "select role, status from staff_user where id = @staffId", new { staffId }, ct);

        if (row is not { Status: "active" } || StaffRoles.Parse(row.Role) is not { } role)
            return await RejectAsync(ctx);

        return (staffId, role);
    }

    private sealed record StaffRow(string Role, string Status);

    private static async Task<(Guid, StaffRole)?> RejectAsync(HttpContext ctx)
    {
        await ctx.SignOutAsync(AuthSchemes.Staff);
        return null;
    }

    /// <summary>The tenant slug is the first DNS label of the host: lakeforest.portico.app -> lakeforest.</summary>
    internal static string? TenantSlug(string host)
    {
        var dot = host.IndexOf('.');
        if (dot <= 0) return null;
        var label = host[..dot].ToLowerInvariant();
        return SlugPattern().IsMatch(label) ? label : null;
    }

    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex SlugPattern();
}
