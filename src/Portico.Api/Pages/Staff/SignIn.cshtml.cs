// GET and POST /staff/sign-in: the staff sign-in page. The two steps (password, then TOTP code) are the existing
// POST /api/auth/staff/login and /api/auth/staff/mfa/verify endpoints, called by staff.js; this page adds no
// authentication logic of its own. Nothing here reads or trusts a staff session.
//
// The forms post here, not to a GET, so credentials never reach a URL when the script does not run. OnPost reads
// NOTHING from the request: it only says that sign-in needs JavaScript. It is exempt from the antiforgery token
// because it changes no state and uses no input (a forged POST can do no more than show this message).
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Web;

namespace Portico.Api.Pages.Staff;

[IgnoreAntiforgeryToken]
public sealed class SignInModel : StaffPageModel
{
    /// <summary>Where to go after sign-in: a path under /staff/ only, never an address a link could smuggle in.</summary>
    public string Next { get; private set; } = "/staff/submissions";

    public bool SessionEnded { get; private set; }

    /// <summary>True when a form was submitted without the script: the page says so instead of failing silently.</summary>
    public bool NeedsScript { get; private set; }

    public IActionResult OnGet(string? next, string? reason)
    {
        if (!TenantResolved) return NotFound();
        if (IsSafeNext(next)) Next = next!;
        SessionEnded = reason == "ended";
        return Page();
    }

    public IActionResult OnPost()
    {
        if (!TenantResolved) return NotFound();
        NeedsScript = true;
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
