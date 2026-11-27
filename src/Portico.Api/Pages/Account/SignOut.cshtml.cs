// POST /account/sign-out: ends the session on the server (session_revoke), so a copied cookie is dead too, clears the cookie, and goes
// to sign-in. A GET does nothing (a link, an image or a prefetch must not sign anyone out).
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Features.Auth;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Web;

namespace Portico.Api.Pages.Account;

[RequestSizeLimit(BusinessPageModel.PostLimitBytes)]
[RequestTooLargeGuard(BusinessPageModel.PostLimitBytes)]
public sealed class SignOutModel : BusinessPageModel
{
    public IActionResult OnGet() => StatusCode(StatusCodes.Status405MethodNotAllowed);

    public async Task<IActionResult> OnPostAsync()
    {
        if (!TenantResolved) return NotFound();
        var ct = HttpContext.RequestAborted;
        await IdentifyAsync();   // the revoke runs as the session's own actor, exactly as it does behind the API's middleware
        var audit = HttpContext.RequestServices.GetRequiredService<AuditWriter>();
        var result = await StaffAuthEndpoints.LogoutAsync(HttpContext, Db, audit, Session, ct);
        if (result is not Microsoft.AspNetCore.Http.HttpResults.NoContent) return StatusCode(StatusCodes.Status403Forbidden);
        return SeeOther("/account/sign-in");
    }
}
