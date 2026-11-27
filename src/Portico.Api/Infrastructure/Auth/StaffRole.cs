// Staff roles, ordered so "min role" is a comparison. The database values are
// the check constraint on staff_user.role in 001_schema.sql.
namespace Portico.Api.Infrastructure.Auth;

public enum StaffRole
{
    Viewer = 1,
    Reviewer = 2,
    Admin = 3,
}

public static class StaffRoles
{
    public static StaffRole? Parse(string? dbValue) => dbValue switch
    {
        "staff_viewer" => StaffRole.Viewer,
        "staff_reviewer" => StaffRole.Reviewer,
        "staff_admin" => StaffRole.Admin,
        _ => null,
    };

    public static string ToDbValue(StaffRole role) => role switch
    {
        StaffRole.Viewer => "staff_viewer",
        StaffRole.Reviewer => "staff_reviewer",
        StaffRole.Admin => "staff_admin",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, null),
    };
}

public static class AuthSchemes
{
    // Established sessions (staff and business) are NOT an authentication scheme: they are rows in
    // app_session, looked up by SessionContextMiddleware from the __Host-portico-session cookie
    // (Infrastructure/Session/SessionCookie.cs). Only the short-lived MFA-pending credential below
    // is a data-protected cookie.

    /// <summary>Password verified, TOTP outstanding. Grants nothing except the verify call.</summary>
    public const string StaffMfaPending = "portico.staff.mfa";

    public const string StaffIdClaim = "portico:staff_id";
    public const string TenantIdClaim = "portico:tenant_id";
}
