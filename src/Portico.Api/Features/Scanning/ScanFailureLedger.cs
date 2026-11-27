// A scan that cannot run (clamd down, a timeout) must not be retried and audited on EVERY request for the file, and must not be retried for ever.
// This remembers, per document and per process, when the last attempt failed and how many have failed: no new attempt within a minute of a failure
// (so one outage is one audit row per minute at most, not one per click), and after five failures the document is given up on as 'skipped' (not
// checked, so still never released) with its reason audited. A restart forgets the counts, which only grants a few more attempts.
using System.Collections.Concurrent;

namespace Portico.Api.Features.Scanning;

public sealed class ScanFailureLedger
{
    public const int GiveUpAfter = 5;
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, (DateTime LastFailure, int Failures)> _failures = new();

    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public bool MayAttempt(Guid document) => !_failures.TryGetValue(document, out var f) || Clock() - f.LastFailure >= Pause;

    /// <summary>Records a failed attempt and returns how many have now failed. (STUB of round 4: the flag is not read yet.)</summary>
    public int RecordFailure(Guid document, bool deterministic) =>
        _failures.AddOrUpdate(document, _ => (Clock(), 1), (_, old) => (Clock(), old.Failures + 1)).Failures;

    public void Forget(Guid document) => _failures.TryRemove(document, out _);
}
