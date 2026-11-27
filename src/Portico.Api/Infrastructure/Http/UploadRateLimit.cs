// W1.1e.2 RED STUB (compile-only): the per-client, per-minute upload rate limit (PILOT-READINESS gap 18, supervisor decision 3). It admits everything.
namespace Portico.Api.Infrastructure.Http;

public sealed class UploadRateLimitMiddleware
{
    public const string Setting = "Http:RateLimits:UploadsPerMinute";
    public const int DefaultPerMinute = 6;
    public const int MaxPerMinute = 1000;

    private readonly RequestDelegate _next;

    public UploadRateLimitMiddleware(RequestDelegate next, IConfiguration config, TimeProvider? clock = null) => _next = next;

    /// <summary>How many clients have a window being tracked (for the test that idle clients are forgotten).</summary>
    public int TrackedClients => 0;

    public Task InvokeAsync(HttpContext ctx) => _next(ctx);
}
