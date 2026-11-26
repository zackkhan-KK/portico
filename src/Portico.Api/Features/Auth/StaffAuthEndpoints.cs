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
// auth.staff.*_failed audit rows since its last successful sign-in. The staff_user
// row is locked FOR UPDATE first so concurrent attempts are counted serially.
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

    private static async Task<IResult> LoginAsync(
        LoginRequest body, HttpContext ctx, RequestDb db, AuditWriter audit,
        IPasswordHasher hasher, DummyPasswordHash dummy, CancellationToken ct)
    {
        var email = body.Email?.Trim() ?? "";
        var password = body.Password ?? "";
        if (email.Length is 0 or > MaxEmailLength || password.Length is 0 or > MaxPasswordLength)
        {
            hasher.Verify(password.Length <= MaxPasswordLength ? password : "", dummy.Value);
            return InvalidCredentials();
        }

        // RLS scopes this to the host's tenant; credentials from another tenant are simply not found.
        var user = await db.QuerySingleOrDefaultAsync<StaffAuthRow>("""
            select id, password_hash, status, locked_until, mfa_secret, mfa_enrolled_at
            from staff_user where email = @email::citext
            for update
            """, new { email }, ct);

        if (user is null)
        {
            hasher.Verify(password, dummy.Value);
            await audit.WriteAsync("auth.staff.login_failed", "staff_user", null,
                after: new { reason = "unknown_account" }, actor: AuditWriter.Actor.System, ct: ct);
            return InvalidCredentials();
        }

        var passwordOk = hasher.Verify(password, user.PasswordHash);

        if (user.LockedUntil > DateTime.UtcNow)
        {
            await audit.WriteAsync("auth.staff.login_blocked", "staff_user", user.Id,
                after: new { reason = "locked" }, actor: AuditWriter.Actor.Staff(user.Id), ct: ct);
            return InvalidCredentials();
        }

        if (!passwordOk)
        {
            await RecordFailureAsync(db, audit, user.Id, "auth.staff.login_failed", ct);
            return InvalidCredentials();
        }

        if (user.Status != "active")
        {
            await audit.WriteAsync("auth.staff.login_blocked", "staff_user", user.Id,
                after: new { reason = "suspended" }, actor: AuditWriter.Actor.Staff(user.Id), ct: ct);
            return InvalidCredentials();
        }

        // Only reachable with the correct password, so this does not reveal whether an email exists.
        if (user.MfaSecret is null || user.MfaEnrolledAt is null)
        {
            await audit.WriteAsync("auth.staff.login_blocked", "staff_user", user.Id,
                after: new { reason = "mfa_not_enrolled" }, actor: AuditWriter.Actor.Staff(user.Id), ct: ct);
            return ApiErrors.Of(StatusCodes.Status403Forbidden, "mfa_enrollment_required",
                "Two-step verification must be set up by an administrator before you can sign in.");
        }

        var session = ctx.RequestServices.GetRequiredService<SessionContext>();
        await ctx.SignInAsync(AuthSchemes.StaffMfaPending, Principal(AuthSchemes.StaffMfaPending, user.Id, session.TenantId),
            new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow + PendingMfaLifetime });

        return Results.Ok(new { mfa_required = true });
    }

    private static async Task<IResult> VerifyAsync(
        VerifyRequest body, HttpContext ctx, RequestDb db, AuditWriter audit, SessionContext session,
        TotpService totp, CancellationToken ct)
    {
        var pending = await ctx.AuthenticateAsync(AuthSchemes.StaffMfaPending);
        if (!pending.Succeeded
            || !Guid.TryParse(pending.Principal.FindFirstValue(AuthSchemes.StaffIdClaim), out var staffId)
            || !Guid.TryParse(pending.Principal.FindFirstValue(AuthSchemes.TenantIdClaim), out var tenantId)
            || tenantId != session.TenantId)
        {
            return ApiErrors.Unauthenticated();
        }

        var user = await db.QuerySingleOrDefaultAsync<StaffAuthRow>("""
            select id, password_hash, status, locked_until, mfa_secret, mfa_enrolled_at
            from staff_user where id = @staffId
            for update
            """, new { staffId }, ct);

        if (user is null || user.Status != "active" || user.LockedUntil > DateTime.UtcNow || user.MfaSecret is null)
        {
            await ctx.SignOutAsync(AuthSchemes.StaffMfaPending);
            return ApiErrors.Unauthenticated();
        }

        if (!TotpService.Verify(totp.UnprotectSecret(user.MfaSecret), body.Code?.Trim() ?? "", DateTimeOffset.UtcNow))
        {
            await RecordFailureAsync(db, audit, user.Id, "auth.staff.mfa_failed", ct);
            return InvalidCode();
        }

        await db.ExecuteAsync("""
            update staff_user set failed_logins = 0, locked_until = null, last_login_at = now()
            where id = @id
            """, new { id = user.Id }, ct);
        await audit.WriteAsync("auth.staff.signed_in", "staff_user", user.Id,
            actor: AuditWriter.Actor.Staff(user.Id), ct: ct);

        await ctx.SignOutAsync(AuthSchemes.StaffMfaPending);
        var principal = Principal(AuthSchemes.Staff, user.Id, session.TenantId);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(AuthSchemes.AuthTimeClaim,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        await ctx.SignInAsync(AuthSchemes.Staff, principal, new AuthenticationProperties { IsPersistent = false });

        return Results.NoContent();
    }

    /// <summary>Audits the failure, then locks the account if the window now holds MaxFailures.</summary>
    private static async Task RecordFailureAsync(RequestDb db, AuditWriter audit, Guid staffId, string action, CancellationToken ct)
    {
        await audit.WriteAsync(action, "staff_user", staffId, actor: AuditWriter.Actor.Staff(staffId), ct: ct);

        var failures = await db.ExecuteScalarAsync<int>("""
            select count(*)::int from audit_event a
            join staff_user u on u.id = a.entity_id
            where a.entity_type = 'staff_user' and a.entity_id = @staffId
              and a.action in ('auth.staff.login_failed', 'auth.staff.mfa_failed')
              and a.created_at > greatest(now() - @window, coalesce(u.last_login_at, '-infinity'))
            """, new { staffId, window = FailureWindow }, ct);

        await db.ExecuteAsync("""
            update staff_user
            set failed_logins = @failures,
                locked_until  = case when @failures >= @max then now() + @lockout else locked_until end
            where id = @staffId
            """, new { staffId, failures, max = MaxFailures, lockout = LockoutDuration }, ct);

        if (failures >= MaxFailures)
        {
            await audit.WriteAsync("auth.staff.locked", "staff_user", staffId,
                after: new { failures, minutes = LockoutDuration.TotalMinutes }, actor: AuditWriter.Actor.System, ct: ct);
        }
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
