// A ceiling on how often one business account can call /api/business/** and post the account pages' record form: 60 a minute by default
// (Limits:BusinessRequestsPerMinute). The twin of StaffRequestLimiter, for the same reason: every record edit writes a business.updated audit
// row, so an account (or a stolen session) with no ceiling can fill the audit log, which hides real events and costs storage.
//
// Per account id, so one noisy business cannot lock out another. It counts the requests the server REFUSES too, so hammering a refused route
// does not get a free pass, and a refused request writes nothing (the limiter answers before the handler). A sliding window kept in memory
// per process: enough for one instance; behind several the ceiling is per instance, which only makes it looser.
//
// Outside Development and Testing the ceiling may not be raised above 600 a minute: the served test app lifts it, and a test override must not
// reach a real deployment (the host refuses to start).
using System.Collections.Concurrent;

namespace Portico.Api.Infrastructure.Http;

public sealed class BusinessRequestLimiter(IConfiguration configuration, TimeProvider? clock = null, IHostEnvironment? environment = null)
{
    public const int DefaultPerMinute = 60;
    public const int MaxPerMinuteOutsideDevelopment = 600;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly int _limit = Limit(configuration, environment);
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _seen = new();

    private static int Limit(IConfiguration configuration, IHostEnvironment? environment)
    {
        // A missing, empty, non-numeric or non-positive setting means the default, never an error and never "no limit".
        var limit = int.TryParse(configuration["Limits:BusinessRequestsPerMinute"], out var n) && n > 0 ? n : DefaultPerMinute;
        if (environment is not null && !(environment.IsDevelopment() || environment.IsEnvironment("Testing")) && limit > MaxPerMinuteOutsideDevelopment)
            throw new InvalidOperationException(
                $"Limits:BusinessRequestsPerMinute above {MaxPerMinuteOutsideDevelopment} is refused outside Development and Testing (environment is '{environment.EnvironmentName}').");
        return limit;
    }

    /// <summary>True when the request may go on. Otherwise <paramref name="retryAfterSeconds"/> says when the oldest request leaves the window.</summary>
    public bool TryAcquire(Guid accountId, out int retryAfterSeconds)
    {
        var now = _clock.GetUtcNow();
        var queue = _seen.GetOrAdd(accountId, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() >= Window) queue.Dequeue();
            if (queue.Count >= _limit)
            {
                retryAfterSeconds = Math.Clamp((int)Math.Ceiling((Window - (now - queue.Peek())).TotalSeconds), 1, 60);
                return false;
            }
            queue.Enqueue(now);
            retryAfterSeconds = 0;
            return true;
        }
    }
}
