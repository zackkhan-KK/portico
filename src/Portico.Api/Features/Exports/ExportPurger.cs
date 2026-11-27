// W5.3 RED STUB: the export retention sweep's surface, compile-only. RunOnceAsync deletes nothing: finished exports and stale temp files stay for ever.
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;

namespace Portico.Api.Features.Exports;

/// <summary>What one retention pass did: ZIPs deleted, temp files deleted, jobs marked purged, files refused (a link, a name that is not ours).</summary>
public sealed record PurgePass(int ZipsDeleted, int PartsDeleted, int Marked, int Refused);

public sealed class ExportPurger(ScannerDbFactory db, IExportStore store, IConfiguration config, ILogger<ExportPurger> log)
{
    /// <param name="onlyTenant">Narrows a pass to one tenant (a test, an operator's one-off); null sweeps every tenant.</param>
    public Task<PurgePass> RunOnceAsync(CancellationToken ct, Guid? onlyTenant = null) => Task.FromResult(new PurgePass(0, 0, 0, 0));
}
