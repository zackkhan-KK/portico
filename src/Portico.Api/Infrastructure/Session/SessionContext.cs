// Who is making this request, as established by SessionContextMiddleware from
// the VERIFIED session. Handlers read identity from here and nowhere else.
using Portico.Api.Infrastructure.Auth;

namespace Portico.Api.Infrastructure.Session;

public enum ActorType
{
    /// <summary>No authenticated actor. app.actor_type is empty, so app_actor_type() = 'none'.</summary>
    None,
    Staff,
    // Business actors arrive with the business-portal workstream. The middleware
    // already sets app.account_id; only the session source is missing.
}

public sealed class SessionContext
{
    public bool IsEstablished { get; private set; }
    public Guid TenantId { get; private set; }
    public string TenantSlug { get; private set; } = "";
    public ActorType Actor { get; private set; }
    public Guid? StaffId { get; private set; }
    public StaffRole? StaffRole { get; private set; }

    public bool IsStaff => Actor == ActorType.Staff;

    internal void SetAnonymous(Guid tenantId, string slug) => Set(tenantId, slug, ActorType.None, null, null);

    internal void SetStaff(Guid tenantId, string slug, Guid staffId, StaffRole role) =>
        Set(tenantId, slug, ActorType.Staff, staffId, role);

    private void Set(Guid tenantId, string slug, ActorType actor, Guid? staffId, StaffRole? role)
    {
        if (IsEstablished) throw new InvalidOperationException("Session context is set once per request.");
        TenantId = tenantId;
        TenantSlug = slug;
        Actor = actor;
        StaffId = staffId;
        StaffRole = role;
        IsEstablished = true;
    }
}
