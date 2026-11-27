// W5.2 RED STUB: registered in the scanner process, does nothing yet.
namespace Portico.Api.Features.Exports;

public sealed class ExportWorker(ExportRunner runner, IConfiguration config, IHostEnvironment env, ILogger<ExportWorker> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
}

public static class ExportWorkerServices
{
    /// <summary>The export worker's services in the scanner process: the store, the runner and the hosted loop.</summary>
    public static IServiceCollection AddPorticoExportWorker(this IServiceCollection services)
    {
        services.AddSingleton<Portico.Api.Infrastructure.Export.IExportStore, Portico.Api.Infrastructure.Export.LocalExportStore>();
        services.AddSingleton<ExportRunner>();
        services.AddHostedService<ExportWorker>();
        return services;
    }
}
