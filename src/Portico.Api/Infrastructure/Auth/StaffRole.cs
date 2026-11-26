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
}

public static class AuthSchemes
{
    /// <summary>Established staff session (after password AND TOTP).</summary>
    public const string Staff = "portico.staff";

    /// <summary>Password verified, TOTP outstanding. Grants nothing except the verify call.</summary>
    public const string StaffMfaPending = "portico.staff.mfa";

    public const string StaffIdClaim = "portico:staff_id";
    public const string TenantIdClaim = "portico:tenant_id";
    public const string AuthTimeClaim = "portico:auth_time";

    /// <summary>Absolute lifetime of a staff session regardless of activity.</summary>
    public static readonly TimeSpan StaffAbsoluteLifetime = TimeSpan.FromHours(8);
}
