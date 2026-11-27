// GET /staff/businesses/{id}: one business record for staff, and the way to invite its owner to claim it.
//
// The page is server-rendered (the details, read as the signed-in staff member under row-level security, with a business.read audit row
// exactly as GET /api/staff/businesses/{id} writes). The one action, "Send claim invitation", is a script call to W1.1c's endpoint,
// POST /api/staff/businesses/{id}/claim-invitations, so the role gate, the throttle, the token and the mail are all that endpoint's. The
// button is offered only when the endpoint is served here (the surface check), the record is unclaimed with a contact email, and the
// signed-in member is a reviewer or admin: a hidden button is a courtesy, the endpoint decides.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Web;

namespace Portico.Api.Pages.Staff;

public sealed class BusinessModel : StaffPageModel
{
    public sealed record Row(
        Guid Id, string LegalName, string? Dba, string? BusinessType, string? ContactName, string? ContactEmail, string? ContactPhone,
        string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? Website,
        string Status, string Source, bool Claimed);

    public Row? Business { get; private set; }
    public bool InviteServed { get; private set; }
    public bool CanInvite => InviteServed && Business is { Claimed: false, ContactEmail.Length: > 0 } && Role is { } r && r >= StaffRole.Reviewer;
    public string? WhyNotInvite { get; private set; }

    /// <summary>"outbox", "email" or "unknown": how the registered mailer delivers an invitation, so the page says only what is true.</summary>
    public string Delivery { get; private set; } = "unknown";
    public bool Foreign { get; private set; }
    public bool Throttled { get; private set; }
    public string? Wait { get; private set; }

    public async Task<IActionResult> OnGetAsync(string id)
    {
        if (!TenantResolved) return NotFound();
        // This GET writes an audit row (business.read), so it gets what the API's reads get: a request that another site made is refused BEFORE
        // anything is read or audited (a page on a hostile sibling tenant's host cannot fill the audit log with a staff member's reads), and the
        // per-staff ceiling counts the request.
        if (SameOriginWrites.CheckOrigin(Request) is not null)
        {
            Foreign = true;                                                                // still a 403, but a page that says what happened and where to go
            return PageWithStatus(StatusCodes.Status403Forbidden);
        }
        if (!await HasStaffSessionAsync()) return Redirect($"/staff/sign-in?next={Uri.EscapeDataString(Request.Path.Value ?? "/staff/submissions")}");
        Shell = SignedInShell();
        var limiter = HttpContext.RequestServices.GetRequiredService<Portico.Api.Infrastructure.Http.StaffRequestLimiter>();
        if (!limiter.TryAcquire(StaffId!.Value, out var retryAfter))
        {
            Throttled = true;
            Wait = WaitWords.For(retryAfter);
            Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return PageWithStatus(StatusCodes.Status429TooManyRequests);
        }
        if (!Guid.TryParse(id, out var businessId)) return PageWithStatus(StatusCodes.Status404NotFound);

        var db = HttpContext.RequestServices.GetRequiredService<RequestDb>();
        var ct = HttpContext.RequestAborted;
        Business = await db.QuerySingleOrDefaultAsync<Row>("""
            select id, legal_name, dba, business_type, contact_name, contact_email::text as contact_email, contact_phone,
                   address_line1, address_line2, city, state, postal_code, website, status, source, account_id is not null as claimed
            from business where id = @businessId
            """, new { businessId }, ct);
        if (Business is null) return PageWithStatus(StatusCodes.Status404NotFound);
        await HttpContext.RequestServices.GetRequiredService<AuditWriter>()
            .WriteAsync("business.read", "business", businessId, actor: AuditWriter.Actor.Staff(StaffId!.Value), ct: ct);

        InviteServed = Serves("POST", "/api/staff/businesses/{id}/claim-invitations");
        Delivery = HttpContext.RequestServices.GetRequiredService<Portico.Api.Infrastructure.Mail.IClaimMailer>().Delivery switch
        {
            Portico.Api.Infrastructure.Mail.ClaimDelivery.Outbox => "outbox",
            Portico.Api.Infrastructure.Mail.ClaimDelivery.Email => "email",
            _ => "unknown",
        };
        WhyNotInvite = !InviteServed ? null
            : Business.Claimed ? "This business has already claimed its record."
            : string.IsNullOrWhiteSpace(Business.ContactEmail) ? "There is no contact email on record, so there is nowhere to send an invitation."
            : Role < StaffRole.Reviewer ? "Reviewers and administrators can send invitations."
            : null;
        return Page();
    }
}
