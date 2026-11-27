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
//   PerIpPerMinute    default 60.
//   PerEmailPerMinute default 10.
//   MaxKeys           hard cap on tracked keys, default 100000.
//
// Turning the limiter OFF takes THREE things at once: Enabled=false, AllowDisable=true, and an environment
// that is Development or Testing. Any other combination that has Enabled=false refuses to start, so a test
// override that leaks into a production configuration (or an environment variable set by mistake) cannot
// silently remove the limiter. The client address is the TCP peer (Connection.RemoteIpAddress);
// X-Forwarded-For is never trusted here (a known proxy list is a deployment slice).
//
// Memory: expired windows are purged by a timer, not on the request path, and the key table has a hard cap.
// Past the cap, a new key does not get its own counter: it shares one overflow counter per kind, so a flood
// of unique addresses or emails cannot grow memory, and costs only the flood's own budget.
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

    public AuthRateLimiter(IConfiguration config, IHostEnvironment env, TimeProvider time)
    {
        _time = time;
        var section = config.GetSection("RateLimit:Auth");
        Enabled = section.GetValue("Enabled", true);
        PerIpPerMinute = section.GetValue("PerIpPerMinute", 60);
        PerEmailPerMinute = section.GetValue("PerEmailPerMinute", 10);
        _maxKeys = section.GetValue("MaxKeys", 100_000);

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

    public bool TryAcquireIp(string? ip, out int retryAfterSeconds) =>
        TryAcquire("ip", ip ?? "unknown", PerIpPerMinute, out retryAfterSeconds);

    public bool TryAcquireEmail(Guid tenantId, string email, out int retryAfterSeconds) =>
        TryAcquire("email", $"{tenantId:N}:{email.ToLowerInvariant()}", PerEmailPerMinute, out retryAfterSeconds);

    private bool TryAcquire(string kind, string subject, int limit, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!Enabled) return true;

        var key = kind + ":" + subject;
        if (!_counters.ContainsKey(key) && _counters.Count >= _maxKeys) key = "overflow:" + kind;

        var now = _time.GetUtcNow();
        var counter = _counters.GetOrAdd(key, _ => new Counter());
        lock (counter)
        {
            if (now - counter.WindowStart >= Window) { counter.WindowStart = now; counter.Count = 0; }
            if (counter.Count >= limit)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((counter.WindowStart + Window - now).TotalSeconds));
                return false;
            }
            counter.Count++;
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
