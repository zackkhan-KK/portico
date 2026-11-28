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
        // Started in this order: the configuration the process cannot do anything without, then the database role, then the worker and the listener. The order only means anything if each
        // service has finished starting before the next begins, so that is pinned here and not left to the host's default or to DOTNET_SERVICESSTARTCONCURRENTLY (a test sets it and checks).
        services.Configure<HostOptions>(options => options.ServicesStartConcurrently = false);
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

/// <summary>
/// Resolves what the scanner cannot run without, at startup and in plain sight: the clamd endpoint (required outside Development and Testing), the attachment root, and the
/// ENCRYPTED-DOCUMENT CANARIES (ScanCanaryGate): a generated password-protected PDF and a ZipCrypto zip are streamed to clamd, and the scanner refuses to start unless clamd calls each
/// of them an encrypted document of the right kind, by its exact name (it does so only with AlertEncrypted on, ScanPDF on and archive scanning on; otherwise clamd says OK and the
/// scanner would release a file nobody could read). It runs before any database connection, and the same canaries are asked again while the scanner runs (the gate).
///   * Outside Development and Testing it always runs; a setting that turns it off there is ignored (a flag alone relaxes nothing).
///   * In Development and Testing it runs only when Scanner:Clamd:EncryptedCanary=true, so rigs and tests with no real clamd still start.
///   * An OK, another kind of FOUND, a name that merely contains "Encrypted", an error, a size reply or an unreachable clamd refuse.
///     (clamd is expected to be up when the scanner starts; a supervisor restarts the scanner until it is.)
/// It is registered FIRST: the role guard, the worker and the listener start after it (pinned by a test), so the worker never runs before the check has passed.
/// </summary>
public sealed class ScannerStartupCheck(IServiceProvider services, ILogger<ScannerStartupCheck> log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<ClamdEndpointProvider>();       // throws, naming Scanner:Clamd:Endpoint, if it is missing or malformed
        var store = services.GetRequiredService<IAttachmentStore>();    // throws, naming Attachments:RootPath, if it is missing, inside the content root, or not 0700
        log.LogInformation("Portico scanner process: Attachments:RootPath={Root}", store.Root);
        var gate = services.GetRequiredService<ScanCanaryGate>();
        if (!gate.Enabled) return;
        var outcome = await gate.CheckAsync(cancellationToken);
        if (!outcome.Passed)
            throw new InvalidOperationException(
                $"Refusing to start the scanner: {outcome.Reason}. Without it clamd answers OK for a file it cannot open and the scanner would release it. " +
                "See docs/RUN-THE-BUILD.md, \"ClamAV and password-protected documents\".");
        log.LogInformation("Scanner startup canary passed: clamd calls a password-protected PDF and a ZipCrypto zip encrypted documents");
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
        services.AddSingleton<ScanCanaryGate>();
        services.AddSingleton<ScanRunner>();
        services.AddSingleton<UploadSweep>();
        services.AddHostedService<ScanWorker>();
        services.AddHostedService<ScanWakeListener>();
        return services;
    }
}
