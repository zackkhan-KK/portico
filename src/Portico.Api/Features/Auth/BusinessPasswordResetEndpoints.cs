// The owner's half of the password reset (PILOT-READINESS gap 25). The staff half, which makes and mails the link, is
// Features/Staff/PasswordResetIssueEndpoints.
//
//   POST /api/auth/business/password-reset/verify    { token }             -> 200 { valid: true }, or 400 (no token at all), or 410 reset_token_invalid
//   POST /api/auth/business/password-reset/complete  { token, password }   -> 204 (NO session is issued), or 400, or 410 reset_token_invalid
//
// Both are anonymous: the link IS the credential. Like the claim endpoints they are never cached and never leak a Referer
// (MapAuthApiGroup), and they sit under /api/auth, so the per-IP limiter of every auth endpoint covers them before any database work.
//
//   * One answer for every dead link. Unknown, malformed (but present), expired, used, replaced by a newer link, made in another
//     tenant, and a link whose account changed since it was made (address, password, suspended) are the same 410, the same body.
//   * verify consumes nothing (a mail scanner that opens the link does not spend it) and names nothing: no address, no business.
//   * complete checks the link FIRST (a dead link is a 410 whatever the password), then the password against the account's own policy
//     (BusinessAuthEndpoints.MinNewPasswordLength .. MaxPasswordLength: 12 to 1,024 characters), then hashes (no lock held), then calls
//     reset_business_password, which burns the link, sets the password, clears the lock, revokes EVERY session of the account (the one in
//     this browser included) and audits, in this one transaction. No session is issued: the owner signs in with the new password.
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Auth;

public sealed class BusinessPasswordResetEndpoints : IEndpointModule
{
    private const int MaxTokenLength = 256;

    public sealed record VerifyRequest(string? Token);
    public sealed record CompleteRequest(string? Token, string? Password);

    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapAuthApiGroup("/api/auth/business/password-reset");
        group.MapPost("/verify", VerifyAsync);
        group.MapPost("/complete", CompleteAsync);
    }

    /// <summary>
    /// The database errors from reset_business_password that mean "this link cannot be used now" and get the one answer, Gone(): the link died between the
    /// look-up and the reset (token_invalid), the reset lost a race with a use of the same account (a deadlock), or it could not get the account's sign-in lock
    /// within reset_business_password's lock_timeout (55P03), or was cancelled (57014, statement_timeout if one is ever set). Nothing was changed in any of
    /// these, so the link is still good and the owner can try it again; the answer is still the one Gone() and never a 500.
    /// </summary>
    internal static bool TheLinkIsGone(PostgresException ex) =>
        (ex.SqlState == PostgresErrorCodes.InvalidParameterValue && ex.MessageText == "token_invalid")
        || ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled;

    private static IResult Gone() =>
        ApiErrors.Of(StatusCodes.Status410Gone, "reset_token_invalid", "This link has expired or has already been used.");

    /// <summary>true when the link is still good; false (the transaction restarted) when it is not, whatever the reason.</summary>
    private static async Task<bool> LinkIsGoodAsync(AuthDb db, Guid tenantId, string tokenHash, CancellationToken ct)
    {
        try
        {
            return await db.ExecuteScalarAsync<bool>(
                "select account_exists from token_consume(@tenantId, 'password_reset', @tokenHash, false)", new { tenantId, tokenHash }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            await db.RollbackAndRestartAsync(ct);
            return false;
        }
    }

    private static async Task<IResult> VerifyAsync(HttpRequest request, AuthDb db, SessionContext session, CancellationToken ct)
    {
        var body = await ApiBody.ReadAsync<VerifyRequest>(request, ct);
        if (body?.Token is not { Length: > 0 and <= MaxTokenLength } token)
            return ApiBody.Invalid("token", "A reset link is required.");

        return await LinkIsGoodAsync(db, session.TenantId, TokenHash.Of(token), ct) ? Results.Ok(new { valid = true }) : Gone();
    }

    private static async Task<IResult> CompleteAsync(HttpRequest request, HttpContext ctx, AuthDb db, SessionContext session, IPasswordHasher hasher, CancellationToken ct)
    {
        var body = await ApiBody.ReadAsync<CompleteRequest>(request, ct);
        if (body?.Token is not { Length: > 0 and <= MaxTokenLength } token)
            return ApiBody.Invalid("token", "A reset link is required.");
        var tokenHash = TokenHash.Of(token);

        // 1. The link, before anything else, so a dead link is a 410 for everybody and the password is never judged for it.
        if (!await LinkIsGoodAsync(db, session.TenantId, tokenHash, ct)) return Gone();

        // 2. The account's own password policy (one place: BusinessAuthEndpoints).
        var password = body.Password ?? "";
        if (password.Length == 0) return ApiBody.Invalid("password", "Enter a new password.");
        if (password.Length < BusinessAuthEndpoints.MinNewPasswordLength)
            return ApiBody.Invalid("password", $"Use at least {BusinessAuthEndpoints.MinNewPasswordLength} characters.");
        if (password.Length > BusinessAuthEndpoints.MaxPasswordLength)
            return ApiBody.Invalid("password", $"Use no more than {BusinessAuthEndpoints.MaxPasswordLength:N0} characters.");

        // 3. The hash is made here, with no lock held, and the database never sees the password.
        var passwordHash = hasher.Hash(password);
        try
        {
            await db.ExecuteScalarAsync<Guid>(
                "select reset_business_password(@tenantId, @tokenHash, @passwordHash, @ip::inet, @userAgent)",
                new
                {
                    tenantId = session.TenantId, tokenHash, passwordHash,
                    ip = ctx.Connection.RemoteIpAddress?.ToString(),                 // the TCP peer, as session_create gets it (forwarded headers only from a configured proxy)
                    userAgent = ctx.Request.Headers.UserAgent.ToString(),            // cut to 512 characters by the function
                }, ct);
        }
        catch (PostgresException ex) when (TheLinkIsGone(ex))
        {
            // The link died between the look-up and here (a second use of it won the race, a newer link replaced it, the account changed):
            // the same single answer. A deadlock would mean a concurrent use of the same account; the loser is told the same.
            await db.RollbackAndRestartAsync(ct);
            return Gone();
        }
        return Results.NoContent();
    }
}
