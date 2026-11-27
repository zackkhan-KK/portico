// The background worker that owns everything the request path may not do: scan uploaded files, and sweep and reconcile unfinished ones.
// It holds the only portico_scanner connection (ConnectionStrings:Scanner) and serves no request.
//
//   * Scan loop: a pass over every tenant's pending documents (ScanRunner), then wait for the interval or for a wake-up (a staff member asked
//     for a document that is still pending, or asked for a scan). A pass that hit its bound runs again at once. A pass that threw (the database
//     or the connection is down) waits with exponential backoff, 5 s doubling to 5 minutes, and the loop never dies.
//   * Sweep loop: the hourly sweep of expired upload intents and the reconcile pass over files nothing names (UploadSweep), first run after a
//     delay so it never competes with start-up. Each pass is bounded (a batch of 1000 intents, 50 000 files per reconcile run).
//   * Shutdown: cancelling stops after the file in hand is abandoned (nothing is recorded for it, so it stays pending) and waits for nothing else.
//
// Scanner:Worker:Enabled switches the loops off; the default is on everywhere except the Testing environment, whose tests drive ScanRunner and
// UploadSweep directly so a background pass can never race an assertion.
using System.Threading.Channels;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Features.Scanning;

/// <summary>"A file is waiting": the endpoint that found a document pending wakes the worker instead of scanning it.</summary>
public sealed class ScanSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private long _wakes;

    /// <summary>How many times the worker was asked to look (a request that found a pending file). Tests read it; the worker does not need it.</summary>
    public long Wakes => Interlocked.Read(ref _wakes);

    public void Wake()
    {
        Interlocked.Increment(ref _wakes);
        _channel.Writer.TryWrite(true);
    }

    /// <summary>Returns when woken or when the delay has passed, whichever is first. Cancellation propagates.</summary>
    public async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(delay);
        try { await _channel.Reader.ReadAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* the delay passed */ }
    }
}

public sealed class ScanWorker(
    ScanRunner scans, UploadSweep sweep, ScanSignal signal, ScannerDbFactory db, IConfiguration config, IHostEnvironment env, ILogger<ScanWorker> log) : BackgroundService
{
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan SweepFirstRunDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private TimeSpan ScanInterval => TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Scanner:Worker:IntervalSeconds", 15)));

    public bool Enabled => IsEnabled(config, env);

    private long _passes;

    /// <summary>How many scan passes have FINISHED: a state the tests and an operator can wait on, and the number in the "Scan pass N finished" line below.</summary>
    public long Passes => Interlocked.Read(ref _passes);

    /// <summary>Scanner:Worker:Enabled, defaulting to on everywhere except the Testing environment (shared with the listener, which has no reason to run when the loops do not).</summary>
    public static bool IsEnabled(IConfiguration config, IHostEnvironment env) => config.GetValue("Scanner:Worker:Enabled", !env.IsEnvironment("Testing"));

    /// <summary>Passes never start closer together than this, however many requests wake the worker: a burst of asks for pending files is one pass, not a pass each (and not a clamd connection each).</summary>
    public static readonly TimeSpan MinPassGap = TimeSpan.FromSeconds(2);

    public static TimeSpan GapRemaining(DateTime lastPassStart, DateTime now) => MinPassGap - (now - lastPassStart) is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;

    /// <summary>The next wait after a failed pass: 5 s, then double, never more than 5 minutes.</summary>
    public static TimeSpan NextBackoff(TimeSpan? previous) =>
        previous is null ? MinBackoff : TimeSpan.FromTicks(Math.Min(previous.Value.Ticks * 2, MaxBackoff.Ticks));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) { log.LogInformation("The scan worker is switched off (Scanner:Worker:Enabled): uploaded files stay pending."); return; }
        if (!db.IsConfigured)
        {
            log.LogWarning("ConnectionStrings:Scanner is not configured (allowed in {Environment} only): no file will be scanned, so none is released.", env.EnvironmentName);
            return;
        }
        try { await Task.WhenAll(ScanLoopAsync(stoppingToken), SweepLoopAsync(stoppingToken)); }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task ScanLoopAsync(CancellationToken ct)
    {
        TimeSpan? backoff = null;
        var lastPass = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            var gap = GapRemaining(lastPass, DateTime.UtcNow);
            if (gap > TimeSpan.Zero) { try { await Task.Delay(gap, ct); } catch (OperationCanceledException) { return; } }
            lastPass = DateTime.UtcNow;
            try
            {
                var pass = await scans.RunOnceAsync(ct);
                backoff = null;
                wait = pass.MoreWaiting ? TimeSpan.Zero : ScanInterval;
                // One line a pass, whatever it found: the scanner serves no HTTP, so this is its heartbeat (an operator alerts on its absence) and the state tests wait on.
                var number = Interlocked.Increment(ref _passes);
                log.LogInformation("Scan pass {Pass} finished: {Examined} examined, {Clean} clean, {Infected} infected, {Failed} not scanned, {Skipped} given up, {Lost} decided elsewhere",
                    number, pass.Examined, pass.Clean, pass.Infected, pass.Failed, pass.Skipped, pass.LostRace);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                backoff = NextBackoff(backoff);
                wait = backoff.Value;
                log.LogError(e, "The scan pass failed; trying again in {Seconds} s", (int)wait.TotalSeconds);
            }
            try { await signal.WaitAsync(wait, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(SweepFirstRunDelay, ct);
            using var timer = new PeriodicTimer(SweepInterval);
            do
            {
                try { await sweep.RunOnceAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "The upload sweep failed; the next run retries"); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
