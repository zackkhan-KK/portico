// How the web process asks the scanner process to look: a NOTIFY on a channel, not a call into a worker in its own process.
//
// "A document somebody needs is still pending" (a staff member asked for it, or asked for a scan) becomes `select pg_notify('portico_scan_wake', '')` over the web process's
// ordinary App login. Anything may NOTIFY, so the channel is not a secret and carries no data; what matters is who LISTENs: only the scanner process (ScanWakeListener, on its own
// login). A wake is a hint to look sooner: the scanner polls on an interval regardless, so a lost notification costs seconds, never a file.
//
// Wakes are coalesced here (at most one NOTIFY a second per process) and again in the scanner (ScanSignal: one pending wake, passes at least two seconds apart).
using Npgsql;

namespace Portico.Api.Features.Scanning;

public static class ScanWake
{
    /// <summary>The channel the scanner process LISTENs on. Nothing is sent on it but an empty notification.</summary>
    public const string Channel = "portico_scan_wake";
}

/// <summary>"A file is waiting": the request path says so, and does not wait for an answer.</summary>
public interface IScanWake
{
    void Wake();
}

public sealed class PgNotifyScanWake(NpgsqlDataSource app, ILogger<PgNotifyScanWake> log) : IScanWake
{
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(1);
    private long _wakes, _notified, _lastTicks;

    /// <summary>How many times the request path asked (tests read it).</summary>
    public long Wakes => Interlocked.Read(ref _wakes);
    /// <summary>How many NOTIFYs were actually sent (asks within a second of one another share one).</summary>
    public long Notified => Interlocked.Read(ref _notified);

    public void Wake()
    {
        Interlocked.Increment(ref _wakes);
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastTicks);
        if (last != 0 && now - last < MinGap.TotalMilliseconds) return;                  // a NOTIFY went out a moment ago: it covers this one
        if (Interlocked.CompareExchange(ref _lastTicks, now, last) != last) return;      // another request is sending it
        _ = Task.Run(SendAsync);
    }

    private async Task SendAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var conn = await app.OpenConnectionAsync(timeout.Token);
            await using var cmd = new NpgsqlCommand("select pg_notify(@channel, '')", conn);
            cmd.Parameters.AddWithValue("channel", ScanWake.Channel);
            await cmd.ExecuteNonQueryAsync(timeout.Token);
            Interlocked.Increment(ref _notified);
        }
        catch (Exception e)
        {
            // Never the request's problem: the scanner's own interval finds the file anyway.
            log.LogWarning(e, "Could not notify the scanner; it will find the pending file on its next interval");
        }
    }
}
