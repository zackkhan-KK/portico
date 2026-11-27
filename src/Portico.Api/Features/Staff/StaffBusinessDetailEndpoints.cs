// GET /api/staff/businesses/{id}: one business record, min role staff_viewer (api/openapi.yaml).
//
// No tenant filter: row-level security on business scopes the read, so another tenant's id is simply not there
// and reads as 404, identical to an id that never existed. A staff READ of a business record writes a
// business.read audit row in the request transaction, so if the audit insert fails nothing is returned.
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Features.Staff;

public sealed class StaffBusinessDetailEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/staff/businesses")
            .MapGet("/{id}", GetAsync)
            .RequireStaff(StaffRole.Viewer);
    }

    private static async Task<IResult> GetAsync(string id, RequestDb db, AuditWriter audit, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFound();

        var row = await db.QuerySingleOrDefaultAsync<StaffBusinessesEndpoints.BusinessSummary>("""
            select id, legal_name, dba, business_type, naics,
                   contact_name, contact_email::text as contact_email, contact_phone,
                   address_line1, address_line2, city, state, postal_code,
                   website, status, source, account_id is not null as claimed,
                   created_at, updated_at
            from business
            where id = @id
            """, new { id = businessId }, ct);
        if (row is null) return NotFound();

        await audit.WriteAsync("business.read", "business", businessId, ct: ct);
        return Results.Ok(row);
    }

    private static IResult NotFound() =>
        ApiErrors.Of(StatusCodes.Status404NotFound, "not_found", "There is no such business record.");
}
