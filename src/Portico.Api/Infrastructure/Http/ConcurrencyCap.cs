// RED STUBS (gap 18, per-IP concurrency cap): each behaves like the absence of the feature, so the tests that pin it fail first.
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Portico.Api.Infrastructure.Http;

public static class ClientNetwork
{
    public static string Key(IPAddress? address) => address?.ToString() ?? "unknown";
}

public sealed class ConcurrencyCapMiddleware(RequestDelegate next, IConfiguration config)
{
    public Task InvokeAsync(HttpContext ctx) => next(ctx);
}

public static class TrustedProxies
{
    public static IApplicationBuilder UsePorticoForwardedHeaders(this IApplicationBuilder app, IConfiguration config) => app;
}
