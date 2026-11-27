// A scan that cannot run (clamd down, a timeout) must not be retried and audited on EVERY pass for the file, and a file that can NEVER be scanned (it is not the
// file that was uploaded, it is too big for clamd) must not be retried for ever. This remembers, per document and per process, when the last attempt failed and how
// many have:
//   * PAUSE. No new attempt until a pause has passed since the last failure: a minute after the first, then double each time, never more than an hour. So one outage
//     is a handful of audit rows per document, not one per pass, and a document that keeps failing gets out of the way of the ones behind it.
//   * GIVING UP counts only DETERMINISTIC failures (a checksum mismatch, a size clamd refuses): after five of those the document is 'skipped' (not checked, still
//     never released) with its reason audited. A clamd OUTAGE is not the document's fault and never gives up: the document stays pending, and is scanned when
//     clamd is back.
// A restart forgets all of it, which only grants a few more attempts.
using System.Collections.Concurrent;

namespace Portico.Api.Features.Scanning;

public sealed class ScanFailureLedger
{
    public const int GiveUpAfter = 5;
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxPause = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<Guid, (DateTime LastFailure, int Attempts, int Deterministic)> _failures = new();

    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The wait after the n-th failed attempt: 60 s, doubling, at most an hour.</summary>
    public static TimeSpan PauseFor(int attempts) =>
        attempts <= 1 ? Pause : attempts >= 12 ? MaxPause : TimeSpan.FromTicks(Math.Min(Pause.Ticks << (attempts - 1), MaxPause.Ticks));

    public bool MayAttempt(Guid document) => !_failures.TryGetValue(document, out var f) || Clock() - f.LastFailure >= PauseFor(f.Attempts);

    /// <summary>Records a failed attempt and returns how many DETERMINISTIC failures the document has now had (an outage adds none).</summary>
    public int RecordFailure(Guid document, bool deterministic) =>
        _failures.AddOrUpdate(document,
            _ => (Clock(), 1, deterministic ? 1 : 0),
            (_, old) => (Clock(), old.Attempts + 1, old.Deterministic + (deterministic ? 1 : 0))).Deterministic;

    public void Forget(Guid document) => _failures.TryRemove(document, out _);
}
