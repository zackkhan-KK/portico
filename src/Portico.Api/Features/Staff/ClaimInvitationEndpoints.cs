// POST /api/staff/businesses/{id}/claim-invitations, reviewer or admin.
//
// Runs on the portico_auth connection (AuthDb): token_issue is executable by that role alone, so a compromise of the
// request path cannot mint a claim link. The database decides who may invite and for what (migration 010): the
// inviting staff member comes from the context AuthDb established from this request's own session on its own
// connection, must be active and a reviewer or above, and the business must be in this tenant, unclaimed, and have a
// contact email. The business row is locked, any open invitation is retired, the token is bound to that address, and
// claim.invited is audited, all inside the function.
//
// The raw token is generated here, hashed before it reaches Postgres, and then exists only in the message handed to
// IClaimMailer. The response carries the expiry and nothing else. The message goes to the address token_issue BOUND
// and returned from the row it locked, never to one this endpoint reads separately, so there is no window in which
// the link and the address can disagree.
//
// OUTBOX FORMAT (FileOutboxClaimMailer, the only IClaimMailer; W6 reads it in the F2 e2e, W4's invite page calls this endpoint).
// One JSON file per message in the directory Mail:OutboxPath (default: "outbox" under the content root), named
// "<UTC yyyyMMddTHHmmssfff>-<guid>.json", so name order is send order. Fields:
//   to           string    the business contact address the token is bound to (never taken from the request)
//   subject      string    "Claim your business record: <legal name>"
//   text         string    the whole message body; it contains the claim link on its own line:
//                          https://{tenant host}/account/claim?token=<url-escaped one-time token>
//   tenant       string    tenant slug
//   business_id  string    the business id (guid)
//   expires_at   string    ISO 8601, when the link stops working (the same value the 202 response returns)
//   queued_at    string    ISO 8601 with offset, when the file was written
// The token appears in this file and nowhere else (not in the response, the database, the audit log or any log line).
//
// MAIL BEFORE COMMIT, deliberately (review W1.1c round 1, item 10). The message is handed to the mailer after token_issue and
// BEFORE the request commits, so the two failure orders are:
//   - the mailer fails: it throws, the transaction rolls back (no token, no claim.invited row, the previous link is not
//     retired), the throttle slot is given back, and the caller sees a 500 and can try again at once. Nothing is reported
//     as sent that was not.
//   - the COMMIT fails after a successful send: the owner holds a link whose token was never stored. That is harmless: the
//     claim endpoints answer an unknown token exactly as an expired or used one (410 claim_token_invalid, no distinction), so
//     the dead link reveals nothing and grants nothing, and the previous link, whose retirement rolled back with it, still
//     works. The cost is one confusing email and, since the handler already returned, the throttle slot stays used until its
//     10 minute cooldown ends. Rare, bounded and fail-safe.
// The alternative (queue in the transaction, deliver after commit) fails the other way: a committed token whose email never
// went out, with the old link already retired and the business on cooldown, which strands the owner. Fail closed was chosen.
using System.Security.Cryptography;
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Staff;

public sealed class ClaimInvitationEndpoints : IEndpointModule
{
    private sealed record Issued(Guid TokenId, DateTime ExpiresAt, string Email, string LegalName);

    public void Map(IEndpointRouteBuilder app)
    {
        var group = app.MapAuthApiGroup("/api/staff/businesses/{id}/claim-invitations");
        group.MapPost("", CreateAsync).RequireStaff(StaffRole.Reviewer);
    }

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "No such business record.");

    private static async Task<IResult> CreateAsync(
        string id, HttpContext ctx, AuthDb db, SessionContext session, IClaimMailer mailer, PublicUrls urls, InvitationThrottle throttle, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFound();

        // Throttle first, before token_issue: a refusal must not retire the link already out. A caller the database will
        // refuse anyway (not staff, not reviewer) cannot reach here with a valid slot taken: a slot is only held by an attempt
        // that ends in a sent invitation, and is given back otherwise.
        if (session.StaffId is not { } staffId) return ApiErrors.Unauthenticated();
        var acquisition = throttle.TryAcquire(session.TenantId, staffId, businessId);
        if (acquisition.Slot is not { } slot) return ApiErrors.RetryLater(ctx, acquisition.RetryAfter, "Too many invitations just now. Try again later.");
        var sent = false;
        try
        {
            var result = await IssueAndSendAsync(businessId, db, session, mailer, urls, ct);
            // The mail is in the outbox: the owner now holds a link to this token. From here the commit must not depend on the
            // client staying connected. The group's commit uses RequestAborted, and a client that disconnects between the mail
            // and that commit would roll the token back while the link stands (the owner holds a dead link and the previous one
            // is un-retired). Commit now, with no cancellation; the group's later commit is then a no-op.
            // The slot is kept ONLY if that commit succeeds: a failed commit means nothing was invited, so the cooldown must not stand.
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
                "select token_id, expires_at, email::text as email, legal_name from token_issue(@tenantId, 'claim_invitation', @hash, @businessId, null)",
                new { tenantId = session.TenantId, hash = TokenHash.Of(token), businessId }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.InvalidParameterValue
                                           && ex.MessageText is "insufficient_role" or "not_authenticated" or "claim_not_available")
        {
            await db.RollbackAndRestartAsync(ct);   // the failed call aborted the transaction
            return (ex.MessageText switch
            {
                "insufficient_role" => ApiErrors.Forbidden(),
                "not_authenticated" => ApiErrors.Unauthenticated(),
                _ => NotFound(),   // not in this tenant, already claimed, or no contact email: not distinguished
            }, false);
        }
        if (issued is null) return (NotFound(), false);

        var expires = DateTime.SpecifyKind(issued.ExpiresAt, DateTimeKind.Utc);
        var link = urls.ClaimLink(session.TenantSlug, token);   // configured host, never the request's
        // No cancellation from here: the token row exists, so the owner must be told even if the client has gone (see CreateAsync).
        await mailer.SendAsync(
            new ClaimInvitationMessage(session.TenantSlug, businessId, issued.Email, issued.LegalName, link, new DateTimeOffset(expires)), CancellationToken.None);

        return (Results.Json(new { expires_at = expires }, statusCode: StatusCodes.Status202Accepted), true);
    }
}
