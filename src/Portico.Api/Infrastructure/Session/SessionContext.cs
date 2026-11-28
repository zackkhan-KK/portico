// Who is making this request, as established by SessionContextMiddleware from
// the VERIFIED session. Handlers read identity from here and nowhere else.
using Portico.Api.Infrastructure.Auth;

namespace Portico.Api.Infrastructure.Session;

public enum ActorType
{
    /// <summary>No authenticated actor. app.actor_type is empty, so app_actor_type() = 'none'.</summary>
    None,
    Staff,
    Business,
}

public sealed class SessionContext
{
    public bool IsEstablished { get; private set; }
    public Guid TenantId { get; private set; }
    public string TenantSlug { get; private set; } = "";

    /// <summary>The tenant's display name and public support contact, as resolve_tenant returned them this request (the portico_auth role reads no table, so this is how a message names its sender).</summary>
    public string TenantName { get; private set; } = "";
    public string? SupportEmail { get; private set; }
    public string? SupportPhone { get; private set; }

    internal void SetTenantDetails(string name, string? supportEmail, string? supportPhone)
    {
        TenantName = name;
        SupportEmail = supportEmail;
        SupportPhone = supportPhone;
    }
    public ActorType Actor { get; private set; }
    public Guid? StaffId { get; private set; }
    public StaffRole? StaffRole { get; private set; }
    public string? StaffDisplayName { get; private set; }
    public Guid? AccountId { get; private set; }

    /// <summary>The hash of the session cookie that established this actor (null for anonymous).</summary>
    public string? SessionTokenHash { get; private set; }

    public bool IsStaff => Actor == ActorType.Staff;
    public bool IsBusiness => Actor == ActorType.Business;

    internal void SetAnonymous(Guid tenantId, string slug) =>
        Set(tenantId, slug, ActorType.None, null, null, null, null, null);

    internal void SetStaff(Guid tenantId, string slug, Guid staffId, StaffRole role, string displayName, string tokenHash) =>
        Set(tenantId, slug, ActorType.Staff, staffId, role, displayName, null, tokenHash);

    internal void SetBusiness(Guid tenantId, string slug, Guid accountId, string tokenHash) =>
        Set(tenantId, slug, ActorType.Business, null, null, null, accountId, tokenHash);

    private void Set(Guid tenantId, string slug, ActorType actor, Guid? staffId, StaffRole? role,
                     string? displayName, Guid? accountId, string? tokenHash)
    {
        if (IsEstablished) throw new InvalidOperationException("Session context is set once per request.");
        TenantId = tenantId;
        TenantSlug = slug;
        Actor = actor;
        StaffId = staffId;
        StaffRole = role;
        StaffDisplayName = displayName;
        AccountId = accountId;
        SessionTokenHash = tokenHash;
        IsEstablished = true;
    }
}
