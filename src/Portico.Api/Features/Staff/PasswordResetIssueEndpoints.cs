// A business owner forgot the password (PILOT-READINESS gap 25), staff-assisted. Design: docs/design/gap25-business-password-reset.md.
//
//   POST /api/staff/businesses/{id}/password-resets   staff_admin only. 202 { expires_at } and NOTHING else.
//   GET  /api/staff/businesses/{id}/password-resets   staff_admin only. 200 { reset_last_sent_at } (null when no link was ever made),
//                                                     so the page can show the cooldown without a failed click.
//
// The owner's half (look-up and choosing the new password) is BusinessPasswordResetEndpoints.
//
// POST runs on the portico_auth connection (AuthDb): token_issue is executable by that role alone, so a compromise of the request path
// cannot mint a reset link (which is an account takeover). The database decides who may issue and for what (migration 014): the staff
// member comes from the context AuthDb established from this request's own session, must be active and a staff_admin, and the business
// must be in this tenant with an active, verified account. EVERY other case is one refusal, so the endpoint's only "cannot" answer is
// one 404 (an unknown id, another tenant's business, no account yet, an unverified or suspended account, a malformed id): the caller
// learns nothing about which. The throttle says 429 retry_later with Retry-After, decided BEFORE token_issue so a refusal never retires
// the link already out.
//
// The raw token is generated here, hashed before it reaches Postgres, and then exists only in the message handed to IClaimMailer. The
// response carries the expiry and nothing else, so STAFF NEVER SEE THE LINK. The message goes to the address token_issue BOUND and
// returned from the rows it locked: the account's SIGN-IN address, never the business contact address.
//
// MAIL BEFORE COMMIT, deliberately, exactly as for claim invitations (ClaimInvitationEndpoints, review W1.1c round 1 item 10): if the mailer
// throws, the request rolls back (no token, no auth.password_reset_requested row, the previous link is not retired), the throttle slot
// is given back, and the caller sees a 500 and can try again at once. Nothing is reported as sent that was not queued.
using System.Security.Cryptography;
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

/// <summary>
/// The cooldown and the hourly cap for password-reset links: <see cref="InvitationThrottle"/>'s code with its OWN counters and its own
/// settings (PasswordResets:PerBusinessCooldownSeconds, default 600; PasswordResets:PerStaffPerHour, default 30). One instance, in memory:
/// the deployment requirement of InvitationThrottle applies (one API instance until a shared store exists, PILOT-READINESS gap 9).
/// </summary>
public class PasswordResetThrottle(IConfiguration config, TimeProvider clock) : InvitationThrottle(config, clock, "PasswordResets");   // not sealed: a test counts how often the route reaches it

public sealed class PasswordResetIssueEndpoints : IEndpointModule
{
    private sealed record Issued(Guid TokenId, DateTime ExpiresAt, string Email, string LegalName);
    private sealed record Status(DateTime? ResetLastSentAt, string Address);

    public void Map(IEndpointRouteBuilder app)
    {
        var issue = app.MapAuthApiGroup("/api/staff/businesses/{id}/password-resets");   // portico_auth: token_issue is its alone
        issue.MapPost("", CreateAsync).RequireStaff(StaffRole.Admin);
        app.MapApiGroup("/api/staff/businesses/{id}/password-resets").MapGet("", StatusAsync).RequireStaff(StaffRole.Admin);   // a plain read on the request path
    }

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "A reset link cannot be sent for this record.");

    private static async Task<IResult> StatusAsync(string id, RequestDb db, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFound();
        // No tenant filter: row-level security scopes the reads to this tenant, so another tenant's business is simply not there.
        // The SAME "can a link be sent?" rule as token_issue (an account that is active and has verified its address), so this answers 404 exactly where
        // the send does and a business that cannot be sent to never has an address read out. The address is the account's SIGN-IN address (the one the
        // mail goes to, and the one the staff confirmation names before sending), never the business contact address. Admin only (RequireStaff).
        var status = await db.QuerySingleOrDefaultAsync<Status>("""
            select (select max(t.created_at) from auth_token t where t.account_id = a.id and t.purpose = 'password_reset') as reset_last_sent_at,
                   a.email::text as address
            from business b
            join business_account a on a.id = b.account_id
            where b.id = @businessId and a.status = 'active' and a.email_verified_at is not null
            """, new { businessId }, ct);
        if (status is null) return NotFound();
        return Results.Ok(new
        {
            reset_last_sent_at = status.ResetLastSentAt is { } at ? (DateTime?)DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
            address = status.Address,
        });
    }

    private static async Task<IResult> CreateAsync(
        string id, HttpContext ctx, AuthDb db, SessionContext session, IClaimMailer mailer, PublicUrls urls, PasswordResetThrottle throttle, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFound();

        // Throttle first, before token_issue: a refusal must not retire the link already out. A slot is held only by an attempt that ends in a
        // sent link, and is given back otherwise.
        if (session.StaffId is not { } staffId) return ApiErrors.Unauthenticated();
        var acquisition = throttle.TryAcquire(session.TenantId, staffId, businessId);
        if (acquisition.Slot is not { } slot)
            return ApiErrors.RetryLater(ctx, acquisition.RetryAfter, "A reset link was sent for this business recently. Try again later.");
        var sent = false;
        try
        {
            var result = await IssueAndSendAsync(businessId, db, session, mailer, urls, ct);
            // The mail is in the outbox: the owner now holds a link to this token. From here the commit must not depend on the client staying
            // connected (see ClaimInvitationEndpoints). The slot is kept ONLY if that commit succeeds.
            if (result.Sent) await db.CommitAsync(CancellationToken.None);
            sent = result.Sent;
            return result.Response;
        }
        finally
        {
            if (!sent) throttle.Release(slot);
        }
    }

    private static async Task<(IResult Response, bool Sent)> IssueAndSendAsync(
        Guid businessId, AuthDb db, SessionContext session, IClaimMailer mailer, PublicUrls urls, CancellationToken ct)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Issued? issued;
        try
        {
            issued = await db.QuerySingleOrDefaultAsync<Issued>(
                "select token_id, expires_at, email::text as email, legal_name from token_issue(@tenantId, 'password_reset', @hash, @businessId, null)",
                new { tenantId = session.TenantId, hash = TokenHash.Of(token), businessId }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.InvalidParameterValue
                                           && ex.MessageText is "insufficient_role" or "not_authenticated" or "reset_not_available")
        {
            await db.RollbackAndRestartAsync(ct);   // the failed call aborted the transaction
            return (ex.MessageText switch
            {
                "insufficient_role" => ApiErrors.Forbidden(),
                "not_authenticated" => ApiErrors.Unauthenticated(),
                _ => NotFound(),   // not in this tenant, no account, account not active: not distinguished
            }, false);
        }
        if (issued is null) return (NotFound(), false);

        var expires = DateTime.SpecifyKind(issued.ExpiresAt, DateTimeKind.Utc);
        var link = urls.ResetLink(session.TenantSlug, token);   // configured host, never the request's
        // No cancellation from here: the token row exists, so the owner must be told even if the client has gone (see CreateAsync).
        await mailer.SendAsync(
            new PasswordResetMessage(session.TenantSlug, session.TenantName, session.SupportEmail, session.SupportPhone, businessId, issued.Email, link, new DateTimeOffset(expires)),
            CancellationToken.None);

        return (Results.Json(new { expires_at = expires }, statusCode: StatusCodes.Status202Accepted), true);
    }
}
