// W2.9 red stub: the canary gate does nothing yet beyond the PDF check the startup check used to do inline.
namespace Portico.Api.Features.Scanning;

public sealed record CanaryOutcome(bool Passed, string Reason);

public sealed class ScanCanaryGate(ClamdClient clamd, IConfiguration config, IHostEnvironment env, ILogger<ScanCanaryGate> log, TimeProvider? time = null)
{
    public bool Enabled => !env.IsDevelopment() && !env.IsEnvironment("Testing") || config.GetValue("Scanner:Clamd:EncryptedCanary", false);
    public string Reason { get; private set; } = "";
    public void ClamdFailed() { }
    public Task<bool> AllowsScanningAsync(bool atPassStart, CancellationToken ct) => Task.FromResult(true);

    public async Task<CanaryOutcome> CheckAsync(CancellationToken ct)
    {
        using var canary = new MemoryStream(ScanCanary.EncryptedPdf());
        var result = await clamd.ScanAsync(canary, ct);
        _ = (log, time);
        return result.Verdict == ScanVerdict.Infected && result.Detail.Contains("Encrypted", StringComparison.OrdinalIgnoreCase)
            ? new CanaryOutcome(true, "")
            : new CanaryOutcome(false, $"its startup canary failed (it said: {(result.Detail.Length == 0 ? "nothing" : result.Detail)}). AlertEncrypted yes and ScanPDF yes");
    }
}
