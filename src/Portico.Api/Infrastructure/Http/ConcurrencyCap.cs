// PILOT-READINESS gap 18: a per-client cap on requests IN FLIGHT, early in the pipeline.
//
// WHY. The body guard stops a slow client costing a database connection; it does not stop many requests from one client costing
// sockets, threads and memory (and, on W2's public routes, everything those routes do). This caps how many requests one client may
// have in flight AT ONCE. Over the cap is 429 retry_later with Retry-After, answered here: the request never reaches the body guard, a
// database connection or an endpoint, and its body is not read (the response says Connection: close, so the server drops the connection
// instead of draining a body it was never going to use).
//
// WHERE. Right after the exception handler (and after forwarded headers, so the client is the real one), before RequestBodyGuardMiddleware.
//
// WHO IS "ONE CLIENT". Connection.RemoteIpAddress: the TCP peer. IPv4 is keyed by address, IPv6 by its /64 (one subscriber holds a whole
// /64, so per-address keys would hand one host 2^64 free budgets), IPv4-mapped IPv6 is the IPv4 client. This is exactly the key the sign-in
// limiter uses (AuthRateLimiter.NormalizeIp), and the same rule as W2's IpHasher.Network: one rule, three users.
//
// BEHIND A PROXY. By default X-Forwarded-For is IGNORED (any client can send it). It is believed only from proxies named in
// Http:TrustedProxies (addresses and CIDR ranges); a malformed entry, "*" or an empty one refuses to start (W2.2 security finding 12).
// Nothing is trusted by default, so a deployment behind a load balancer MUST set the list, or every client shares the balancer's budget.
//
// SCOPE. Http:Concurrency:Prefixes (default /api and /register): a request is counted against the client's budget if its path is under any of
// them, so /api and W2's /register pages share one budget per client. The prefix list is the whole contract with W2; W2's code is untouched.
// Http:Concurrency:PerClient is the cap (default 64; refusing to start if it is not a positive number).
//
// SINGLE INSTANCE. The counts are in memory: each instance counts for itself, so with N instances the real cap is N times this. Recorded as a
// deployment requirement in PILOT-READINESS gap 9a, the same as the invitation throttle.
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.HttpOverrides;

namespace Portico.Api.Infrastructure.Http;

public static class ClientNetwork
{
    /// <summary>The key one client is counted under: the address (IPv4), the /64 (IPv6), or "unknown" when there is no peer address.</summary>
    public static string Key(IPAddress? address) => AuthRateLimiter.NormalizeIp(address?.ToString());
}

public sealed class ConcurrencyCapMiddleware
{
    public const int DefaultPerClient = 64;
    private static readonly string[] DefaultPrefixes = ["/api", "/register"];

    private readonly RequestDelegate _next;
    private readonly int _cap;
    private readonly string[] _prefixes;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _inFlight = new();

    public ConcurrencyCapMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next = next;
        var raw = config["Http:Concurrency:PerClient"];
        if (raw is null) _cap = DefaultPerClient;
        else if (!int.TryParse(raw, out _cap) || _cap < 1)
            throw new InvalidOperationException($"Http:Concurrency:PerClient = '{raw}' is not allowed: a whole number of at least 1.");

        var configured = config.GetSection("Http:Concurrency:Prefixes").GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.TrimEnd('/')).ToArray();
        foreach (var prefix in configured)
            if (!prefix.StartsWith('/')) throw new InvalidOperationException($"Http:Concurrency:Prefixes entry '{prefix}' must start with '/'.");
        _prefixes = configured.Length > 0 ? configured : DefaultPrefixes;
    }

    /// <summary>RED STUB (round 1): the limit for a path, or null when it is not capped.</summary>
    public int? LimitFor(PathString path) => null;

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (!_prefixes.Any(p => ctx.Request.Path.StartsWithSegments(p)))
        {
            await _next(ctx);
            return;
        }

        var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);
        lock (_gate)
        {
            var count = _inFlight.GetValueOrDefault(key);
            if (count >= _cap) { key = ""; }
            else _inFlight[key] = count + 1;
        }
        if (key.Length == 0)
        {
            ctx.Response.Headers.RetryAfter = "1";
            ctx.Response.Headers.Connection = "close";   // do not drain a body this request was never going to use
            await ApiErrors.TooManyRequests().ExecuteAsync(ctx);
            return;
        }

        try
        {
            await _next(ctx);
        }
        finally
        {
            lock (_gate)
            {
                var left = _inFlight[key] - 1;
                if (left <= 0) _inFlight.Remove(key); else _inFlight[key] = left;
            }
        }
    }
}

public static class TrustedProxies
{
    /// <summary>RED STUB (round 1).</summary>
    public const int DefaultForwardLimit = 0;

    /// <summary>
    /// Adds the framework's forwarded-headers middleware ONLY when Http:TrustedProxies names at least one proxy, and then only for those proxies
    /// (the framework's own default of "trust loopback" is cleared). Refuses to start on a malformed entry.
    /// </summary>
    public static IApplicationBuilder UsePorticoForwardedHeaders(this IApplicationBuilder app, IConfiguration config)
    {
        var entries = config.GetSection("Http:TrustedProxies").GetChildren().ToList();
        if (entries.Count == 0) return app;

        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = 1, RequireHeaderSymmetry = false };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var entry in entries)
        {
            var value = entry.Value?.Trim();
            if (string.IsNullOrEmpty(value) || value == "*")
                throw new InvalidOperationException($"Http:TrustedProxies:{entry.Key} = '{entry.Value}' is not allowed: an address or a CIDR range, never empty and never a wildcard (trusting everyone would let any client choose its own address).");
            var slash = value.IndexOf('/');
            if (slash < 0)
            {
                if (!IPAddress.TryParse(value, out var address))
                    throw new InvalidOperationException($"Http:TrustedProxies:{entry.Key} = '{value}' is not an IP address or a CIDR range.");
                options.KnownProxies.Add(address);
            }
            else
            {
                var bad = $"Http:TrustedProxies:{entry.Key} = '{value}' is not a valid CIDR range (address/prefix length).";
                if (!IPAddress.TryParse(value[..slash], out var network) || !int.TryParse(value[(slash + 1)..], out var length)) throw new InvalidOperationException(bad);
                var max = network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
                if (length < 0 || length > max) throw new InvalidOperationException(bad);
                options.KnownIPNetworks.Add(new System.Net.IPNetwork(network, length));
            }
        }
        return app.UseForwardedHeaders(options);
    }
}

/// <summary>RED STUB (round 1): refuses to start on a listener that is not TCP.</summary>
public sealed class TcpListenerGuard(IServer server) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
