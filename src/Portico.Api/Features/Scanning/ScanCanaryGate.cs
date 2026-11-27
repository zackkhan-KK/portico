// The scanner's canary gate. clamd says FOUND for a password-protected PDF or zip only while it is configured to (AlertEncrypted, ScanPDF, ScanArchive); a daemon that is restarted
// without that (a deploy, an upgrade, a crash and a new container) answers OK to a file nobody can read, and the scanner would release it. A check at start does not cover a restart
// later, so the same two generated files (ScanCanary) are sent again:
//   * at the start of every pass that has something to scan (cheap: two tiny streams), so a restart between passes is seen before the first document;
//   * before ANY document when the last answer is older than Scanner:Clamd:CanaryIntervalSeconds (default an hour: a long pass cannot outlive an answer), or when a clamd failure
//     (no answer, a reset, a timeout) happened since: a restart shows as one, and so does a recovery;
// and until it passes again, scanning is PAUSED: the document is not sent to clamd at all, it stays pending, and the runner records scan_failed with "scan_paused: <why>" (one a minute
// per document, the ledger's own pause), so staff can see why and nothing is ever recorded as clean. When clamd answers correctly again, scanning resumes by itself.
//
// Where it applies: always outside Development and Testing (Scanner:Clamd:EncryptedCanary=false is ignored there); in Development and Testing only when it is set to true, so the rigs and
// tests that have no real daemon are unchanged.
namespace Portico.Api.Features.Scanning;

/// <summary>What one run of the canaries found. <paramref name="Reason"/> names the clamd settings to check and what clamd actually said.</summary>
public sealed record CanaryOutcome(bool Passed, string Reason);

public sealed class ScanCanaryGate(ClamdClient clamd, IConfiguration config, IHostEnvironment env, ILogger<ScanCanaryGate> log, TimeProvider? time = null)
{
    public const int DefaultIntervalSeconds = 3600;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile bool _dirty;
    private bool _everChecked, _passing, _failedOnce;
    private volatile bool _recovered;
    private long _checkedAt;
    private string _reason = "the canaries have not been run yet";

    /// <summary>Always on outside Development and Testing; there, only when Scanner:Clamd:EncryptedCanary is true.</summary>
    public bool Enabled => (!env.IsDevelopment() && !env.IsEnvironment("Testing")) || config.GetValue("Scanner:Clamd:EncryptedCanary", false);

    private TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Scanner:Clamd:CanaryIntervalSeconds", DefaultIntervalSeconds)));

    /// <summary>Why scanning is paused (the last failed answer), or "" while it is not.</summary>
    public string Reason => _passing ? "" : _reason;

    /// <summary>True once after the canaries pass again following a pause (never for the first pass). The runner uses it to lift the infrastructure pauses (ScanFailureLedger).</summary>
    public bool ConsumeRecovered() => _recovered && !(_recovered = false);        // one scan loop reads it; a stray double read would only lift the pauses twice

    /// <summary>A scan met a clamd failure (no answer, a reset, a timeout): the next document waits for a fresh canary.</summary>
    public void ClamdFailed() => _dirty = true;

    /// <summary>
    /// May the next document be sent to clamd? Runs the canaries first when it must (see the file header). <paramref name="atPassStart"/> is the first document of a pass: always asked.
    /// </summary>
    public async Task<bool> AllowsScanningAsync(bool atPassStart, CancellationToken ct)
    {
        if (!Enabled) return true;
        await _lock.WaitAsync(ct);
        try
        {
            var stale = !_everChecked || _time.GetElapsedTime(_checkedAt) >= Interval;
            if (!atPassStart && !_dirty && !stale) return _passing;
            var wasPassing = _passing;
            var outcome = await CheckAsync(ct);
            _dirty = false;
            _everChecked = true;
            _checkedAt = _time.GetTimestamp();
            _passing = outcome.Passed;
            _reason = outcome.Reason;
            if (!outcome.Passed)
            {
                _failedOnce = true;
                log.LogWarning("Scanning is PAUSED, nothing will be recorded as clean until clamd passes the canaries again: {Reason}", outcome.Reason);
            }
            else if (!wasPassing)
            {
                log.LogInformation("The canaries pass: scanning is on");
                if (_failedOnce) _recovered = true;                               // a recovery after a pause (not the first answer): the runner lets documents held back by it be looked at now
            }
            return _passing;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Runs both canaries now (PDF first, then the archive) and reports; changes no state. The startup check uses it, and so does the gate.</summary>
    public async Task<CanaryOutcome> CheckAsync(CancellationToken ct)
    {
        using (var pdf = new MemoryStream(ScanCanary.EncryptedPdf()))
        {
            var result = await clamd.ScanAsync(pdf, ct);
            if (!ScanCanary.AnswersEncryptedPdf(result))
                return new CanaryOutcome(false,
                    $"the PDF canary failed: clamd did not call a password-protected PDF a Heuristics.Encrypted.PDF (it said: {Said(result)}). clamd must run with AlertEncrypted yes and ScanPDF yes in clamd.conf");
        }
        using (var zip = new MemoryStream(ScanCanary.EncryptedZip()))
        {
            var result = await clamd.ScanAsync(zip, ct);
            if (!ScanCanary.AnswersEncryptedZip(result))
                return new CanaryOutcome(false,
                    $"the archive canary failed: clamd did not call a ZipCrypto zip a Heuristics.Encrypted.Zip (it said: {Said(result)}). clamd must run with AlertEncrypted yes and ScanArchive yes, and not AlertEncryptedArchive no, in clamd.conf");
        }
        return new CanaryOutcome(true, "");
    }

    private static string Said(ScanResult r) => r.Detail.Length == 0 ? "nothing" : r.Detail;
}
