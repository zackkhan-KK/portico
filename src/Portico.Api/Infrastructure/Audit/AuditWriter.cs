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
    public Task WriteAuthEventAsync(string action, string? email, object? detail = null, CancellationToken ct = default) =>
        db.ExecuteAsync("""
            select record_auth_event(@tenantId, @action, @email::citext, @ip::inet, @detail::jsonb)
            """,
            new { tenantId = RequireTenant(), action, email, ip = Ip(), detail = Json(detail) }, ct);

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
