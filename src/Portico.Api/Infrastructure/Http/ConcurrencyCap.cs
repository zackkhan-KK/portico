// PILOT-READINESS gap 18: a per-client cap on requests IN FLIGHT, early in the pipeline.
//
// WHY. The body guard stops a slow client costing a database connection; it does not stop many requests from one client costing
// sockets, threads and memory (and, on W2's public routes, everything those routes do). This caps how many requests one client may
// have in flight AT ONCE. Over the cap is 429 retry_later with Retry-After, answered here: the request never reaches the body guard, a
// database connection or an endpoint, and its body is not read (on HTTP/1.x the response says Connection: close, so the server drops the
// connection instead of draining a body it was never going to use; HTTP/2 has no such header and none is sent).
//
// WHERE. Right after the exception handler (and after forwarded headers, so the client is the real one), before RequestBodyGuardMiddleware.
//
// HOW BIG. The session middleware opens a database connection for every admitted request, so the budget is a FRACTION of the app pool
// (PoolDefaults.AppMaxPoolSize, 40): /api defaults to a quarter of it (10), /register (the public pages) to twice that (20, half of the pool).
// One client can therefore never take the whole pool with a default configuration. Raising the pool in the connection string does NOT raise
// these numbers: raise Http:Concurrency:PerClient on purpose. A whole office behind one NAT address shares ONE budget; that is the trade
// (a deployment with such users sets a higher PerClient, and the pool, together).
//   Http:Concurrency:PerClient       the budget of every capped prefix without its own limit (default: a quarter of the app pool)
//   Http:Concurrency:Limits:<prefix> a limit for one prefix (default for /register when the prefixes are not configured: twice PerClient)
//   Http:Concurrency:Prefixes        the capped prefixes, matched on whole path segments, case-insensitively (default /api and /register)
// The client's in-flight count is shared across all prefixes; each prefix admits a request only while the count is BELOW its own limit.
// A malformed value refuses to start. The longest matching prefix decides.
//
// WHO IS "ONE CLIENT". Connection.RemoteIpAddress: the TCP peer. IPv4 is keyed by address, IPv6 by its /64 (one subscriber holds a whole
// /64, so per-address keys would hand one host 2^64 free budgets), IPv4-mapped IPv6 is the IPv4 client. This is exactly the key the sign-in
// limiter uses (AuthRateLimiter.NormalizeIp), and the same rule as W2's IpHasher.Network: one rule, three users. A listener that is not TCP
// (a Unix socket) has no peer address, so every client would share ONE key: the host refuses to start on one (TcpListenerGuard).
//
// BEHIND A PROXY. By default X-Forwarded-For is IGNORED (any client can send it). It is believed only from proxies named in
// Http:TrustedProxies (addresses and CIDR ranges); a malformed entry, "*", an empty one, or a range broader than /8 (IPv4) or /32 (IPv6)
// refuses to start (a range that trusts a large part of the internet is a wildcard). Http:ForwardedHeaders:ForwardLimit (default 1, at most 10)
// is the number of trusted hops: with ONE proxy in front, the right-most address is the client; with a chain of N trusted proxies set N, or the
// client is taken to be an inner proxy and a whole organisation shares one budget. Nothing is trusted by default, so a deployment behind a
// load balancer MUST set the list, or every client shares the balancer's budget.
//
// SINGLE INSTANCE. The counts are in memory: each instance counts for itself, so with N instances the real cap is N times this. Recorded as a
// deployment requirement in PILOT-READINESS gap 9a, the same as the invitation throttle.
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Infrastructure.Http;

public static class ClientNetwork
{
    /// <summary>The key one client is counted under: the address (IPv4), the /64 (IPv6), or "unknown" when there is no peer address.</summary>
    public static string Key(IPAddress? address) => AuthRateLimiter.NormalizeIp(address?.ToString());
}

public sealed class ConcurrencyCapMiddleware
{
    /// <summary>A quarter of the app pool: the default budget for /api.</summary>
    public const int DefaultApiPerClient = PoolDefaults.AppMaxPoolSize / 4;
    private static readonly string[] DefaultPrefixes = ["/api", "/register"];
    private const string RetryAfterSeconds = "1";

    private readonly RequestDelegate _next;
    private readonly (string Prefix, int Limit)[] _budgets;   // longest prefix first
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _inFlight = new();

    public ConcurrencyCapMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next = next;
        var raw = config["Http:Concurrency:PerClient"];
        var perClient = raw is null ? DefaultApiPerClient : PositiveInt(raw, "Http:Concurrency:PerClient");

        var configured = config.GetSection("Http:Concurrency:Prefixes").GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToArray();
        foreach (var prefix in configured)
            if (!prefix.StartsWith('/') || prefix.TrimEnd('/').Length == 0)
                throw new InvalidOperationException($"Http:Concurrency:Prefixes entry '{prefix}' must start with '/' and name a path (\"/\" would cap the whole site: list the prefixes you mean).");
        var prefixes = (configured.Length > 0 ? configured : DefaultPrefixes).Select(p => p.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in config.GetSection("Http:Concurrency:Limits").GetChildren())
        {
            var key = child.Key.TrimEnd('/');
            limits[key] = PositiveInt(child.Value, $"Http:Concurrency:Limits:{child.Key}");
            if (!prefixes.Contains(key, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Http:Concurrency:Limits:{child.Key} names a prefix that is not capped (Http:Concurrency:Prefixes is {string.Join(", ", prefixes)}).");
        }

        _budgets = [.. prefixes
            .Select(p => (Prefix: p, Limit: limits.TryGetValue(p, out var own) ? own : configured.Length == 0 && p.Equals("/register", StringComparison.OrdinalIgnoreCase) ? 2 * perClient : perClient))
            .OrderByDescending(b => b.Prefix.Length)];
    }

    private static int PositiveInt(string? value, string setting) =>
        int.TryParse(value, out var n) && n >= 1 ? n : throw new InvalidOperationException($"{setting} = '{value}' is not allowed: a whole number of at least 1.");

    /// <summary>The per-client limit that applies to this path, or null when the path is not capped. Whole path segments, case-insensitive, longest prefix wins.</summary>
    public int? LimitFor(PathString path)
    {
        foreach (var (prefix, limit) in _budgets)
            if (path.StartsWithSegments(prefix)) return limit;
        return null;
    }

    /// <summary>RED STUB (round 2): the global in-flight ceiling for a path, or null.</summary>
    public int? GlobalLimitFor(PathString path) => null;

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (LimitFor(ctx.Request.Path) is not { } limit)
        {
            await _next(ctx);
            return;
        }

        var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);
        bool admitted;
        lock (_gate)
        {
            var count = _inFlight.GetValueOrDefault(key);
            admitted = count < limit;
            if (admitted) _inFlight[key] = count + 1;
        }
        if (!admitted)
        {
            ctx.Response.Headers.RetryAfter = RetryAfterSeconds;
            // HTTP/1.x only: do not drain a body this request was never going to use. Connection is a connection-specific header that HTTP/2 forbids.
            if (HttpProtocol.IsHttp10(ctx.Request.Protocol) || HttpProtocol.IsHttp11(ctx.Request.Protocol)) ctx.Response.Headers.Connection = "close";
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

/// <summary>
/// Refuses to start when the server listens on a socket that is not TCP: such a connection has no peer address, so every client would share one
/// per-client cap key (and one sign-in limiter key). Run behind a proxy on TCP and name the proxy in Http:TrustedProxies instead.
/// </summary>
public sealed class TcpListenerGuard(IServer server, IConfiguration config) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Kestrel lists in IServerAddressesFeature the URLs it was given as URLs; endpoints configured in code are not listed there, and endpoints in
        // the Kestrel configuration section are named by their Url. Look at all three places a Unix socket or named pipe can be asked for.
        var asked = (server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [])
            .Concat((config["urls"] ?? config["Urls"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Concat(config.GetSection("Kestrel:Endpoints").GetChildren().Select(e => e["Url"]).Where(u => !string.IsNullOrWhiteSpace(u))!);
        var notTcp = asked
            .Where(a => a.Contains("://unix:", StringComparison.OrdinalIgnoreCase) || a.Contains("://pipe:", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (notTcp.Count > 0)
            throw new InvalidOperationException($"The server listens on a socket that is not TCP ({string.Join(", ", notTcp)}): a client has no peer address there, so every client would share ONE per-client cap key. Listen on TCP and name the proxy in Http:TrustedProxies.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class TrustedProxies
{
    /// <summary>One trusted hop: with a single proxy in front, the right-most X-Forwarded-For address is the client.</summary>
    public const int DefaultForwardLimit = 1;
    public const int MaxForwardLimit = 10;
    private const int MinIPv4Prefix = 8;
    private const int MinIPv6Prefix = 32;

    /// <summary>
    /// Adds the framework's forwarded-headers middleware ONLY when Http:TrustedProxies names at least one proxy, and then only for those proxies
    /// (the framework's own default of "trust loopback" is cleared). Refuses to start on a malformed or overly broad entry.
    /// </summary>
    public static IApplicationBuilder UsePorticoForwardedHeaders(this IApplicationBuilder app, IConfiguration config)
    {
        var limitText = config["Http:ForwardedHeaders:ForwardLimit"];
        var forwardLimit = DefaultForwardLimit;
        if (limitText is not null && !(int.TryParse(limitText, out forwardLimit) && forwardLimit is >= 1 and <= MaxForwardLimit))
            throw new InvalidOperationException($"Http:ForwardedHeaders:ForwardLimit = '{limitText}' is not allowed: the number of trusted proxy hops, from 1 to {MaxForwardLimit}.");

        var entries = config.GetSection("Http:TrustedProxies").GetChildren().ToList();
        if (entries.Count == 0) return app;

        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor, ForwardLimit = forwardLimit, RequireHeaderSymmetry = false };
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
                System.Net.IPNetwork range;
                try { range = new System.Net.IPNetwork(network, length); }
                catch (ArgumentException) { throw new InvalidOperationException(bad + " The address has bits set beyond the prefix length."); }
                if (EffectiveIPv4Prefix(network, length) < MinIPv4Prefix || (network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && length < MinIPv6Prefix))
                    throw new InvalidOperationException($"Http:TrustedProxies:{entry.Key} = '{value}' is too broad: a range trusts every address in it to say who the client is. IPv4 ranges must be /{MinIPv4Prefix} or narrower, IPv6 /{MinIPv6Prefix} or narrower (and an IPv6 range may not take in the IPv4 internet through the IPv4-mapped space).");
                options.KnownIPNetworks.Add(range);
            }
        }
        return app.UseForwardedHeaders(options);
    }

    /// <summary>The IPv4 prefix length a range is equivalent to: itself for IPv4, the length minus 96 for the IPv4-mapped space, and 0 for an IPv6 range that takes in ALL of it. 32 when the range does not touch the IPv4-mapped space at all.</summary>
    private static int EffectiveIPv4Prefix(IPAddress network, int length)
    {
        if (network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) return length;
        var bytes = network.GetAddressBytes();
        // The IPv4-mapped space is ::ffff:0:0/96: eighty zero bits, then sixteen one bits. Compare the range with it over the shorter of the two prefixes.
        for (var bit = 0; bit < Math.Min(length, 96); bit++)
        {
            var expected = bit >= 80 ? 1 : 0;
            if (((bytes[bit / 8] >> (7 - bit % 8)) & 1) != expected) return 32;   // disjoint from the IPv4-mapped space
        }
        return length >= 96 ? length - 96 : 0;
    }
}

/// <summary>RED STUB (round 2): refuses a non-IP endpoint at bind time.</summary>
public static class KestrelTcpOnly
{
    public static void Apply(KestrelServerOptions options) { }
}

/// <summary>RED STUB (round 2): a Production warning when Http:TrustedProxies is empty.</summary>
public sealed class TrustedProxiesAdvisory(IConfiguration config, IHostEnvironment env, ILogger<TrustedProxiesAdvisory> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
