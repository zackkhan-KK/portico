// A basic fixed-window rate limiter for /api/auth/*: per client IP (a middleware, before any database
// work) and per tenant+email (called by the sign-in handlers once they have parsed the body).
//
// It is deliberately small: in memory, per process, fixed 60 s windows. It slows a guesser down and
// cheapens a flood; it is NOT the lockout (that is per account, in the database, and survives restarts
// and extra instances) and it is not a substitute for a shared limiter at the edge when there is more
// than one instance.
//
// Configuration (appsettings or environment, section RateLimit:Auth):
//   Enabled           true by default.
//   AllowDisable      false by default. See below.
//   PerIpPerMinute    default 60: EVERY /api/auth request from one client (IPv6 keyed by its /64). Max 600 outside Development/Testing.
//   PerEmailPerMinute default 30: FAILED sign-ins per tenant+email. Successes are never counted, so one address's
//                     traffic can never lock the owner's correct password out; the per-account lockout is the
//                     database's, not this. Max 100 outside Development/Testing.
//   MaxKeys           hard cap on tracked keys, default 100000 (overflow shared in 64 shards, not one bucket).
//
// Turning the limiter OFF takes THREE things at once: Enabled=false, AllowDisable=true, and an environment
// that is Development or Testing. Any other combination that has Enabled=false refuses to start, so a test
// override that leaks into a production configuration (or an environment variable set by mistake) cannot
// silently remove the limiter. The client address is the TCP peer (Connection.RemoteIpAddress);
// X-Forwarded-For is never trusted here.
//
// DEPLOYMENT: DO NOT DEPLOY THIS BEHIND A REVERSE PROXY OR LOAD BALANCER until ForwardedHeaders is configured with
// KnownProxies. Behind one, every client's TCP peer is the proxy, so the per-IP limit becomes one shared budget for the
// whole population (a single noisy client locks everyone out) and the audit rows record the proxy's address. Configure
// ForwardedHeaders for the proxies you actually run, never "trust all" (PILOT-READINESS gap 18).
//
// Memory: expired windows are purged by a timer, not on the request path, and the key table has a hard cap.
// Past the cap, a new key does not get its own counter: it shares one of 64 overflow counters per kind (chosen by a hash of
// the key), so a flood of unique addresses or emails cannot grow memory, and costs only the flood's own shard, not every
// honest new client's budget at once.
//
// Emails are keyed the way the database's citext compares them (lower-cased, NOT trimmed), because the
// per-account lock and the lockout use the same comparison; the handlers trim before they get here.
using System.Collections.Concurrent;

namespace Portico.Api.Infrastructure.Http;

public sealed class AuthRateLimiter : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PurgeEvery = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Counter> _counters = new();
    private readonly TimeProvider _time;
    private readonly ITimer? _purger;
    private readonly int _maxKeys;

    public bool Enabled { get; }
    public int PerIpPerMinute { get; }
    public int PerEmailPerMinute { get; }

    /// <summary>Production ceilings: a limit above these is a limiter in name only, so the host refuses to start.</summary>
    public const int MaxPerIpPerMinute = 600;
    public const int MaxPerEmailPerMinute = 100;
    private const int OverflowShards = 64;

    public AuthRateLimiter(IConfiguration config, IHostEnvironment env, TimeProvider time)
    {
        _time = time;
        var section = config.GetSection("RateLimit:Auth");
        Enabled = section.GetValue("Enabled", true);
        PerIpPerMinute = section.GetValue("PerIpPerMinute", 60);
        PerEmailPerMinute = section.GetValue("PerEmailPerMinute", 30);   // FAILED attempts per tenant+email per minute
        _maxKeys = section.GetValue("MaxKeys", 100_000);

        if (!(env.IsDevelopment() || env.IsEnvironment("Testing")) && (PerIpPerMinute > MaxPerIpPerMinute || PerEmailPerMinute > MaxPerEmailPerMinute))
            throw new InvalidOperationException(
                $"RateLimit:Auth limits above {MaxPerIpPerMinute} per IP or {MaxPerEmailPerMinute} per email per minute are refused outside " +
                $"Development and Testing (environment is '{env.EnvironmentName}'): a limit that high is no limit.");

        if (!Enabled)
        {
            var allowed = section.GetValue("AllowDisable", false) && (env.IsDevelopment() || env.IsEnvironment("Testing"));
            if (!allowed)
                throw new InvalidOperationException(
                    "RateLimit:Auth:Enabled=false needs RateLimit:Auth:AllowDisable=true AND a Development or Testing environment " +
                    $"(environment is '{env.EnvironmentName}'). Refusing to start with the sign-in rate limiter off.");
        }
        if (PerIpPerMinute < 1 || PerEmailPerMinute < 1 || _maxKeys < 1)
            throw new InvalidOperationException("RateLimit:Auth limits must be at least 1.");

        if (Enabled) _purger = _time.CreateTimer(_ => Purge(), null, PurgeEvery, PurgeEvery);
    }

    /// <summary>Every request counts, whatever its outcome (a flood from one address is a flood).</summary>
    public bool TryAcquireIp(string? ip, out int retryAfterSeconds) =>
        TryAcquire("ip", NormalizeIp(ip), PerIpPerMinute, count: true, out retryAfterSeconds);

    /// <summary>
    /// True when this tenant+email has had too many FAILED attempts this minute. It counts nothing itself:
    /// only <see cref="RecordEmailFailure"/> does. So an attacker's traffic from one address can never make the
    /// account's owner's CORRECT password get refused (successes are not counted, and the per-account database
    /// lockout, not this limiter, is what stops guessing).
    /// </summary>
    public bool IsEmailThrottled(Guid tenantId, string email, out int retryAfterSeconds) =>
        !TryAcquire("email", EmailSubject(tenantId, email), PerEmailPerMinute, count: false, out retryAfterSeconds);

    /// <summary>One failed attempt (a rejected credential, a locked account, a timed-out wait) against this tenant+email.</summary>
    public void RecordEmailFailure(Guid tenantId, string email) =>
        TryAcquire("email", EmailSubject(tenantId, email), int.MaxValue, count: true, out _);

    private static string EmailSubject(Guid tenantId, string email) => $"{tenantId:N}:{email.ToLowerInvariant()}";

    /// <summary>
    /// IPv6 clients are keyed by their /64 (one subscriber holds a whole /64, so per-address keys would let one
    /// host mint 2^64 free budgets). IPv4, and IPv4-mapped IPv6, stay per address.
    /// </summary>
    internal static string NormalizeIp(string? ip)
    {
        if (string.IsNullOrEmpty(ip)) return "unknown";
        if (!System.Net.IPAddress.TryParse(ip, out var address)) return ip;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes).ToString() + "/64";
    }

    private bool TryAcquire(string kind, string subject, int limit, bool count, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!Enabled) return true;

        var key = kind + ":" + subject;
        // Past the cap a new key shares an overflow counter. The overflow is SHARDED by the subject, not one global
        // bucket: otherwise a flood of unique keys would exhaust the single shared budget and lock every honest
        // new client out together. Now it can only crowd out the 1/64 of strangers that hash alongside it.
        if (!_counters.ContainsKey(key) && _counters.Count >= _maxKeys)
            key = $"overflow:{kind}:{(uint)StringComparer.Ordinal.GetHashCode(subject) % OverflowShards}";

        var now = _time.GetUtcNow();
        Counter? counter;
        if (count) counter = _counters.GetOrAdd(key, _ => new Counter());
        else if (!_counters.TryGetValue(key, out counter)) return true;   // the read path never creates a key: only a recorded failure does
        lock (counter)
        {
            if (now - counter.WindowStart >= Window) { counter.WindowStart = now; counter.Count = 0; }
            if (counter.Count >= limit)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((counter.WindowStart + Window - now).TotalSeconds));
                return false;
            }
            if (count) counter.Count++;
            return true;
        }
    }

    /// <summary>Drops windows that have ended. Runs on the timer; public so a test can drive it with a fake clock.</summary>
    public void Purge()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, counter) in _counters)
        {
            bool expired;
            lock (counter) expired = now - counter.WindowStart >= Window;
            if (expired) _counters.TryRemove(key, out _);
        }
    }

    /// <summary>How many keys are tracked (for tests).</summary>
    public int TrackedKeys => _counters.Count;

    public void Dispose() => _purger?.Dispose();

    private sealed class Counter
    {
        public DateTimeOffset WindowStart { get; set; } = DateTimeOffset.MinValue;
        public int Count { get; set; }
    }
}

/// <summary>429 with Retry-After, in the one error shape.</summary>
public sealed class RateLimitedResult(int retryAfterSeconds) : IResult
{
    public int RetryAfterSeconds => retryAfterSeconds;

    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ApiErrors.Of(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many attempts. Wait a moment and try again.")
            .ExecuteAsync(httpContext);
    }
}

/// <summary>Per-IP limit on every /api/auth/* request, before any database work.</summary>
public sealed class AuthRateLimitMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext ctx, AuthRateLimiter limiter)
    {
        if (ctx.Request.Path.StartsWithSegments("/api/auth")
            && !limiter.TryAcquireIp(ctx.Connection.RemoteIpAddress?.ToString(), out var retryAfter))
            return new RateLimitedResult(retryAfter).ExecuteAsync(ctx);
        return next(ctx);
    }
}
