// Startup checks for the export store, and the effective export limits written to the log (W5.1 round 2, security 6 and 10).
//   - Export:StoragePath is REQUIRED outside Development and Testing: a default under the application files is not a place for exports.
//   - the directory is created 0700, and an existing wider one is tightened; a directory this service cannot make private (it does not own it)
//     refuses to start. This is the same rule as the claim-mail outbox.
//   - the effective caps are logged, so an operator sees what a configured value was clamped to.
// "Owned by the service user" is an explicit comparison of the directory's owner with the effective uid (gap 23; UnixOwner), made before any chmod;
// RunAsRootGuard refuses to start as euid 0 outside Development and Testing, so a root process cannot take any directory.
namespace Portico.Api.Infrastructure.Export;

public sealed class ExportStoreStartup(IConfiguration config, IHostEnvironment env, ILogger<ExportStoreStartup> log) : IHostedService
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var path = config["Export:StoragePath"];
        var local = env.IsDevelopment() || env.IsEnvironment("Testing");
        if (string.IsNullOrWhiteSpace(path))
        {
            if (!local)
                throw new InvalidOperationException("Export:StoragePath must be configured outside Development and Testing: finished exports are personal data and need a directory only this service can read.");
        }
        else if (!OperatingSystem.IsWindows())
        {
            try
            {
                Directory.CreateDirectory(path, PrivateDirectory);                          // a no-op for a directory that exists
                Startup.UnixOwner.RequireOwnedByService(path, "Export:StoragePath");        // owned by the effective uid, compared explicitly, BEFORE any chmod
                File.SetUnixFileMode(path, PrivateDirectory);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                throw new InvalidOperationException($"Export:StoragePath ({path}) must be a directory this service owns: it could not be made private to this account. {ex.Message}", ex);
            }
        }

        log.LogInformation("Export limits: {PerDay} new exports per tenant per 24 h (ceiling {PerDayMax}), {Opens} opens per job (ceiling {OpensMax})",
            Features.Staff.ExportLimits.RequestsPer24h(config), Features.Staff.ExportLimits.MaxRequestsPer24hCeiling,
            Features.Staff.ExportLimits.OpensPerJob(config), Features.Staff.ExportLimits.MaxOpensPerJobCeiling);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
