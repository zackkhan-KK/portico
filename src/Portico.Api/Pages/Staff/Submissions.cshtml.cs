// GET /staff/submissions and /staff/submissions/{id}: the split-view review queue (list left, selected
// application right). The same page serves both routes, so a deep link opens the pane for that application.
// The page has no data of its own; staff.js reads /api/staff/submissions with the staff cookie.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Web;

namespace Portico.Api.Pages.Staff;

public sealed class SubmissionsModel : StaffPageModel
{
    /// <summary>The id from the route, passed to the script as text. It is never trusted: the API decides what exists.</summary>
    public string SelectedId { get; private set; } = "";

    public async Task<IActionResult> OnGetAsync(string? id)
    {
        if (!TenantResolved) return NotFound();

        // A visitor with no valid staff session for this tenant goes to sign-in, then back here.
        if (!await HasStaffSessionAsync())
        {
            var back = SignInModel.IsSafeNext(Request.Path.Value) ? Request.Path.Value! : "/staff/submissions";
            return Redirect($"/staff/sign-in?next={Uri.EscapeDataString(back)}");
        }

        SelectedId = id is { Length: <= 64 } ? id : "";
        Shell = SignedInShell();
        return Page();
    }
}
