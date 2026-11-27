// A ceiling on how often one staff member can call /api/staff/**: 60 a minute by default (Limits:StaffRequestsPerMinute).
//
// Why: nearly every read there writes an audit row (submission.read per record, business.read, a download or a refused
// download). A caller with no ceiling can fill the audit log, which hides real events and costs storage. The ceiling is
// per staff id, so one noisy member cannot lock out the rest, and it counts requests the server REFUSES too, so
// hammering a refused route does not get a free pass. A refused request writes nothing: the limiter answers before the
// handler, and the request transaction is never committed.
//
// A sliding window kept in memory per process: simple and enough for one instance. Behind several instances the
// ceiling is per instance, which only makes it looser, never tighter; a shared store is the later step.
using System.Collections.Concurrent;

namespace Portico.Api.Infrastructure.Http;

public sealed class StaffRequestLimiter(IConfiguration configuration, TimeProvider? clock = null, IHostEnvironment? environment = null)
{
    public const int DefaultPerMinute = 60;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    // A missing, empty, non-numeric or non-positive setting means the default, never an error and never "no limit".
    private readonly int _limit = Limit(configuration, environment);

    /// <summary>Outside Development and Testing the ceiling may not be raised above this: a higher one is "no ceiling", and a test override must not reach a real deployment.</summary>
    public const int MaxPerMinuteOutsideDevelopment = 600;

    private static int Limit(IConfiguration configuration, IHostEnvironment? environment)
    {
        var limit = int.TryParse(configuration["Limits:StaffRequestsPerMinute"], out var n) && n > 0 ? n : DefaultPerMinute;
        if (environment is not null && !(environment.IsDevelopment() || environment.IsEnvironment("Testing")) && limit > MaxPerMinuteOutsideDevelopment)
            throw new InvalidOperationException(
                $"Limits:StaffRequestsPerMinute above {MaxPerMinuteOutsideDevelopment} is refused outside Development and Testing (environment is '{environment.EnvironmentName}').");
        return limit;
    }
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _seen = new();

    /// <summary>True when the request may go on. Otherwise <paramref name="retryAfterSeconds"/> says when the oldest request leaves the window.</summary>
    public bool TryAcquire(Guid staffId, out int retryAfterSeconds)
    {
        var now = _clock.GetUtcNow();
        var queue = _seen.GetOrAdd(staffId, _ => new Queue<DateTimeOffset>());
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
