// THE session-context middleware. Every /api request passes through here exactly once.
//
//  1. Resolve the tenant from the request host via resolve_tenant(slug). This is
//     the one query that runs before tenant context exists: tenant is itself under
//     RLS, and resolve_tenant is the security-definer bootstrap (docs/NOTES.md #2).
//  2. Open the request transaction as portico_app and set app.tenant_id.
//  3. Establish the actor ONLY from a verified server-side session: the __Host-portico-session cookie
//     is hashed and looked up through session_validate (migration 010), which enforces revocation,
//     the 8 h absolute lifetime, the 30 min idle timeout, the tenant, and that the person is STILL
//     active. The role comes from the database on every request, never from the cookie, so a
//     demotion, suspension or logout takes effect on the very next request.
//  4. set_config('app.actor_type' | 'app.account_id' | 'app.staff_id') transaction-local, from that
//     validated row and from nowhere else. Nothing from a header, query string or body is read.
//     (The only other place these are set is RequestDb.Promote*, after a password / claim token has
//     been verified in the same request, to let session_create issue the session.)
//  5. Default-deny: /api/staff without a staff actor, and /api/business without a business actor,
//     is a 401 before routing reaches a handler, so a forgotten gate cannot expose data.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/
// TenantSessionSecurity.cs took the rule that a session is re-validated against
// the database on every request. KynexOne isolates tenants with EF query filters;
// Portico uses Postgres RLS, so the set_config handshake is new.
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Infrastructure.Session;

public sealed class SessionContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx, NpgsqlDataSource dataSource, RequestDb db, SessionContext session, PublicUrls urls)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api"))
        {
            await next(ctx);
            return;
        }

        // The tenant is named by a host under OUR configured base domain, one label deep. Any other Host is refused
        // before a connection is opened or a tenant looked up: a header the caller controls does not choose a tenant.
        var slug = urls.TenantSlug(ctx.Request.Host.Host);
        if (slug is null)
        {
            await ApiErrors.InvalidHost().ExecuteAsync(ctx);
            return;
        }

        var ct = ctx.RequestAborted;
        await db.BeginAsync(dataSource, ct);

        var tenant = await db.QuerySingleOrDefaultAsync<TenantRow>(
            "select id, name, branding::text as branding from resolve_tenant(@slug)", new { slug }, ct);
        if (tenant is null)
        {
            await ApiErrors.TenantNotFound().ExecuteAsync(ctx);
            return;
        }
        Guid? tenantId = tenant.Id;

        // Tenant, then the actor from the validated session (or none). The same steps run again on the
        // portico_auth connection for the sign-in endpoints (AuthDb), which never trust this connection's answer.
        var validated = await EstablishAsync(ctx, db, tenantId.Value, ct);
        switch (validated)
        {
            case { ActorType: "staff", StaffId: { } staffId } v when StaffRoles.Parse(v.StaffRole) is { } role:
                session.SetStaff(tenantId.Value, slug, staffId, role, v.DisplayName ?? "", v.TokenHash);
                break;
            case { ActorType: "business", AccountId: { } accountId } v:
                session.SetBusiness(tenantId.Value, slug, accountId, v.TokenHash);
                break;
            default:
                session.SetAnonymous(tenantId.Value, slug);
                break;
        }
        var (supportEmail, supportPhone) = SupportContact(tenant.Branding);
        session.SetTenantDetails(tenant.Name, supportEmail, supportPhone);

        var path = ctx.Request.Path;
        if ((path.StartsWithSegments("/api/staff") && !session.IsStaff)
            || (path.StartsWithSegments("/api/business") && !session.IsBusiness))
        {
            await ApiErrors.Unauthenticated().ExecuteAsync(ctx);
            return;
        }

        await next(ctx);
    }

    /// <summary>
    /// Sets the tenant, then the actor, on THIS connection's transaction, and returns the validated session (or
    /// null). The actor comes from session_validate on this same connection: the definer functions assert the
    /// tenant against app.tenant_id, so it is set before anything else. Used by this middleware (portico_app)
    /// and by AuthDb (portico_auth), so each connection establishes its own context from the cookie.
    /// </summary>
    internal static async Task<Validated?> EstablishAsync(HttpContext ctx, RequestDb db, Guid tenantId, CancellationToken ct)
    {
        await db.EstablishAnonymousAsync(tenantId, ct);

        var validated = await ValidatedSessionAsync(ctx, db, tenantId, ct);
        switch (validated)
        {
            case { ActorType: "staff", StaffId: { } staffId } v when StaffRoles.Parse(v.StaffRole) is not null:
                await db.SetContextAsync("app.actor_type", "staff", ct);
                await db.SetContextAsync("app.staff_id", staffId.ToString(), ct);
                return v;
            case { ActorType: "business", AccountId: { } accountId } v:
                await db.SetContextAsync("app.actor_type", "business", ct);
                await db.SetContextAsync("app.account_id", accountId.ToString(), ct);
                return v;
            default:
                return null;
        }
    }

    private sealed record TenantRow(Guid Id, string Name, string? Branding);

    /// <summary>The tenant's public support email and phone from its branding (tenant.branding), each null when absent or blank.</summary>
    private static (string? Email, string? Phone) SupportContact(string? branding)
    {
        if (string.IsNullOrWhiteSpace(branding)) return (null, null);
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(branding);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return (null, null);
            string? Read(string name) =>
                doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                    ? v.GetString()!.Trim() : null;
            return (Read("support_email"), Read("support_phone"));
        }
        catch (System.Text.Json.JsonException) { return (null, null); }
    }

    internal sealed record Validated(Guid SessionId, string ActorType, Guid? StaffId, Guid? AccountId, string? StaffRole, string? DisplayName)
    {
        public string TokenHash { get; init; } = "";
    }

    /// <summary>The validated session for the cookie, or null (no cookie, unknown, revoked, expired, idle, or the person is no longer active).</summary>
    private static async Task<Validated?> ValidatedSessionAsync(HttpContext ctx, RequestDb db, Guid tenantId, CancellationToken ct)
    {
        var token = SessionCookie.Read(ctx.Request);
        if (token is null) return null;

        var hash = SessionCookie.Hash(token);
        var row = await db.QuerySingleOrDefaultAsync<Validated>(
            "select session_id, actor_type, staff_id, account_id, staff_role, display_name from session_validate(@tenantId, @hash)",
            new { tenantId, hash }, ct);
        return row is null ? null : row with { TokenHash = hash };
    }

}
