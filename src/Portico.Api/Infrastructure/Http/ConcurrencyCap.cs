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
// HOW BIG (round 2). The session middleware opens a database connection for every admitted request, so every budget is a FRACTION of the app pool
// (PoolDefaults.AppMaxPoolSize, 40), and one client can never take it all:
//     /api, /account, /staff     a quarter of the pool (10)            Http:Concurrency:PerClient   (/account and /staff: W8 F3, the pages that hold two pool slots during Argon2)
//     /register                  a FIXED 4                             (not a share of PerClient: it is a public page set)
//     /api/public/submissions    a FIXED 2 (the upload POST)           (under /api; it takes the lower limit)
//   Http:Concurrency:Limits:<path>  sets the limit of any path under a capped prefix (the longest matching path decides).
//   Http:Concurrency:Prefixes       ADDS capped prefixes to /api, /register, /account and /staff; it can never remove them (a configured list that replaced the
//                                   defaults would un-cap the whole API by omission). Whole path segments, case-insensitive; "/" is refused.
//   Http:Concurrency:AllowAbovePool a limit ABOVE the app pool (the connection string's "Maximum Pool Size", else 40) refuses to start unless this
//                                   is true: one client could otherwise hold every connection. Raising the pool does NOT raise the numbers above.
//   A whole office behind one NAT address shares ONE budget (raise PerClient and the pool together). A client's in-flight count is shared across
//   all prefixes; a path admits a request only while the count is BELOW its own limit.
//
// GLOBAL UPLOAD CEILING (round 2). Http:Concurrency:GlobalLimits:<path> (default 16 for /api/public/submissions) caps the requests IN FLIGHT to that
// path across ALL clients. Over it is 503 temporarily_unavailable with Retry-After, not 429: the client did nothing wrong, the service is full (many
// clients, each inside its own budget, can still add up to more uploads than the host can scan and store). The per-client check comes first: a
// client over its own budget is told so (429); a shed request takes no per-client slot.
//
// PATHS (round 2). The path is canonicalised first: doubled slashes collapse ("//api/x" is "/api/x"), so a leading slash cannot slip a request past a
// prefix the router would still serve.
//
// WHO IS "ONE CLIENT". Connection.RemoteIpAddress: the TCP peer. IPv4 is keyed by address, IPv6 by its /64 (one subscriber holds a whole
// /64, so per-address keys would hand one host 2^64 free budgets), IPv4-mapped IPv6 is the IPv4 client. This is exactly the key the sign-in
// limiter uses (AuthRateLimiter.NormalizeIp), and the same rule as W2's IpHasher.Network: one rule, three users. A listener that is not TCP
// (a Unix socket, a named pipe, a file handle: ListenHandle and systemd-activated sockets included) has no peer address, so every client would share ONE
// key: TcpOnlyListenerFactory refuses to bind one, however it was asked for (see its comment for why it is a listener factory and not an endpoint default).
//
// BEHIND A PROXY. By default X-Forwarded-For is IGNORED (any client can send it). It is believed only from proxies named in
// Http:TrustedProxies (addresses and CIDR ranges). Refused at start: a malformed entry, "*", an empty one; any range that overlaps the IPv6
// TRANSITION mechanisms (2001::/32 Teredo, 2002::/16 6to4, 64:ff9b::/96 and 64:ff9b:1::/48 NAT64: they embed IPv4 addresses, so trusting one trusts
// whoever can choose those bits); and a PUBLIC range broader than /16 (IPv4) or /48 (IPv6). Private (10/8, 172.16/12, 192.168/16), CGNAT (100.64/10),
// loopback, link-local and unique-local (fc00::/7) space may be as broad as that space itself. Http:ForwardedHeaders:ForwardLimit (default 1, at most
// 10) is the number of trusted hops. Nothing is trusted by default, so a deployment behind a load balancer MUST set the list, or every client shares
// the balancer's budget: Production logs a WARNING at start when the list is empty (TrustedProxiesAdvisory). X-Forwarded-PROTO (gap 24) is believed from the same proxies
// and read the same way, the right-most hop(s) of the list, and only as http or https: behind a TLS-terminating proxy the application sees the scheme the browser used,
// so SameOriginWrites compares the right Origin.
//
// SINGLE INSTANCE. The counts are in memory: each instance counts for itself, so with N instances the real cap is N times this. Recorded as a
// deployment requirement in PILOT-READINESS gap 9a, the same as the invitation throttle.
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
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
    public const int DefaultRegisterPerClient = 4;
    public const int DefaultUploadPerClient = 2;
    public const int DefaultUploadGlobal = 16;
    /// <summary>The upload POST (W2's public submissions, with their attachments).</summary>
    public const string UploadPath = "/api/public/submissions";
    // /account and /staff (W8 F3): the staff and business PAGES hold two pool slots during an Argon2 verification; they take the /api budget like any default prefix.
    private static readonly string[] DefaultPrefixes = ["/api", "/register", "/account", "/staff"];
    private const string RetryAfterSeconds = "1";

    private readonly RequestDelegate _next;
    private readonly (string Prefix, int Limit)[] _budgets;   // longest prefix first
    private readonly (string Prefix, int Limit)[] _global;    // longest prefix first
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _inFlight = new();
    private readonly Dictionary<string, int> _globalInFlight = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrencyCapMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next = next;
        var allowAbovePool = string.Equals(config["Http:Concurrency:AllowAbovePool"], "true", StringComparison.OrdinalIgnoreCase);
        var pool = AppPoolSize(config);
        int Checked(string? value, string setting)
        {
            var n = PositiveInt(value, setting);
            if (n > pool && !allowAbovePool)
                throw new InvalidOperationException($"{setting} = {n} is above the app connection pool ({pool}): one client could hold every database connection. Lower it, raise the pool in the connection string (\"Maximum Pool Size\") together with it, or set Http:Concurrency:AllowAbovePool=true to say that this is deliberate.");
            return n;
        }

        var raw = config["Http:Concurrency:PerClient"];
        var perClient = raw is null ? DefaultApiPerClient : Checked(raw, "Http:Concurrency:PerClient");

        var configured = config.GetSection("Http:Concurrency:Prefixes").GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).ToArray();
        foreach (var prefix in configured)
            if (!prefix.StartsWith('/') || prefix.TrimEnd('/').Length == 0)
                throw new InvalidOperationException($"Http:Concurrency:Prefixes entry '{prefix}' must start with '/' and name a path (\"/\" would cap the whole site: list the prefixes you mean).");
        // The configured prefixes ADD to the defaults: a list that replaced them would un-cap /api and /register by omission.
        var prefixes = DefaultPrefixes.Concat(configured).Select(p => Canonical(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in config.GetSection("Http:Concurrency:Limits").GetChildren())
        {
            var key = Canonical(child.Key);
            limits[key] = Checked(child.Value, $"Http:Concurrency:Limits:{child.Key}");
            if (!prefixes.Any(p => Under(key, p)))
                throw new InvalidOperationException($"Http:Concurrency:Limits:{child.Key} names a path that is not under a capped prefix (the capped prefixes are {string.Join(", ", prefixes)}).");
        }

        var budgets = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in prefixes) budgets[p] = p.Equals("/register", StringComparison.OrdinalIgnoreCase) ? DefaultRegisterPerClient : perClient;
        budgets[UploadPath] = DefaultUploadPerClient;
        foreach (var (key, limit) in limits) budgets[key] = limit;
        _budgets = [.. budgets.Select(b => (b.Key, b.Value)).OrderByDescending(b => b.Key.Length)];

        var global = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [UploadPath] = DefaultUploadGlobal };
        foreach (var child in config.GetSection("Http:Concurrency:GlobalLimits").GetChildren())
            global[Canonical(child.Key)] = PositiveInt(child.Value, $"Http:Concurrency:GlobalLimits:{child.Key}");
        _global = [.. global.Select(g => (g.Key, g.Value)).OrderByDescending(g => g.Key.Length)];
    }

    private static int PositiveInt(string? value, string setting) =>
        int.TryParse(value, out var n) && n >= 1 ? n : throw new InvalidOperationException($"{setting} = '{value}' is not allowed: a whole number of at least 1.");

    /// <summary>The app connection pool: the connection string's "Maximum Pool Size" when it names one, else the default (PoolDefaults).</summary>
    private static int AppPoolSize(IConfiguration config)
    {
        var connectionString = config["ConnectionStrings:App"];
        if (string.IsNullOrWhiteSpace(connectionString)) return PoolDefaults.AppMaxPoolSize;
        try { return new NpgsqlConnectionStringBuilder(PoolDefaults.Apply(connectionString, PoolDefaults.AppMaxPoolSize)).MaxPoolSize; }
        catch (ArgumentException) { return PoolDefaults.AppMaxPoolSize; }
    }

    /// <summary>"/a//b/" is "/a/b": empty segments dropped, no trailing slash. "/" alone is "" (the root).</summary>
    internal static string Canonical(string path) => "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>True when <paramref name="path"/> is <paramref name="prefix"/> or lies beneath it, on whole segments, case-insensitively.</summary>
    internal static bool Under(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The per-client limit that applies to this path, or null when the path is not capped. Canonical path, whole segments, case-insensitive, longest prefix wins.</summary>
    public int? LimitFor(PathString path)
    {
        var canonical = Canonical(path.Value ?? "");
        foreach (var (prefix, limit) in _budgets)
            if (Under(canonical, prefix)) return limit;
        return null;
    }

    /// <summary>The global (all clients) in-flight ceiling for this path, or null when it has none.</summary>
    public int? GlobalLimitFor(PathString path) => GlobalFor(Canonical(path.Value ?? ""))?.Limit;

    private (string Prefix, int Limit)? GlobalFor(string canonical)
    {
        foreach (var g in _global)
            if (Under(canonical, g.Prefix)) return g;
        return null;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (LimitFor(ctx.Request.Path) is not { } limit)
        {
            await _next(ctx);
            return;
        }
        var global = GlobalFor(Canonical(ctx.Request.Path.Value ?? ""));

        var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);
        bool clientFull, shed = false;
        lock (_gate)
        {
            var count = _inFlight.GetValueOrDefault(key);
            clientFull = count >= limit;
            if (!clientFull)
            {
                if (global is { } g && _globalInFlight.GetValueOrDefault(g.Prefix) >= g.Limit) shed = true;   // the service is full, not this client
                else
                {
                    _inFlight[key] = count + 1;
                    if (global is { } taken) _globalInFlight[taken.Prefix] = _globalInFlight.GetValueOrDefault(taken.Prefix) + 1;
                }
            }
        }
        if (clientFull || shed)
        {
            ctx.Response.Headers.RetryAfter = RetryAfterSeconds;
            // HTTP/1.x only: do not drain a body this request was never going to use. Connection is a connection-specific header that HTTP/2 forbids.
            if (HttpProtocol.IsHttp10(ctx.Request.Protocol) || HttpProtocol.IsHttp11(ctx.Request.Protocol)) ctx.Response.Headers.Connection = "close";
            if (shed) await ApiErrors.TemporarilyUnavailable(ctx, "The service is busy with uploads right now. Try again in a moment.", 2).ExecuteAsync(ctx);
            else await ApiErrors.TooManyRequests().ExecuteAsync(ctx);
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
                if (global is { } taken) _globalInFlight[taken.Prefix] = Math.Max(0, _globalInFlight.GetValueOrDefault(taken.Prefix) - 1);
            }
        }
    }
}

/// <summary>
/// Refuses to bind any endpoint that is not an IP endpoint (a Unix socket, a named pipe, a file handle or a systemd-activated socket), however it was asked
/// for: in `urls`, in Kestrel:Endpoints, or in code (`ListenUnixSocket`, `ListenNamedPipe`, `ListenHandle`). Such a connection has no peer address, so every
/// client would share ONE per-client cap key (and one sign-in limiter key).
///
/// WHY A LISTENER FACTORY AND NOT ConfigureEndpointDefaults. On net10 ConfigureEndpointDefaults REPLACES the previous default instead of chaining to it, so a
/// guard written as one is lifted by any later call, and a `ListenUnixSocket` made before it is never seen by it (round 2 closure, security 1). Kestrel asks
/// each registered IConnectionListenerFactory whether it CanBind an endpoint (the most recently registered first): this one says yes to everything that is not
/// an IP endpoint and refuses to bind it, and says no to IP endpoints, which the socket transport then takes as before. Nothing the options do afterwards can
/// remove a registration. A test boots the real host and asserts the registration; another asserts that no source file calls ConfigureEndpointDefaults.
/// </summary>
public sealed class TcpOnlyListenerFactory : IConnectionListenerFactory, IConnectionListenerFactorySelector
{
    public bool CanBind(EndPoint endpoint) => endpoint is not IPEndPoint;

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException($"Kestrel was asked to listen on an endpoint that is not TCP ({endpoint}): a client has no peer address there, so every client would share ONE per-client cap key. Listen on TCP and name the proxy in Http:TrustedProxies.");
}

public static class TcpOnlyListeners
{
    /// <summary>Registers <see cref="TcpOnlyListenerFactory"/> AFTER the transports (registration order matters: the latest wins).</summary>
    public static IServiceCollection AddTcpOnlyListeners(this IServiceCollection services) => services.AddSingleton<IConnectionListenerFactory, TcpOnlyListenerFactory>();
}

/// <summary>A WARNING at start in Production when Http:TrustedProxies is empty: behind a load balancer every client is the balancer, so they would all share one budget.</summary>
public sealed class TrustedProxiesAdvisory(IConfiguration config, IHostEnvironment env, ILogger<TrustedProxiesAdvisory> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (env.IsProduction() && !config.GetSection("Http:TrustedProxies").GetChildren().Any())
            log.LogWarning("Http:TrustedProxies is empty. If this service runs behind a load balancer or reverse proxy, every client is seen as the proxy and they all share ONE concurrency budget, one sign-in limiter key and ONE upload budget of {UploadsPerMinute} per minute (so a few people registering at once would be refused), and the proxy's X-Forwarded-Proto is not believed (every browser write is refused as cross-site). Name the proxies (addresses or CIDR ranges) in Http:TrustedProxies.",
                UploadRateLimitMiddleware.ConfiguredLimit(config));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class TrustedProxies
{
    /// <summary>One trusted hop: with a single proxy in front, the right-most X-Forwarded-For address is the client.</summary>
    public const int DefaultForwardLimit = 1;
    public const int MaxForwardLimit = 10;
    private const int MinPublicIPv4Prefix = 16;
    private const int MinPublicIPv6Prefix = 48;

    // Ranges that may be as broad as themselves: private, CGNAT, loopback, link-local, unique-local.
    private static readonly (string Network, int Length)[] BroadAllowed =
        [("10.0.0.0", 8), ("172.16.0.0", 12), ("192.168.0.0", 16), ("100.64.0.0", 10), ("127.0.0.0", 8), ("169.254.0.0", 16), ("fc00::", 7), ("fe80::", 10), ("::1", 128)];
    // IPv6 transition mechanisms: they embed IPv4 addresses, so a range here trusts whoever can choose those bits.
    private static readonly (string Network, int Length, string Name)[] Transition =
        [("2001::", 32, "Teredo"), ("2002::", 16, "6to4"), ("64:ff9b::", 96, "NAT64"), ("64:ff9b:1::", 48, "local-use NAT64")];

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

        // X-Forwarded-Proto (gap 24) is read from the same trusted proxies and the same right-most hop(s) as X-Forwarded-For: behind a TLS-terminating proxy the application would
        // otherwise see "http" and SameOriginWrites (Origin must equal scheme://host) would refuse every browser write.
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = forwardLimit, RequireHeaderSymmetry = false };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var entry in entries)
        {
            var value = entry.Value?.Trim();
            if (string.IsNullOrEmpty(value) || value == "*")
                throw new InvalidOperationException($"Http:TrustedProxies:{entry.Key} = '{entry.Value}' is not allowed: an address or a CIDR range, never empty and never a wildcard (trusting everyone would let any client choose its own address).");
            var slash = value.IndexOf('/');
            IPAddress address;
            int length;
            if (slash < 0)
            {
                if (!IPAddress.TryParse(value, out address!))
                    throw new InvalidOperationException($"Http:TrustedProxies:{entry.Key} = '{value}' is not an IP address or a CIDR range.");
                length = address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            }
            else
            {
                var bad = $"Http:TrustedProxies:{entry.Key} = '{value}' is not a valid CIDR range (address/prefix length).";
                if (!IPAddress.TryParse(value[..slash], out address!) || !int.TryParse(value[(slash + 1)..], out length)) throw new InvalidOperationException(bad);
                if (length < 0 || length > (address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32)) throw new InvalidOperationException(bad);
                try { _ = new System.Net.IPNetwork(address, length); }
                catch (ArgumentException) { throw new InvalidOperationException(bad + " The address has bits set beyond the prefix length."); }
            }

            var problem = Problem(address, length);
            if (problem is not null) throw new InvalidOperationException($"Http:TrustedProxies:{entry.Key} = '{value}' is not allowed: {problem}");

            if (slash < 0) options.KnownProxies.Add(address);
            else options.KnownIPNetworks.Add(new System.Net.IPNetwork(address, length));
        }
        // The framework accepts any scheme-shaped token from a trusted proxy ("ftp", "javascript"): only http and https are schemes this service serves, so anything else
        // is not believed and the scheme the connection really had stays. (The proxy is trusted to say http or https, not to invent a scheme.)
        app.Use((ctx, next) => { ctx.Items[SchemeBeforeForwarding] = ctx.Request.Scheme; return next(ctx); });
        app.UseForwardedHeaders(options);
        return app.Use((ctx, next) =>
        {
            var scheme = ctx.Request.Scheme;
            // http and https are accepted in any case and are lower case from here on (a proxy may write "HTTPS", and code that compares the scheme exactly must not be surprised)
            if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)) ctx.Request.Scheme = "https";
            else if (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)) ctx.Request.Scheme = "http";
            else ctx.Request.Scheme = ctx.Items[SchemeBeforeForwarding] as string ?? "http";
            return next(ctx);
        });
    }

    private const string SchemeBeforeForwarding = "portico.scheme-before-forwarding";

    /// <summary>Why a trusted range is refused, or null when it is acceptable.</summary>
    internal static string? Problem(IPAddress address, int length)
    {
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // The IPv4-mapped space (::ffff:0:0/96) is IPv4: judge a range inside it as the IPv4 range it spells, and refuse one that takes in all of it.
            var mapped = Bytes("::ffff:0:0");
            if (Covers(bytes, length, mapped, 96) && length < 96) return "it takes in the whole IPv4-mapped space, that is, the IPv4 internet.";
            if (Covers(mapped, 96, bytes, length)) return Problem(new IPAddress(bytes[12..16]), length - 96);

            foreach (var (network, tlength, name) in Transition)
                if (Overlaps(bytes, length, Bytes(network), tlength))
                    return $"it overlaps {network}/{tlength} ({name}), an IPv6 transition mechanism that embeds IPv4 addresses: trusting it trusts whoever chooses those bits.";
        }

        foreach (var (network, blength) in BroadAllowed)
            if (Covers(Bytes(network, address.AddressFamily), blength, bytes, length)) return null;   // inside private, CGNAT, loopback, link-local or unique-local space

        var floor = address.AddressFamily == AddressFamily.InterNetworkV6 ? MinPublicIPv6Prefix : MinPublicIPv4Prefix;
        return length < floor
            ? $"a public range must be /{floor} or narrower (this is /{length}), unless it lies inside private, CGNAT, loopback, link-local or unique-local space: trusting a broad public range trusts a large part of the internet to say who the client is."
            : null;
    }

    private static byte[] Bytes(string address, AddressFamily? family = null)
    {
        var parsed = IPAddress.Parse(address);
        return family == AddressFamily.InterNetwork && parsed.AddressFamily == AddressFamily.InterNetworkV6 ? [] : parsed.GetAddressBytes();
    }

    /// <summary>True when the range <paramref name="outer"/>/<paramref name="outerLength"/> contains the range <paramref name="inner"/>/<paramref name="innerLength"/>.</summary>
    private static bool Covers(byte[] outer, int outerLength, byte[] inner, int innerLength)
    {
        if (outer.Length == 0 || outer.Length != inner.Length || innerLength < outerLength) return false;
        for (var bit = 0; bit < outerLength; bit++)
            if (((outer[bit / 8] >> (7 - bit % 8)) & 1) != ((inner[bit / 8] >> (7 - bit % 8)) & 1)) return false;
        return true;
    }

    private static bool Overlaps(byte[] a, int aLength, byte[] b, int bLength) => Covers(a, aLength, b, bLength) || Covers(b, bLength, a, aLength);
}
