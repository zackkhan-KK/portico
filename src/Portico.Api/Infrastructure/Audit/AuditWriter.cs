// Audit rows are written on the request transaction, so they commit or roll back
// with the action they record. If the audit insert fails, it throws, the request
// transaction is never committed, and the action fails with it.
//
// tenant_id always comes from the verified session context and is re-checked by
// RLS on insert (policy USING doubles as WITH CHECK). Callers cannot pass it.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/AuthAuditEntry.cs
// and Infrastructure/Audit/AuditService.cs took the field set (actor, action,
// entity, ip, user agent, JSON payload) and the rule that JSON payloads are
// serialised, never string-built (KynexOne interpolated emails into JSON).
// Deliberately NOT taken: KynexOne's separate SaveChanges for audit, and its
// per-tenant hash chain (Portico's schema has no hash columns).
using System.Text.Json;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Infrastructure.Audit;

public sealed class AuditWriter(RequestDb db, SessionContext session, IHttpContextAccessor http)
{
    private const int MaxUserAgent = 512;

    /// <summary>Actor override for events where the session is not yet the actor (sign-in).</summary>
    public readonly record struct Actor(string Type, Guid? Id)
    {
        public static Actor Staff(Guid id) => new("staff", id);
        public static Actor Business(Guid id) => new("business", id);
        public static readonly Actor System = new("system", null);
    }

    public Task WriteAsync(
        string action, string entityType, Guid? entityId,
        object? before = null, object? after = null, Actor? actor = null, CancellationToken ct = default)
    {
        var (actorType, actorId) = Resolve(actor);
        return db.ExecuteAsync("""
            insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, before, after, ip, user_agent)
            values (@tenantId, @actorType, @actorId, @action, @entityType, @entityId,
                    @before::jsonb, @after::jsonb, @ip::inet, @userAgent)
            """,
            new
            {
                tenantId = RequireTenant(),
                actorType, actorId, action, entityType, entityId,
                before = Json(before), after = Json(after),
                ip = Ip(), userAgent = UserAgent(),
            }, ct);
    }

    /// <summary>
    /// Pre-authentication audit event (no actor exists yet), written through the
    /// record_auth_event definer function. It accepts a closed list of actions, writes a
    /// 'system' row in the session's tenant, and stores only a hash of the email.
    /// </summary>
    internal Task WriteAuthEventAsync(AuthAuditAction action, string? email, object? detail = null, CancellationToken ct = default)
    {
        // Sign-in code (the portico_auth connection) calls the full function. The request path may record only the one
        // action it owns, through its own narrow function (migration 010); anything else is refused here, before the
        // database is asked, so a mistake fails in a test instead of as a permission error in production.
        var onAuthConnection = db.IsSignInConnection;
        if (!onAuthConnection && !action.IsRequestPathAction())
            throw new InvalidOperationException($"{action.ToDbName()} may be recorded only on the sign-in connection.");
        var function = onAuthConnection ? "record_auth_event" : "record_app_auth_event";
        return db.ExecuteAsync($"select {function}(@tenantId, @action, @email::citext, @ip::inet, @detail::jsonb)",
            new { tenantId = RequireTenant(), action = action.ToDbName(), email, ip = Ip(), detail = Json(detail) }, ct);
    }

    /// <summary>One row per entity in a single statement, e.g. business.read for a page of results.</summary>
    public Task WriteManyAsync(string action, string entityType, IReadOnlyCollection<Guid> entityIds, CancellationToken ct = default)
    {
        if (entityIds.Count == 0) return Task.CompletedTask;
        var (actorType, actorId) = Resolve(null);
        return db.ExecuteAsync("""
            insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, ip, user_agent)
            select @tenantId, @actorType, @actorId, @action, @entityType, e, @ip::inet, @userAgent
            from unnest(@entityIds) as e
            """,
            new
            {
                tenantId = RequireTenant(),
                actorType, actorId, action, entityType,
                entityIds = entityIds.ToArray(),
                ip = Ip(), userAgent = UserAgent(),
            }, ct);
    }

    private (string Type, Guid? Id) Resolve(Actor? actor)
    {
        if (actor is { } a) return (a.Type, a.Id);
        return session.Actor switch
        {
            ActorType.Staff => ("staff", session.StaffId),
            ActorType.Business => ("business", session.AccountId),
            _ => ("system", null),
        };
    }

    private Guid RequireTenant() => session.IsEstablished
        ? session.TenantId
        : throw new InvalidOperationException("Audit write outside an established session context.");

    private static string? Json(object? value) => value is null ? null : JsonSerializer.Serialize(value);

    // Passed as text and cast in SQL: Dapper does not accept IPAddress parameters.
    private string? Ip() => http.HttpContext?.Connection.RemoteIpAddress?.ToString();

    private string? UserAgent()
    {
        var ua = http.HttpContext?.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrEmpty(ua)) return null;
        return ua.Length <= MaxUserAgent ? ua : ua[..MaxUserAgent];
    }
}

/// <summary>
/// The actions record_auth_event (migration 006) accepts, as a closed type, so application code
/// cannot name an action the database would refuse. The database stays the authority: it checks
/// its own list, and a test proves that an out-of-list string is rejected there.
/// </summary>
internal enum AuthAuditAction
{
    LoginSucceeded, LoginFailed, Logout, Locked, Unlocked,
    PasswordResetRequested, PasswordReset, EmailVerificationSent, EmailVerified,
    MfaEnrolled, MfaFailed, SessionRevoked, StaffInvited, ClaimInvited, ClaimFailed,
}

internal static class AuthAuditActionNames
{
    /// <summary>
    /// The actions the REQUEST PATH (portico_app) may record, through record_app_auth_event. Pinned in sessions_010 [AE2]/[AE3]:
    /// the database list and this one must agree. Everything else is the sign-in connection's (AuthDb).
    /// </summary>
    public static bool IsRequestPathAction(this AuthAuditAction action) => action is AuthAuditAction.Logout;

    public static string ToDbName(this AuthAuditAction action) => action switch
    {
        AuthAuditAction.LoginSucceeded => "auth.login_succeeded",
        AuthAuditAction.LoginFailed => "auth.login_failed",
        AuthAuditAction.Logout => "auth.logout",
        AuthAuditAction.Locked => "auth.locked",
        AuthAuditAction.Unlocked => "auth.unlocked",
        AuthAuditAction.PasswordResetRequested => "auth.password_reset_requested",
        AuthAuditAction.PasswordReset => "auth.password_reset",
        AuthAuditAction.EmailVerificationSent => "auth.email_verification_sent",
        AuthAuditAction.EmailVerified => "auth.email_verified",
        AuthAuditAction.MfaEnrolled => "auth.mfa_enrolled",
        AuthAuditAction.MfaFailed => "auth.mfa_failed",
        AuthAuditAction.SessionRevoked => "auth.session_revoked",
        AuthAuditAction.StaffInvited => "auth.staff_invited",
        AuthAuditAction.ClaimInvited => "claim.invited",
        AuthAuditAction.ClaimFailed => "claim.failed",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not an action record_auth_event accepts."),
    };
}
