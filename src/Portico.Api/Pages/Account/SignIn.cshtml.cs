// GET and POST /account/sign-in: the business sign-in page. It works with no script: the form posts to this page, which runs the same
// sign-in as POST /api/auth/business/login (BusinessPageAuth), and a good answer is a 303 to the page the reader asked for.
// A wrong email and a wrong password are one message (no account oracle), a password is never echoed, and where to go next is a path
// on this portal only.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Features.Auth;
using Portico.Api.Web;

namespace Portico.Api.Pages.Account;

[RequestSizeLimit(BusinessPageModel.PostLimitBytes)]
[RequestTooLargeGuard(BusinessPageModel.PostLimitBytes)]
public sealed class SignInModel(BusinessPageAuth auth) : BusinessPageModel
{
    public string Email { get; private set; } = "";
    public string Next { get; private set; } = "/account";
    public string? Error { get; private set; }

    public IActionResult OnGet(string? next)
    {
        if (!TenantResolved) return NotFound();
        NoReferrer();
        Next = SafeNext(next);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!TenantResolved) return NotFound();
        NoReferrer();
        var ct = HttpContext.RequestAborted;
        var form = Request.HasFormContentType ? await Request.ReadFormAsync(ct) : null;
        Email = (form?["email"].ToString() ?? "").Trim();
        Next = SafeNext(form?["next"].ToString());
        var password = form?["password"].ToString() ?? "";

        await Db.CommitAndReleaseAsync(ct);   // nothing of the anonymous transaction is needed; the sign-in has its own connection, and portico_app's goes back to the pool first
        var outcome = await auth.SignInAsync(HttpContext, Email, password, ct);
        if (outcome.Ok) return SeeOther(Next);

        Error = outcome.Code switch
        {
            "invalid_credentials" => "Email or password is incorrect.",
            "email_not_verified" => outcome.Message,
            "rate_limited" => outcome.RetryAfterSeconds is { } w
                ? $"Too many attempts. Wait {WaitWords.For(w)}, then try again."
                : "Too many attempts. Wait a moment, then try again.",
            _ => "We couldn't sign you in. Nothing was changed. Try again.",
        };
        if (outcome.RetryAfterSeconds is { } wait) Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return outcome.Status == StatusCodes.Status429TooManyRequests ? PageWithStatus(StatusCodes.Status429TooManyRequests) : Page();
    }
}
