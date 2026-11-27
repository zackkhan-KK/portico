// POST /api/auth/staff/logout: end the browser's staff session.
//
// The cookie is cleared and an auth.logout event is recorded for the tenant (through record_auth_event, the same
// closed-list definer function sign-in uses, with the staff id in the detail and no email).
//
// LIMIT: staff sessions are stateless cookies, so this cannot revoke a copy of the cookie someone already took. The
// cookie still expires at the absolute lifetime and stops working at once if the staff member is suspended.
// Server-side revocation needs app_session wired into sign-in, which belongs to the authentication workstream.
//
// It is a separate module from StaffAuthEndpoints so that file, which owns sign-in, is not touched.
using Microsoft.AspNetCore.Authentication;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Features.Auth;

public sealed class StaffLogoutEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/auth/staff")
            .MapPost("/logout", LogoutAsync)
            .RequireStaff(StaffRole.Viewer);
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, AuditWriter audit, SessionContext session, CancellationToken ct)
    {
        // A page on a sibling tenant's host can make a browser send this cookie here. Signing a person out is a write,
        // so it must say it came from this origin; the check is the origin half only, because the console's button sends no body.
        if (SameOriginWrites.CheckOrigin(http.Request) is { } refused) return refused;
        await audit.WriteAuthEventAsync(AuthAuditAction.Logout, email: null, detail: new { staff_id = session.StaffId }, ct);
        await http.SignOutAsync(AuthSchemes.Staff);
        http.Response.Headers.CacheControl = "no-store";
        return Results.NoContent();
    }
}
