// GET /staff/sign-in: the staff sign-in page. The two steps (password, then TOTP code) are the existing
// POST /api/auth/staff/login and /api/auth/staff/mfa/verify endpoints, called by staff.js; this page adds
// no authentication logic of its own. Nothing here reads or trusts a staff session.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Web;

namespace Portico.Api.Pages.Staff;

public sealed class SignInModel : StaffPageModel
{
    /// <summary>Where to go after sign-in: a path under /staff/ only, never an address a link could smuggle in.</summary>
    public string Next { get; private set; } = "/staff/submissions";

    public bool SessionEnded { get; private set; }

    public IActionResult OnGet(string? next, string? reason)
    {
        if (!TenantResolved) return NotFound();
        if (IsSafeNext(next)) Next = next!;
        SessionEnded = reason == "ended";
        return Page();
    }

    internal static bool IsSafeNext(string? next) =>
        next is { Length: > 0 and <= 300 }
        && next.StartsWith("/staff/", StringComparison.Ordinal)
        && !next.StartsWith("/staff/sign-in", StringComparison.Ordinal)
        && !next.Contains("//", StringComparison.Ordinal)
        && !next.Contains('\\')
        && next.All(c => c is >= ' ' and not '\u007f');
}
