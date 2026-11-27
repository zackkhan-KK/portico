// A scan that cannot run (clamd down, a timeout) must not be retried and audited on EVERY pass for the file, and a file that can NEVER be scanned (it is not the
// file that was uploaded, it is too big for clamd, its file is gone) must not be retried for ever. This remembers, per document and per process, when the last attempt
// failed and how many have, BY KIND:
//   * PAUSE. No new attempt until a pause has passed since the last failure: a minute after the first, then double each time, never more than an hour.
//   * Deterministic (a checksum mismatch, a size clamd refuses, a storage key the store does not recognise): five of them and the document is 'skipped' (not checked, still
//     never released) with its reason audited.
//   * Missing (the stored file is not on disk): five attempts, or two once the document is more than a day old, and it is 'skipped'.
//   * Timeout: a document that times out three passes running WHILE OTHER FILES in those passes scan fine is the document's problem, not the daemon's: it is 'skipped'.
//   * An OUTAGE (clamd unreachable, a reset, anything else) is nobody's fault and never gives up: the document stays pending and is scanned when clamd is back.
// A restart forgets all of it, which only grants a few more attempts.
using System.Collections.Concurrent;

namespace Portico.Api.Features.Scanning;

public enum FailureKind { Outage, Deterministic, Timeout, Missing, Infrastructure }

public readonly record struct FailureCounts(int Attempts, int Deterministic, int Timeouts, int Missing);

public sealed class ScanFailureLedger
{
    public const int GiveUpAfter = 5;
    public const int MissingGiveUpAfter = 5;
    public const int MissingGiveUpAfterWhenOld = 2;
    public static readonly TimeSpan OldDocument = TimeSpan.FromHours(24);
    public const int TimeoutsBeforeSkip = 3;
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxPause = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<Guid, (DateTime LastFailure, FailureCounts Counts)> _failures = new();

    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The wait after the n-th failed attempt: 60 s, doubling, at most an hour.</summary>
    public static TimeSpan PauseFor(int attempts) =>
        attempts <= 1 ? Pause : attempts >= 12 ? MaxPause : TimeSpan.FromTicks(Math.Min(Pause.Ticks << (attempts - 1), MaxPause.Ticks));

    public bool MayAttempt(Guid document) => !_failures.TryGetValue(document, out var f) || Clock() - f.LastFailure >= PauseFor(f.Counts.Attempts);

    /// <summary>Records a failed attempt of this kind and returns the counts so far. A failure of another kind ends a run of timeouts ("three in a row").</summary>
    public FailureCounts Record(Guid document, FailureKind kind) =>
        _failures.AddOrUpdate(document,
            _ => (Clock(), Add(default, kind)),
            (_, old) => (Clock(), Add(old.Counts, kind))).Counts;

    private static FailureCounts Add(FailureCounts c, FailureKind kind) => new(
        c.Attempts + 1,
        c.Deterministic + (kind == FailureKind.Deterministic ? 1 : 0),
        kind == FailureKind.Timeout ? c.Timeouts + 1 : 0,
        c.Missing + (kind == FailureKind.Missing ? 1 : 0));

    /// <summary>Records a failed attempt and returns how many DETERMINISTIC failures the document has now had (an outage adds none).</summary>
    public int RecordFailure(Guid document, bool deterministic) => Record(document, deterministic ? FailureKind.Deterministic : FailureKind.Outage).Deterministic;

    public void Forget(Guid document) => _failures.TryRemove(document, out _);

    /// <summary>W2.9 red stub.</summary>
    public void ClearInfrastructurePauses() { }
}
