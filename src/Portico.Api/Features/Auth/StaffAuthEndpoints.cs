// Staff sign-in: password (Argon2id), then mandatory TOTP.
//
//   POST /api/auth/staff/login       { email, password } -> 200 + pending-MFA cookie, or 401
//   POST /api/auth/staff/mfa/verify  { code }            -> 204 + staff session cookie, or 401
//
// Enumeration: unknown account, wrong password, wrong tenant, suspended and
// locked all return the same 401 body, set no cookie, and pay for one Argon2id
// verification, so neither the body nor the timing says whether the account exists.
//
// Before any actor exists (app.actor_type = 'none') staff_user, audit_event and
// login_attempt cannot be touched directly. Everything here goes through the narrow
// security-definer functions of migrations 005-007, and the request only becomes the
// staff actor at the very end, after password AND TOTP have both verified.
//
// Lockout: 10 failures (password or TOTP) inside 15 minutes, and 10 in a row since the
// last successful sign-in, locks the account for 15 minutes. Failures are recorded by
// record_login_attempt (005); record_staff_login_failure (007) counts them itself and
// persists locked_until. begin_staff_login (007) is the first statement of both
// endpoints: it serialises concurrent attempts on one account, so a burst of parallel
// guesses cannot all read "not locked" and each get a free try.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/AuthService.cs
// (LoginAsync: lockout check before password verification, failure counter,
// lockout audit) and AuthChallengeTokenCodec.cs (a purpose-bound, short-lived
// pending-MFA credential separate from the session). Changed: KynexOne's lockout is
// a fixed counter reset only on success; Portico's is a true 15-minute window. The
// pending credential is a separate data-protected cookie scheme, not a dotted token.
using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Auth;

public sealed class StaffAuthEndpoints : IEndpointModule
{
    public static readonly TimeSpan PendingMfaLifetime = TimeSpan.FromMinutes(5);

    private const int MaxEmailLength = 320;
    private const int MaxPasswordLength = 1024;

    public sealed record LoginRequest(string? Email, string? Password);
    public sealed record VerifyRequest(string? Code);

    public void Map(IEndpointRouteBuilder app)
    {
        // Sign-in runs on the portico_auth connection (AuthDb): password, TOTP, lockout counters, audit and
        // session_create in one transaction. Logout and "me" are the request path (portico_app).
        var auth = app.MapAuthApiGroup("/api/auth/staff");
        auth.MapPost("/login", LoginAsync);
        auth.MapPost("/mfa/verify", VerifyAsync);
        app.MapApiGroup("/api/auth/staff").MapPost("/logout", LogoutAsync);

        app.MapApiGroup("/api/staff/me").MapGet("", MeAsync).RequireStaff(StaffRole.Viewer);
    }

    private sealed record StaffAuthRow(
        Guid Id, string PasswordHash, string Status, DateTime? LockedUntil, string? MfaSecret, DateTime? MfaEnrolledAt);

    private static IResult InvalidCredentials() =>
        ApiErrors.Of(StatusCodes.Status401Unauthorized, "invalid_credentials", "Email or password is incorrect.");

    private static IResult InvalidCode() =>
        ApiErrors.Of(StatusCodes.Status401Unauthorized, "invalid_code", "That code is not valid. Try the current code.");

    /// <summary>
    /// Serialises attempts on one account until this request's transaction ends (begin_staff_login, 007).
    /// Must be the first database statement of the endpoint, before any read of the account's state.
    /// </summary>
    private static Task BeginAttemptAsync(AuthDb db, Guid tenantId, string email, CancellationToken ct) =>
        db.ExecuteAsync("select begin_staff_login(@tenantId, @email::citext)", new { tenantId, email }, ct);

    /// <summary>
    /// begin_staff_login waits at most 3 s for the account's lock (migration 008) and then raises 55P03.
    /// That means "another attempt on this account is still in flight", not a server fault: the caller
    /// answers with the same 401 as any failed attempt. The transaction is already aborted at that point, so it is
    /// rolled back and a FRESH one is opened (the baseline context only), and the timeout is audited in it with
    /// <paramref name="action"/> and the reason lock_timeout (no dedicated action: that would be a migration). The audit
    /// write goes through record_auth_event, which takes no account lock, so it cannot time out on the lock that just did.
    /// Nothing the failed attempt did is kept: no login_attempt row, no counter movement.
    /// Returns false when the wait timed out.
    /// </summary>
    private static async Task<bool> TryBeginAttemptAsync(AuthDb db, Guid tenantId, string email, AuthAuditAction action, CancellationToken ct)
    {
        try
        {
            await BeginAttemptAsync(db, tenantId, email, ct);
            return true;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.LockNotAvailable    // 55P03: lock_timeout (008)
                                                       or PostgresErrorCodes.QueryCanceled)       // 57014: statement_timeout, if one is ever set
        {
            await db.RollbackAndRestartAsync(ct);
            await db.Audit.WriteAuthEventAsync(action, email, new { reason = "lock_timeout" }, ct);
            return false;
        }
    }

    private enum StepOutcome { Spent, Replayed, TimedOut }

    /// <summary>
    /// Spends the matched TOTP step (consume_staff_mfa_step, 015). The function waits at most 3 s for the staff row's lock and then raises
    /// 55P03: that is "another transaction holds this account's row", not a replay and not a server fault. As with the account lock in
    /// <see cref="TryBeginAttemptAsync"/>, the aborted transaction is rolled back (so the code is NOT spent) and a fresh one is opened to
    /// audit the timeout with reason lock_timeout; the caller answers with the same 401 as a wrong code and the same code works once the
    /// row is free.
    /// </summary>
    private static async Task<StepOutcome> TrySpendStepAsync(AuthDb db, Guid tenantId, string email, Guid staffId, long step, CancellationToken ct)
    {
        try
        {
            return await db.TryConsumeMfaStepAsync(tenantId, staffId, step, ct) ? StepOutcome.Spent : StepOutcome.Replayed;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.LockNotAvailable    // 55P03: lock_timeout (015)
                                                       or PostgresErrorCodes.QueryCanceled)       // 57014: statement_timeout, if one is ever set
        {
            await db.RollbackAndRestartAsync(ct);
            await db.Audit.WriteAuthEventAsync(AuthAuditAction.MfaFailed, email, new { reason = "lock_timeout" }, ct);
            return StepOutcome.TimedOut;
        }
    }

    // Sign-in runs before any actor exists, so staff_user is read only through the
    // resolve_staff_login definer function (migration 005); a direct SELECT sees nothing.
    private static Task<StaffAuthRow?> ResolveAsync(AuthDb db, Guid tenantId, string email, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<StaffAuthRow>("""
            select id, password_hash, status, locked_until, mfa_secret, mfa_enrolled_at
            from resolve_staff_login(@tenantId, @email::citext)
            """, new { tenantId, email }, ct);

    private static async Task<IResult> LoginAsync(
        LoginRequest body, HttpContext ctx, AuthDb db, SessionContext session,
        IPasswordHasher hasher, DummyPasswordHash dummy, AuthRateLimiter limiter, CancellationToken ct)
    {
        var audit = db.Audit;
        var email = body.Email?.Trim() ?? "";
        var password = body.Password ?? "";
        // An EMPTY or blank password is not rejected here: it is a failed sign-in like any other (the hasher answers false for it, never throws),
        // so it is counted, audited and costs the same hash as a wrong one. Only a malformed email, or a password too long to hash, short-circuits.
        if (email.Length is 0 or > MaxEmailLength || password.Length > MaxPasswordLength)
        {
            hasher.Verify(password.Length <= MaxPasswordLength ? password : "", dummy.Value);
            return InvalidCredentials();
        }
        // The per-email limit counts FAILED sign-ins only (a victim's correct password is never refused because of
        // someone else's bad ones); every rejection below goes through Rejected(), which counts one.
        if (limiter.IsEmailThrottled(session.TenantId, email, out var retryAfter))
            return new RateLimitedResult(retryAfter);
        IResult Rejected() { limiter.RecordEmailFailure(session.TenantId, email); return InvalidCredentials(); }

        // Two short transactions with the Argon2id hash BETWEEN them and no lock held (the same shape as the business sign-in):
        //   1. lock, read the account, commit (the lock is released);
        //   2. verify the password;
        //   3. lock again, RE-READ the account, and only then decide, so a guess in flight when the account locked, or when
        //      its password changed, cannot succeed, and no queued attempt waits for another's hash. The ten-guess bound holds.
        if (!await TryBeginAttemptAsync(db, session.TenantId, email, AuthAuditAction.LoginFailed, ct))
        {
            hasher.Verify(password, dummy.Value);   // same cost as every other rejection
            return Rejected();
        }

        // The definer function is scoped to the host's tenant; credentials from another tenant are simply not found.
        var first = await ResolveAsync(db, session.TenantId, email, ct);
        await db.RestartAsync(ct);

        // A miss costs the same as a hit.
        var passwordOk = hasher.Verify(password, first?.PasswordHash ?? dummy.Value) && first is not null;

        if (!await TryBeginAttemptAsync(db, session.TenantId, email, AuthAuditAction.LoginFailed, ct)) return Rejected();
        var user = await ResolveAsync(db, session.TenantId, email, ct);

        if (user is null || first is null)
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, null, AuthAuditAction.LoginFailed, "unknown_account", ct);
            return Rejected();
        }

        if (user.Id != first.Id || user.PasswordHash != first.PasswordHash)
        {
            // The account changed while the hash ran (a password change, a deletion and re-creation): not a sign-in.
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.LoginFailed, "stale_credentials", ct);
            return Rejected();
        }

        if (user.LockedUntil > DateTime.UtcNow)
        {
            await RecordWhileLockedAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.LoginFailed, ct);
            return Rejected();
        }

        if (!passwordOk)
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.LoginFailed, "wrong_password", ct);
            return Rejected();
        }

        if (user.Status != "active")
        {
            await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason = "suspended" }, ct);
            return Rejected();
        }

        // Only reachable with the correct password, so this does not reveal whether an email exists.
        if (user.MfaSecret is null || user.MfaEnrolledAt is null)
        {
            await audit.WriteAuthEventAsync(AuthAuditAction.LoginFailed, email, new { reason = "mfa_not_enrolled" }, ct);
            return ApiErrors.Of(StatusCodes.Status403Forbidden, "mfa_enrollment_required",
                "Two-step verification must be set up by an administrator before you can sign in.");
        }

        // The email rides in the pending credential because resolve_staff_login looks up by email,
        // and the verify step has no other pre-actor way to find this account.
        var principal = Principal(AuthSchemes.StaffMfaPending, user.Id, session.TenantId);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(ClaimTypes.Email, email));
        await ctx.SignInAsync(AuthSchemes.StaffMfaPending, principal,
            new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow + PendingMfaLifetime });

        return Results.Ok(new { mfa_required = true });
    }

    private static async Task<IResult> VerifyAsync(
        VerifyRequest body, HttpContext ctx, AuthDb db, SessionContext session,
        TotpService totp, CancellationToken ct)
    {
        var audit = db.Audit;
        var pending = await ctx.AuthenticateAsync(AuthSchemes.StaffMfaPending);
        var email = pending.Principal?.FindFirstValue(ClaimTypes.Email);
        if (!pending.Succeeded
            || string.IsNullOrEmpty(email)
            || !Guid.TryParse(pending.Principal!.FindFirstValue(AuthSchemes.StaffIdClaim), out var staffId)
            || !Guid.TryParse(pending.Principal.FindFirstValue(AuthSchemes.TenantIdClaim), out var tenantId)
            || tenantId != session.TenantId)
        {
            return ApiErrors.Unauthenticated();
        }

        // A timeout is not a rejection of the credential, so the pending cookie is left alone (it is audited as an mfa_failed
        // with reason lock_timeout, not as a wrong code, and counts toward nothing).
        if (!await TryBeginAttemptAsync(db, session.TenantId, email, AuthAuditAction.MfaFailed, ct))
            return InvalidCode();

        var user = await ResolveAsync(db, session.TenantId, email, ct);

        // Every rejection of a VALID pending credential is audited with its reason (the audit row is
        // where the difference lives), and answered with the SAME 401 invalid_code and the SAME headers
        // as a wrong code or a lock-wait timeout: no Set-Cookie at all, so the pending cookie simply runs
        // out its own 5 minutes. Whoever holds the password therefore cannot tell "locked", "suspended"
        // or "contended" from "wrong code" by the body, the status or the cookie.
        string? rejection = null;
        if (user is null) rejection = "unknown_account";
        else if (user.Id != staffId) rejection = "identity_mismatch";
        else if (user.Status != "active") rejection = "suspended";
        else if (user.LockedUntil > DateTime.UtcNow) rejection = "locked";
        else if (user.MfaSecret is null) rejection = "mfa_not_enrolled";

        if (rejection is not null)
        {
            if (rejection == "locked")
                await RecordWhileLockedAsync(ctx, db, audit, session.TenantId, email, user!.Id, AuthAuditAction.MfaFailed, ct);
            else
                await audit.WriteAuthEventAsync(AuthAuditAction.MfaFailed, email, new { reason = rejection }, ct);
            return InvalidCode();
        }

        if (!TotpService.TryVerify(totp.UnprotectSecret(user!.MfaSecret!), body.Code?.Trim() ?? "", DateTimeOffset.UtcNow, out var step))
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.MfaFailed, "wrong_code", ct);
            return InvalidCode();
        }

        // A code is one-time. The step it matched is spent by consume_staff_mfa_step (015: a definer function that
        // takes the staff row's lock, refuses a step at or below the last accepted one, and stores it); a refusal is a
        // replay of the same code, or of an older one, and is answered exactly like a wrong code: same 401, same
        // headers, no cookie, counted towards the lockout. It is part of verification, so it comes BEFORE the attempt is
        // recorded as a success, before the request becomes the staff actor, and before any session is issued.
        // EXHAUSTIVE on purpose: a new StepOutcome that is not handled here must fail loudly (a 500), never fall through to a sign-in.
        switch (await TrySpendStepAsync(db, session.TenantId, email, user.Id, step, ct))
        {
            case StepOutcome.Spent:
                break;
            case StepOutcome.Replayed:
                await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, AuthAuditAction.MfaFailed, "replayed_code", ct);
                return InvalidCode();
            case StepOutcome.TimedOut:
                return InvalidCode();   // already rolled back and audited (lock_timeout): the code was not spent, and counts toward nothing
            default:
                throw new UnreachableException();
        }

        // Password and TOTP are both verified. Only now does this request become the staff actor, which is
        // what lets session_create issue a server-side session for exactly this person (the identity comes
        // from these settings, never from a parameter) and reset the sign-in counters. Never move this
        // above the verification.
        await RecordAttemptAsync(ctx, db, session.TenantId, email, succeeded: true, ct);
        await db.PromoteToVerifiedStaffAsync(user.Id, ct);
        // auth.login_succeeded is written by session_create itself, as this staff member, in this transaction.

        var token = SessionCookie.NewToken();
        await db.ExecuteScalarAsync<Guid>(
            "select session_id from session_create(@tenantId, @hash, @ip::inet, @userAgent, @replace::text)",
            new
            {
                tenantId = session.TenantId,
                hash = SessionCookie.Hash(token),
                ip = ctx.Connection.RemoteIpAddress?.ToString(),
                userAgent = ctx.Request.Headers.UserAgent.ToString(),
                replace = SessionCookie.Read(ctx.Request) is { } presented ? SessionCookie.Hash(presented) : null,   // a fresh sign-in ends the session the browser presented
            }, ct);

        await ctx.SignOutAsync(AuthSchemes.StaffMfaPending);
        SessionCookie.Append(ctx.Response, token);
        return Results.NoContent();
    }

    public sealed record StaffMe(Guid Id, string DisplayName, string Role, string Tenant);

    private static IResult MeAsync(SessionContext session) =>
        Results.Ok(new StaffMe(session.StaffId!.Value, session.StaffDisplayName ?? "", StaffRoles.ToDbValue(session.StaffRole!.Value), session.TenantSlug));

    /// <summary>
    /// Revokes the caller's own session. Idempotent and open to everyone: with no session, or a dead one,
    /// it is still 204 (and the cookie is cleared). It can revoke only the session the cookie names.
    /// </summary>
    internal static async Task<IResult> LogoutAsync(HttpContext ctx, RequestDb db, AuditWriter audit, SessionContext session, CancellationToken ct)
    {
        var token = SessionCookie.Read(ctx.Request);
        if (token is not null)
        {
            var revoked = await db.ExecuteScalarAsync<bool>(
                "select session_revoke(@tenantId, @hash)", new { tenantId = session.TenantId, hash = SessionCookie.Hash(token) }, ct);
            if (revoked) await audit.WriteAuthEventAsync(AuthAuditAction.Logout, null, new { actor = session.IsStaff ? "staff" : "business" }, ct);
        }
        SessionCookie.Clear(ctx.Response);
        return Results.NoContent();
    }

    /// <summary>Records one attempt in login_attempt through record_login_attempt (005).</summary>
    private static Task RecordAttemptAsync(HttpContext ctx, AuthDb db, Guid tenantId, string email, bool succeeded, CancellationToken ct) =>
        db.ExecuteScalarAsync<long>("""
            select record_login_attempt(@tenantId, 'staff', @email::citext, @succeeded, @ip::inet)
            """, new { tenantId, email, succeeded, ip = ctx.Connection.RemoteIpAddress?.ToString() }, ct);

    /// <summary>
    /// An attempt made while the account is locked: recorded and audited as a failure with reason
    /// 'locked'. It makes the SAME database calls as every other rejection (record_login_attempt, the audit row,
    /// record_staff_login_failure), so a locked account does not answer measurably faster than an unlocked one;
    /// the function leaves an active lock exactly as it was (migration 010), so it neither extends it nor writes
    /// auth.locked. This REDUCES the timing difference between the paths; it does not close it.
    /// </summary>
    private static async Task RecordWhileLockedAsync(HttpContext ctx,
        AuthDb db, AuditWriter audit, Guid tenantId, string email, Guid staffId, AuthAuditAction action, CancellationToken ct)
    {
        await RecordAttemptAsync(ctx, db, tenantId, email, succeeded: false, ct);
        await audit.WriteAuthEventAsync(action, email, new { reason = "locked" }, ct);
        await db.ExecuteScalarAsync<DateTime?>("select record_staff_login_failure(@tenantId, @staffId)", new { tenantId, staffId }, ct);
    }

    /// <summary>
    /// Records a failed attempt and audits it. For a known account, record_staff_login_failure (007)
    /// counts the window itself and sets locked_until at the threshold; no count is ever passed in.
    /// auth.locked is written only on the transition into a lock: callers reach here only for an
    /// account that was not locked (and begin_staff_login serialised us), so a locked_until in the
    /// future after the call can only be one this very call just set.
    /// </summary>
    private static async Task RecordFailureAsync(HttpContext ctx,
        AuthDb db, AuditWriter audit, Guid tenantId, string email, Guid? staffId, AuthAuditAction action, string reason, CancellationToken ct)
    {
        await RecordAttemptAsync(ctx, db, tenantId, email, succeeded: false, ct);
        await audit.WriteAuthEventAsync(action, email, new { reason }, ct);

        // An unknown email makes the same database call, against a random id that matches nothing.
        // The function audits auth.locked itself when it newly sets a lock (migration 010).
        await db.ExecuteScalarAsync<DateTime?>(
            "select record_staff_login_failure(@tenantId, @staffId)", new { tenantId, staffId = staffId ?? Guid.NewGuid() }, ct);
    }

    private static ClaimsPrincipal Principal(string scheme, Guid staffId, Guid tenantId) =>
        new(new ClaimsIdentity(
        [
            new Claim(AuthSchemes.StaffIdClaim, staffId.ToString()),
            new Claim(AuthSchemes.TenantIdClaim, tenantId.ToString()),
        ], scheme));
}

/// <summary>A real Argon2id hash of a random secret, verified against when there is no account,
/// so a miss costs the same as a hit.</summary>
public sealed class DummyPasswordHash(IPasswordHasher hasher)
{
    public string Value { get; } = hasher.Hash(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)));
}
