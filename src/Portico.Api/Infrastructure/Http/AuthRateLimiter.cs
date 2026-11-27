// A basic fixed-window rate limiter for /api/auth/*: per client IP (a middleware, before any database
// work) and per tenant+email (called by the sign-in handlers once they have parsed the body).
//
// It is deliberately small: in memory, per process, fixed 60 s windows. It slows a guesser down and
// cheapens a flood; it is NOT the lockout (that is per account, in the database, and survives restarts
// and extra instances) and it is not a substitute for a shared limiter at the edge when there is more
// than one instance.
//
// Configuration (appsettings or environment, section RateLimit:Auth):
//   Enabled         true by default.
//   PerIpPerMinute  default 60.
//   PerEmailPerMinute default 10.
//
// The "off" switch exists for the test host and local development only. It is honoured ONLY in the
// Development and Testing environments; anywhere else, Enabled=false makes the host refuse to start, so
// a test override cannot reach production by accident. The client address is the TCP peer
// (Connection.RemoteIpAddress); X-Forwarded-For is never trusted here.
using System.Collections.Concurrent;

namespace Portico.Api.Infrastructure.Http;

public sealed class AuthRateLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private const int PurgeAbove = 20_000;

    private readonly ConcurrentDictionary<string, Counter> _counters = new();
    private readonly TimeProvider _time;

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

        if (!Enabled && !(env.IsDevelopment() || env.IsEnvironment("Testing")))
            throw new InvalidOperationException(
                $"RateLimit:Auth:Enabled=false is only honoured in Development and Testing (environment is '{env.EnvironmentName}'). " +
                "Refusing to start with the sign-in rate limiter off.");
        if (PerIpPerMinute < 1 || PerEmailPerMinute < 1)
            throw new InvalidOperationException("RateLimit:Auth limits must be at least 1.");
    }

    public bool TryAcquireIp(string? ip, out int retryAfterSeconds) =>
        TryAcquire("ip:" + (ip ?? "unknown"), PerIpPerMinute, out retryAfterSeconds);

    public bool TryAcquireEmail(Guid tenantId, string email, out int retryAfterSeconds) =>
        TryAcquire($"email:{tenantId:N}:{email.Trim().ToLowerInvariant()}", PerEmailPerMinute, out retryAfterSeconds);

    private bool TryAcquire(string key, int limit, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!Enabled) return true;

        var now = _time.GetUtcNow();
        if (_counters.Count > PurgeAbove) Purge(now);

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

    private void Purge(DateTimeOffset now)
    {
        foreach (var (key, counter) in _counters)
            if (now - counter.WindowStart >= Window) _counters.TryRemove(key, out _);
    }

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
