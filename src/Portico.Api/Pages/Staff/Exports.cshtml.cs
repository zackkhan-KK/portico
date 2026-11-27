// GET /staff/exports: request a full export of the organisation's data, and download a finished one.
//
// THE SURFACE CHECK. This page is a front for the export endpoints (W5.1): until POST /api/staff/exports is served by this app the page
// does not exist (404), so nothing offers an export that would fail, and the flow that needs it stays ledgered as waiting. Once served:
//   * any staff member sees the list of exports and their state;
//   * only an administrator is offered the request form and the Download links (the endpoints are admin-only; this is a courtesy).
// Download is a plain GET link, /api/staff/exports/{id}/download, so it works without script. The list and the request are script calls
// to the API, with all four states said (loading, empty, error, populated); a polite live region says each outcome.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Web;

namespace Portico.Api.Pages.Staff;

public sealed class ExportsModel : StaffPageModel
{
    public bool CanRequest => Role == StaffRole.Admin;

    public async Task<IActionResult> OnGetAsync()
    {
        if (!TenantResolved) return NotFound();
        if (!Serves("POST", "/api/staff/exports")) return NotFound();
        if (!await HasStaffSessionAsync()) return Redirect("/staff/sign-in?next=" + Uri.EscapeDataString("/staff/exports"));
        Shell = SignedInShell();
        return Page();
    }
}
