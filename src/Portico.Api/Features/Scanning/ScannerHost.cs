// The scan worker as a process of its own (--role scanner, or PORTICO_ROLE=scanner), from the same binary as the web process.
//
//   * It holds ConnectionStrings:Scanner and NOTHING else: it refuses to start without it, and refuses to start with the App or Auth login beside it. It has no data protection keys,
//     no session, no antiforgery, no pages. It serves no HTTP at all (a generic host, no Kestrel): its liveness is its log and its database connection.
//   * It runs the same ScanWorker as before (the scan loop and the hourly sweep and reconcile pass), LISTENs for the web process's wake-ups (ScanWakeListener) and still polls on an
//     interval, and checks before it does anything that its login is portico_scanner with exactly its pinned privileges (ScannerRoleGuard).
//   * It shares the attachment root (a volume the web process also mounts) and reaches clamd; Scanner:Clamd:Endpoint is required outside Development and Testing.
using Microsoft.Extensions.Hosting;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Features.Scanning;

public static class ScannerHost
{
    /// <summary>Builds the scanner process's host. Throws InvalidOperationException for a configuration the scanner role refuses (before anything starts).</summary>
    public static IHost Build(string[] args, IEnumerable<KeyValuePair<string, string?>>? settings = null, string? environment = null)
    {
        AssertOnlyTheRoleArgument(args);
        var name = environment ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environments.Production;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, EnvironmentName = name });
        if (settings is not null) builder.Configuration.AddInMemoryCollection(settings);
        AssertOnlyTheScannerLogin(builder.Configuration);

        var services = builder.Services;
        services.AddPorticoAttachmentStore();
        services.AddPorticoScannerDataSource();
        // Started in this order: the configuration the process cannot do anything without, then the database role, then the worker and the listener.
        services.AddHostedService<ScannerStartupCheck>();
        services.AddHostedService<ScannerRoleGuard>();
        services.AddPorticoScanner();
        return builder.Build();
    }

    /// <summary>Runs the scanner process until it is stopped. 0 when it stopped cleanly, 1 when it refused to start (the reason is on stderr).</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            using var host = Build(args);
            await host.RunAsync();
            return 0;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            for (var x = e; x is not null; x = x.InnerException!) Console.Error.WriteLine(x.Message);
            return 1;
        }
    }

    /// <summary>The scanner process takes `--role scanner` (or `--role=scanner`) and NOTHING else on its command line: a credential or a setting on argv is visible to every process on the machine.</summary>
    private static void AssertOnlyTheRoleArgument(string[] args)
    {
        var ok = args.Length == 0 || (args.Length == 2 && args[0] == "--role" && args[1] == "scanner") || (args.Length == 1 && args[0] == "--role=scanner");
        if (!ok)
            throw new InvalidOperationException(
                "Refusing to start the scanner process: it takes no command-line argument but --role scanner. Settings and the scanner login come from the environment " +
                "(ConnectionStrings__Scanner, Scanner__Clamd__Endpoint, Attachments__RootPath), never from argv, where every process on the machine can read them.");
    }

    private static void AssertOnlyTheScannerLogin(IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Scanner")))
            throw new InvalidOperationException(
                "Refusing to start the scanner process: ConnectionStrings:Scanner is not configured. The scanner role has no other job: it scans uploaded files and sweeps unfinished uploads " +
                "as portico_scanner (migration 011, pinned by 990), with its own password (PORTICO_SCANNER_PASSWORD).");
        foreach (var other in new[] { "App", "Auth" })
            if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString(other)))
                throw new InvalidOperationException(
                    $"Refusing to start the scanner process: ConnectionStrings:{other} is set. The scanner holds the scanner login and nothing else; the {other} login belongs to the web process.");
    }
}

/// <summary>Resolves what the scanner cannot run without, at startup and in plain sight: the clamd endpoint (required outside Development and Testing) and the attachment root.</summary>
public sealed class ScannerStartupCheck(IServiceProvider services, ILogger<ScannerStartupCheck> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<ClamdEndpointProvider>();       // throws, naming Scanner:Clamd:Endpoint, if it is missing or malformed
        var store = services.GetRequiredService<IAttachmentStore>();    // throws, naming Attachments:RootPath, if it is missing, inside the content root, or not 0700
        log.LogInformation("Portico scanner process: Attachments:RootPath={Root}", store.Root);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class ScannerServices
{
    /// <summary>The scanner process's services: the failure ledger, clamd, the signal the listener raises, the runner, the sweep, the worker and the listener.</summary>
    public static IServiceCollection AddPorticoScanner(this IServiceCollection services)
    {
        services.AddSingleton<ScanFailureLedger>();
        // Scanner:Clamd:Endpoint is tcp://host:port or unix:///path. Its StreamMaxLength must equal AttachmentRules.HardMaxBytes. A malformed endpoint stops the process at
        // startup; an UNREACHABLE one is not an error here, it is a failed scan.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var endpoint = config["Scanner:Clamd:Endpoint"];
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                // No default outside Development and Testing: a clamd assumed on this machine's loopback that is not there fails every scan, and the deploy looks configured.
                if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("Scanner:Clamd:Endpoint must be configured outside Development and Testing (tcp://host:port or unix:///path).");
                endpoint = "tcp://127.0.0.1:3310";
            }
            var seconds = double.TryParse(config["Scanner:Clamd:TimeoutSeconds"], out var s) && s > 0 ? s : 30;
            return new ClamdEndpointProvider(ClamdEndpoint.Parse(endpoint, TimeSpan.FromSeconds(seconds), AttachmentRules.HardMaxBytes));
        });
        services.AddSingleton<ClamdClient>();
        services.AddSingleton<ScanSignal>();
        services.AddSingleton<ScanRunner>();
        services.AddSingleton<UploadSweep>();
        services.AddHostedService<ScanWorker>();
        services.AddHostedService<ScanWakeListener>();
        return services;
    }
}
