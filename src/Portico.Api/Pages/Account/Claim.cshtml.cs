// GET and POST /account/claim?token=...: the page a claim invitation links to. It works with no script.
//
//   GET   names the business the link is for (and consumes nothing), then offers the one thing that fits: a new password to create the
//         account (the link proves control of the mailbox), a sign-in first when that mailbox already has an account, or an "add to my
//         account" button when a business is already signed in.
//   POST  completes the claim through the same code as POST /api/auth/business/claim/complete (BusinessPageAuth).
//
// The link IS the credential: the page is never cached and never leaks the address in a Referer. A dead link (unknown, expired,
// used, or missing) is one answer, 410, that names nothing.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Features.Auth;
using Portico.Api.Web;

namespace Portico.Api.Pages.Account;

public enum ClaimState { Gone, SignInFirst, NewAccount, AddToAccount, Busy }

[RequestSizeLimit(BusinessPageModel.PostLimitBytes)]
[RequestTooLargeGuard(BusinessPageModel.PostLimitBytes)]
public sealed class ClaimModel(BusinessPageAuth auth) : BusinessPageModel
{
    public ClaimState State { get; private set; } = ClaimState.Gone;
    /// <summary>How long a throttled visitor is asked to wait, in words ("2 minutes"), when the server said.</summary>
    public string? Wait { get; private set; }
    public string Token { get; private set; } = "";
    public string LegalName { get; private set; } = "";
    public string? Error { get; private set; }
    public string? PasswordError { get; private set; }
    public string? ConfirmError { get; private set; }

    public string SignInHref => "/account/sign-in?next=" + Uri.EscapeDataString("/account/claim?token=" + Token);

    public async Task<IActionResult> OnGetAsync(string? token)
    {
        if (!TenantResolved) return NotFound();
        Hold();
        Token = token ?? "";
        var signedIn = await IdentifyAsync();
        await Db.CommitAndReleaseAsync(HttpContext.RequestAborted);   // portico_app's connection goes back to the pool before the auth connection is taken
        await LookUpAsync(signedIn);
        return Result();
    }

    public async Task<IActionResult> OnPostAsync(string? token)
    {
        if (!TenantResolved) return NotFound();
        Hold();
        var ct = HttpContext.RequestAborted;
        var form = Request.HasFormContentType ? await Request.ReadFormAsync(ct) : null;
        Token = form?["token"].ToString() is { Length: > 0 } fromForm ? fromForm : token ?? "";
        var password = form?["password"].ToString() ?? "";
        var confirm = form?["password_confirm"].ToString() ?? "";
        var signedIn = await IdentifyAsync();
        await Db.CommitAndReleaseAsync(ct);   // not held while the password is hashed: with the auth connection that would be two slots for one request

        // The two things only this page can know are checked before the claim runs, so the claim (which uses its connection once) runs once.
        if (!signedIn && (password != confirm || password.Length < BusinessAuthEndpoints.MinNewPasswordLength))
        {
            await LookUpAsync(signedIn);
            if (State == ClaimState.NewAccount)
            {
                if (password.Length < BusinessAuthEndpoints.MinNewPasswordLength)
                    PasswordError = $"Use at least {BusinessAuthEndpoints.MinNewPasswordLength} characters.";
                else
                    ConfirmError = "The two passwords are not the same. Type the new password again in both boxes.";
                Error = "Your account was not created.";
                return PageWithStatus(StatusCodes.Status400BadRequest);
            }
            return Result();
        }

        var outcome = await auth.CompleteClaimAsync(HttpContext, Token, signedIn ? null : password, signedIn, ct);
        if (outcome.Ok) return SeeOther("/account");
        switch (outcome.Code)
        {
            case "claim_token_invalid":
                State = ClaimState.Gone;
                return Result();
            case "sign_in_required":
                State = ClaimState.SignInFirst;
                return Page();
            case "unauthenticated":
                return SeeOther(SignInHref);
            case "claim_account_not_eligible":
                State = ClaimState.AddToAccount;
                Error = outcome.Message;
                return PageWithStatus(StatusCodes.Status403Forbidden);
            default:
                State = signedIn ? ClaimState.AddToAccount : ClaimState.NewAccount;
                if (outcome.Fields is { } fields && fields.TryGetValue("password", out var why)) PasswordError = why;
                if (outcome.RetryAfterSeconds is { } waitSeconds) Wait = WaitWords.For(waitSeconds);
                Error = outcome.Status == StatusCodes.Status429TooManyRequests
                    ? (Wait is null ? "Too many attempts. Wait a moment, then try again." : $"Too many attempts. Wait {Wait}, then try again.")
                    : "Your account was not created. Nothing was changed. Try again.";
                if (outcome.RetryAfterSeconds is { } wait) Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return PageWithStatus(outcome.Status);
        }
    }

    private async Task LookUpAsync(bool signedIn)
    {
        var (view, retry) = await auth.LookUpClaimAsync(HttpContext, Token, HttpContext.RequestAborted);
        if (retry is not null)
        {
            State = ClaimState.Busy;
            Wait = WaitWords.For(retry.Value);
            Response.Headers.RetryAfter = retry.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return;
        }
        if (view is null) { State = ClaimState.Gone; return; }
        LegalName = view.LegalName;
        State = signedIn ? ClaimState.AddToAccount : view.AccountExists ? ClaimState.SignInFirst : ClaimState.NewAccount;
    }

    private IActionResult Result() => State switch
    {
        ClaimState.Gone => PageWithStatus(StatusCodes.Status410Gone),
        ClaimState.Busy => PageWithStatus(StatusCodes.Status429TooManyRequests),
        _ => Page(),
    };

    /// <summary>The link is the credential: never kept, never sent along as a Referer.</summary>
    private void Hold()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}
