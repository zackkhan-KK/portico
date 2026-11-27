// POST /api/staff/businesses/{id}/claim-invitations, reviewer or admin.
//
// The database decides who may invite and for what (token_issue, migration 010): the inviting staff
// member comes from the verified session context, must be active and a reviewer or above, and the business
// must be in this tenant, unclaimed, and have a contact email. The token is bound to that email, replaces
// any open invitation for the business, and is audited (claim.invited) inside the function.
//
// The raw token is generated here, hashed before it reaches Postgres, and then exists only in the message
// handed to IClaimMailer. The response carries the expiry and nothing else.
//
// Mail is queued before the request commits: a failing mailer throws, the transaction rolls back, and the
// caller sees a 500 rather than an invitation that was never queued. (If the COMMIT itself fails after a
// successful queue, the link in the outbox names a token that does not exist, which is harmless.)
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
    private sealed record Issued(DateTime ExpiresAt, string Email);

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/staff/businesses/{id}/claim-invitations")
            .MapPost("", CreateAsync)
            .RequireStaff(StaffRole.Reviewer);
    }

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "No such business record.");

    private static async Task<IResult> CreateAsync(
        string id, HttpContext ctx, RequestDb db, SessionContext session, IClaimMailer mailer, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFound();

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Issued? issued;
        try
        {
            issued = await db.QuerySingleOrDefaultAsync<Issued>(
                "select expires_at, email::text as email from token_issue(@tenantId, 'claim_invitation', @hash, @businessId, null)",
                new { tenantId = session.TenantId, hash = TokenHash.Of(token), businessId }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InsufficientPrivilege or PostgresErrorCodes.InvalidParameterValue)
        {
            await db.RollbackAndRestartAsync(ct);
            return ex.MessageText switch
            {
                "insufficient_role" => ApiErrors.Forbidden(),
                "not_authenticated" => ApiErrors.Unauthenticated(),
                "claim_not_available" => NotFound(),   // not in this tenant, already claimed, or no contact email: not distinguished
                _ => throw,
            };
        }
        if (issued is null) return NotFound();

        // The name for the message is read as the staff actor (row-level security scopes it to the tenant).
        var legalName = await db.ExecuteScalarAsync<string>(
            "select legal_name from business where id = @businessId", new { businessId }, ct) ?? "your business";
        var link = $"https://{ctx.Request.Host}/account/claim?token={Uri.EscapeDataString(token)}";

        await mailer.SendAsync(new ClaimInvitationMessage(
            session.TenantSlug, businessId, issued.Email, legalName, link, new DateTimeOffset(DateTime.SpecifyKind(issued.ExpiresAt, DateTimeKind.Utc))), ct);

        return Results.Json(new { expires_at = DateTime.SpecifyKind(issued.ExpiresAt, DateTimeKind.Utc) }, statusCode: StatusCodes.Status202Accepted);
    }
}
