// Staff sign-in: password (Argon2id), then mandatory TOTP.
//
//   POST /api/auth/staff/login       { email, password } -> 200 + pending-MFA cookie, or 401
//   POST /api/auth/staff/mfa/verify  { code }            -> 204 + staff session cookie, or 401
//
// Enumeration: unknown account, wrong password, wrong tenant, suspended and
// locked all return the same 401 body, set no cookie, and pay for one Argon2id
// verification, so neither the body nor the timing says whether the account exists.
//
// Lockout: 10 failures (password or TOTP) inside 15 minutes locks the account for
// 15 minutes. The schema has failed_logins and locked_until but no per-failure
// timestamps, so the sliding window is counted from this account's own
// login_attempt rows (record_login_attempt, 005); the lock itself is persisted by
// record_staff_login_failure (007), which does its own counting.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Auth/AuthService.cs
// (LoginAsync: lockout check before password verification, failure counter,
// lockout audit) and AuthChallengeTokenCodec.cs (a purpose-bound, short-lived
// pending-MFA credential separate from the session). Changed: KynexOne's lockout is
// a fixed counter reset only on success; Portico's is a true 15-minute window. The
// pending credential is a separate data-protected cookie scheme, not a dotted token.
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Auth;

public sealed class StaffAuthEndpoints : IEndpointModule
{
    public const int MaxFailures = 10;
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan PendingMfaLifetime = TimeSpan.FromMinutes(5);

    private const int MaxEmailLength = 320;
    private const int MaxPasswordLength = 1024;

    public sealed record LoginRequest(string? Email, string? Password);
    public sealed record VerifyRequest(string? Code);

    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapApiGroup("/api/auth/staff");
        group.MapPost("/login", LoginAsync);
        group.MapPost("/mfa/verify", VerifyAsync);
    }

    private sealed record StaffAuthRow(
        Guid Id, string PasswordHash, string Status, DateTime? LockedUntil, string? MfaSecret, DateTime? MfaEnrolledAt);

    private static IResult InvalidCredentials() =>
        ApiErrors.Of(StatusCodes.Status401Unauthorized, "invalid_credentials", "Email or password is incorrect.");

    private static IResult InvalidCode() =>
        ApiErrors.Of(StatusCodes.Status401Unauthorized, "invalid_code", "That code is not valid. Try the current code.");

    // Sign-in runs before any actor exists, so staff_user is read only through the
    // resolve_staff_login definer function (migration 005); a direct SELECT sees nothing.
    private static Task<StaffAuthRow?> ResolveAsync(RequestDb db, Guid tenantId, string email, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<StaffAuthRow>("""
            select id, password_hash, status, locked_until, mfa_secret, mfa_enrolled_at
            from resolve_staff_login(@tenantId, @email::citext)
            """, new { tenantId, email }, ct);

    private static async Task<IResult> LoginAsync(
        LoginRequest body, HttpContext ctx, RequestDb db, AuditWriter audit, SessionContext session,
        IPasswordHasher hasher, DummyPasswordHash dummy, CancellationToken ct)
    {
        var email = body.Email?.Trim() ?? "";
        var password = body.Password ?? "";
        if (email.Length is 0 or > MaxEmailLength || password.Length is 0 or > MaxPasswordLength)
        {
            hasher.Verify(password.Length <= MaxPasswordLength ? password : "", dummy.Value);
            return InvalidCredentials();
        }

        // The definer function is scoped to the host's tenant; credentials from another tenant are simply not found.
        var user = await ResolveAsync(db, session.TenantId, email, ct);

        if (user is null)
        {
            hasher.Verify(password, dummy.Value);
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, null, "auth.login_failed", "unknown_account", ct);
            return InvalidCredentials();
        }

        var passwordOk = hasher.Verify(password, user.PasswordHash);

        if (user.LockedUntil > DateTime.UtcNow)
        {
            await audit.WriteAuthEventAsync("auth.locked", email, new { reason = "locked" }, ct);
            return InvalidCredentials();
        }

        if (!passwordOk)
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, "auth.login_failed", "wrong_password", ct);
            return InvalidCredentials();
        }

        if (user.Status != "active")
        {
            await audit.WriteAuthEventAsync("auth.login_failed", email, new { reason = "suspended" }, ct);
            return InvalidCredentials();
        }

        // Only reachable with the correct password, so this does not reveal whether an email exists.
        if (user.MfaSecret is null || user.MfaEnrolledAt is null)
        {
            await audit.WriteAuthEventAsync("auth.login_failed", email, new { reason = "mfa_not_enrolled" }, ct);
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
        VerifyRequest body, HttpContext ctx, RequestDb db, AuditWriter audit, SessionContext session,
        TotpService totp, CancellationToken ct)
    {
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

        var user = await ResolveAsync(db, session.TenantId, email, ct);

        if (user is null || user.Id != staffId || user.Status != "active"
            || user.LockedUntil > DateTime.UtcNow || user.MfaSecret is null)
        {
            await ctx.SignOutAsync(AuthSchemes.StaffMfaPending);
            return ApiErrors.Unauthenticated();
        }

        if (!TotpService.Verify(totp.UnprotectSecret(user.MfaSecret), body.Code?.Trim() ?? "", DateTimeOffset.UtcNow))
        {
            await RecordFailureAsync(ctx, db, audit, session.TenantId, email, user.Id, "auth.mfa_failed", "wrong_code", ct);
            return InvalidCode();
        }

        // Password and TOTP are both verified. Only now does this request become the staff actor,
        // exactly as the middleware does from a staff cookie, so the sign-in is audited under the
        // staff policy with a real actor_id and the counters are reset by a plain UPDATE.
        // Never move this above the verification: it would be the bootstrap deadlock reopened.
        await RecordAttemptAsync(ctx, db, session.TenantId, email, succeeded: true, ct);
        await db.ExecuteAsync("select set_config('app.actor_type', 'staff', true)", null, ct);
        await db.ExecuteAsync("""
            update staff_user set failed_logins = 0, locked_until = null, last_login_at = now()
            where id = @id
            """, new { id = user.Id }, ct);
        await audit.WriteAsync("auth.login_succeeded", "staff_user", user.Id,
            actor: AuditWriter.Actor.Staff(user.Id), ct: ct);

        await ctx.SignOutAsync(AuthSchemes.StaffMfaPending);
        var principal = Principal(AuthSchemes.Staff, user.Id, session.TenantId);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(AuthSchemes.AuthTimeClaim,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        await ctx.SignInAsync(AuthSchemes.Staff, principal, new AuthenticationProperties { IsPersistent = false });

        return Results.NoContent();
    }

    /// <summary>Counts through login_attempt via record_login_attempt (005): returns the failures in the last 15 minutes.</summary>
    private static async Task<long> RecordAttemptAsync(HttpContext ctx, RequestDb db, Guid tenantId, string email, bool succeeded, CancellationToken ct) =>
        await db.ExecuteScalarAsync<long>("""
            select record_login_attempt(@tenantId, 'staff', @email::citext, @succeeded, @ip::inet)
            """, new { tenantId, email, succeeded, ip = ctx.Connection.RemoteIpAddress?.ToString() }, ct);

    /// <summary>
    /// Records the failed attempt and audits it. For a known account, record_staff_login_failure (007)
    /// counts the window itself and sets locked_until at MaxFailures; the count is never passed in.
    /// </summary>
    private static async Task RecordFailureAsync(HttpContext ctx,
        RequestDb db, AuditWriter audit, Guid tenantId, string email, Guid? staffId, string action, string reason, CancellationToken ct)
    {
        await RecordAttemptAsync(ctx, db, tenantId, email, succeeded: false, ct);
        await audit.WriteAuthEventAsync(action, email, new { reason }, ct);

        if (staffId is null) return;
        var lockedUntil = await db.ExecuteScalarAsync<DateTime?>(
            "select record_staff_login_failure(@tenantId, @staffId)", new { tenantId, staffId }, ct);
        if (lockedUntil > DateTime.UtcNow)
            await audit.WriteAuthEventAsync("auth.locked", email,
                new { minutes = LockoutDuration.TotalMinutes }, ct);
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
