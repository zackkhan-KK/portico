// The export worker's loop, in the scanner process (--role scanner: the only holder of the portico_scanner login; the web process never runs it).
//
// Every Exports:Worker:IntervalSeconds (3 by default) it runs one ExportRunner pass; a pass that hit its bound runs again at once, and a pass that threw (the database is down)
// waits with the scan worker's exponential backoff (5 s doubling to 5 minutes), so the loop never dies. A queued job therefore starts within a few seconds of the request, well
// inside the 15 minutes after which export_request abandons a job nobody picked up. Exports:Worker:Enabled switches it off; the default is on everywhere except the Testing
// environment, whose tests drive ExportRunner directly so a background pass can never race an assertion.
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Export;

namespace Portico.Api.Features.Exports;

public sealed class ExportWorker(ExportRunner runner, IConfiguration config, IHostEnvironment env, ILogger<ExportWorker> log) : BackgroundService
{
    public bool Enabled => IsEnabled(config, env);

    public static bool IsEnabled(IConfiguration config, IHostEnvironment env) => config.GetValue("Exports:Worker:Enabled", !env.IsEnvironment("Testing"));

    private TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Exports:Worker:IntervalSeconds", 3)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) { log.LogInformation("The export worker is switched off (Exports:Worker:Enabled): requested exports stay queued."); return; }
        if (!runner.CanRun)
        {
            log.LogWarning("ConnectionStrings:Scanner is not configured (allowed in {Environment} only): no export will be made.", env.EnvironmentName);
            return;
        }
        TimeSpan? backoff = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var pass = await runner.RunOnceAsync(stoppingToken);
                backoff = null;
                wait = pass.MoreWaiting ? TimeSpan.Zero : Interval;
                if (pass.Claimed > 0) log.LogInformation("Export pass: {Claimed} claimed, {Completed} completed, {Failed} failed, {Lost} no longer ours", pass.Claimed, pass.Completed, pass.Failed, pass.LeaseLost);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                backoff = ScanWorker.NextBackoff(backoff);
                wait = backoff.Value;
                log.LogError(e, "The export pass failed; trying again in {Seconds} s", (int)wait.TotalSeconds);
            }
            try { await Task.Delay(wait, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}

public static class ExportWorkerServices
{
    /// <summary>The export worker's services in the scanner process: the store (with its startup check), the runner and the hosted loop.</summary>
    public static IServiceCollection AddPorticoExportWorker(this IServiceCollection services)
    {
        services.AddSingleton<IExportStore, LocalExportStore>();
        services.AddHostedService<ExportStoreStartup>();   // Export:StoragePath required outside Development and Testing, a private directory this process owns
        services.AddSingleton<ExportRunner>();
        services.AddSingleton<ExportPurger>();
        services.AddHostedService<ExportRetentionWorker>();   // retention (W5.3): finished exports and stale temp files are deleted once their hour is over
        services.AddHostedService<ExportWorker>();
        return services;
    }
}
