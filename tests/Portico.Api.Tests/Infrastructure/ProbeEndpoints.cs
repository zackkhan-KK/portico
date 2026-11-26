// Test-only endpoint module. The skeleton ships exactly one real endpoint
// (GET /api/staff/businesses, min role staff_viewer), so the role gate is proven
// against a probe that requires staff_reviewer, registered only in the test host
// through the same IEndpointModule seam real modules use.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;

namespace Portico.Api.Tests.Infrastructure;

public sealed class ProbeEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/staff/_probe")
            .MapGet("/reviewer", () => Results.Ok(new { ok = true }))
            .RequireStaff(StaffRole.Reviewer);
    }
}
