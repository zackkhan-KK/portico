// W5.2 RED STUB: the export worker's surface, compile-only. RunOnceAsync does nothing, which is exactly the state before the worker existed: a requested
// export is never claimed and never reaches complete.
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Export;

namespace Portico.Api.Features.Exports;

/// <summary>Where a test may stop the runner ("the process dies here"): the hook throws <see cref="ExportCrash"/> and nothing is recorded.</summary>
public enum ExportStage { Claimed, PageWritten, BeforeRename, AfterRename }

/// <summary>Thrown by a test hook to simulate the process dying: the runner does not catch it, so no failure is recorded and the lease is left to expire.</summary>
public sealed class ExportCrash(string where) : Exception($"simulated crash at {where}");

public sealed record ExportPass(int Claimed, int Completed, int Failed, int LeaseLost, bool MoreWaiting);

public sealed class ExportRunner(ScannerDbFactory db, IExportStore store, IConfiguration config, ILogger<ExportRunner> log)
{
    /// <summary>Test hook: called at each stage with the number of the page just written (0 when none). Production leaves it null.</summary>
    public Func<ExportStage, int, Task>? Hook { get; set; }

    /// <summary>The failure_code the database allows a worker to write for this exception. STUB: always internal.</summary>
    public static string FailureCode(Exception e) => "internal";

    /// <param name="onlyTenant">Narrows a pass to one tenant (a test, an operator's one-off); null takes whatever has work.</param>
    public Task<ExportPass> RunOnceAsync(CancellationToken ct, Guid? onlyTenant = null) => Task.FromResult(new ExportPass(0, 0, 0, 0, false));
}
