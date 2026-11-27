// The scanner process's ear: LISTENs on the scan channel over its own login and turns each notification into a wake of the in-process ScanSignal (which coalesces).
//
// One long-lived connection from the scanner's small pool. If it breaks, it is reopened with a growing pause (5 s doubling to one minute), and a wake is raised each time it
// (re)connects, because a notification sent while nobody was listening is gone. The interval poll in ScanWorker is the safety net either way.
using Npgsql;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Features.Scanning;

public sealed class ScanWakeListener(ScannerDataSource data, ScanSignal signal, IConfiguration config, IHostEnvironment env, ILogger<ScanWakeListener> log) : BackgroundService
{
    public static readonly TimeSpan MinPause = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ScanWorker.IsEnabled(config, env) || !data.IsConfigured) return;
        var pause = MinPause;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var conn = await data.Required.OpenConnectionAsync(stoppingToken);
                conn.Notification += (_, e) => { if (e.Channel == ScanWake.Channel) signal.Wake(); };
                await using (var listen = new NpgsqlCommand($"listen {ScanWake.Channel}", conn)) await listen.ExecuteNonQueryAsync(stoppingToken);
                log.LogInformation("Listening for scan wakes on {Channel}", ScanWake.Channel);
                signal.Wake();                                       // look once now: whatever was asked while nobody listened is waiting
                pause = MinPause;
                while (!stoppingToken.IsCancellationRequested) await conn.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                log.LogWarning(e, "The scan listener lost its connection; trying again in {Seconds} s (the interval poll covers the gap)", (int)pause.TotalSeconds);
                try { await Task.Delay(pause, stoppingToken); } catch (OperationCanceledException) { return; }
                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, MaxPause.Ticks));
            }
        }
    }
}
