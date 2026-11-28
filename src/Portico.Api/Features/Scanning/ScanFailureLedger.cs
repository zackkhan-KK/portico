// A scan that cannot run (clamd down, a timeout) must not be retried and audited on EVERY pass for the file, and a file that can NEVER be scanned (it is not the
// file that was uploaded, it is too big for clamd, its file is gone) must not be retried for ever. This remembers, per document and per process, when the last attempt
// failed and how many have, BY KIND, and the rule that matters most is WHOSE FAULT a failure is:
//
//   The DOCUMENT's fault: spends attempts, doubles the wait (60 s, 2 min, ... at most an hour), and can end in a terminal state ('skipped': not checked, still never released).
//   * Deterministic (a checksum mismatch, a size clamd refuses, a storage key the store does not recognise): five of them and the document is 'skipped' with its reason audited.
//   * Missing (the stored file is not on disk): five attempts, or two once the document is more than a day old, and it is 'skipped'.
//   * Timeout: a document that times out three passes running WHILE OTHER FILES in those passes scan fine is the document's problem, not the daemon's: it is 'skipped'.
//
//   The INFRASTRUCTURE's fault: spends NOTHING and can never end a document (W2.9; W6's deploy-1 proof t1-clamd-down-long: a long clamd outage used to strand a registrant's
//   document for good). clamd unreachable, reset or empty, a timeout when nothing else in the pass got through, and the canaries failing (scan_paused) all land here. The only
//   effect is a flat one-minute pause (so a long outage is one audit row a minute per document, not one per pass) that does NOT grow, and that is cleared the moment clamd passes the
//   canaries again (ClearInfrastructurePauses), so the first pass after recovery looks at every pending document. A failure that is the infrastructure's also does not break a run of
//   timeouts that were the document's own.
//
// A restart forgets all of it, which only grants a few more attempts.
using System.Collections.Concurrent;

namespace Portico.Api.Features.Scanning;

public enum FailureKind { Infrastructure, Deterministic, Timeout, Missing }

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

    private sealed record Entry(DateTime LastFileFailure, FailureCounts Counts, DateTime InfrastructureUntil);

    private readonly ConcurrentDictionary<Guid, Entry> _failures = new();

    /// <summary>The clock; tests replace it.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The wait after the n-th failed attempt that was the document's own: 60 s, doubling, at most an hour.</summary>
    public static TimeSpan PauseFor(int attempts) =>
        attempts <= 1 ? Pause : attempts >= 12 ? MaxPause : TimeSpan.FromTicks(Math.Min(Pause.Ticks << (attempts - 1), MaxPause.Ticks));

    public bool MayAttempt(Guid document)
    {
        if (!_failures.TryGetValue(document, out var e)) return true;
        var now = Clock();
        if (now < e.InfrastructureUntil) return false;
        return e.Counts.Attempts == 0 || now - e.LastFileFailure >= PauseFor(e.Counts.Attempts);
    }

    /// <summary>Records a failed attempt of this kind and returns the counts so far. An infrastructure failure changes no count. A failure of another kind ends a run of timeouts ("three in a row").</summary>
    public FailureCounts Record(Guid document, FailureKind kind) =>
        _failures.AddOrUpdate(document,
            _ => New(kind),
            (_, old) => kind == FailureKind.Infrastructure
                ? old with { InfrastructureUntil = Clock() + Pause }
                : new Entry(Clock(), Add(old.Counts, kind), old.InfrastructureUntil)).Counts;

    private Entry New(FailureKind kind) => kind == FailureKind.Infrastructure
        ? new Entry(default, default, Clock() + Pause)
        : new Entry(Clock(), Add(default, kind), default);

    private static FailureCounts Add(FailureCounts c, FailureKind kind) => new(
        c.Attempts + 1,
        c.Deterministic + (kind == FailureKind.Deterministic ? 1 : 0),
        kind == FailureKind.Timeout ? c.Timeouts + 1 : 0,
        c.Missing + (kind == FailureKind.Missing ? 1 : 0));

    /// <summary>Records a failed attempt and returns how many DETERMINISTIC failures the document has now had (an infrastructure failure adds none).</summary>
    public int RecordFailure(Guid document, bool deterministic) => Record(document, deterministic ? FailureKind.Deterministic : FailureKind.Infrastructure).Deterministic;

    /// <summary>clamd passes the canaries again: every document held back only by an infrastructure pause may be looked at now. What the file's own failures earned stays.</summary>
    public void ClearInfrastructurePauses()
    {
        foreach (var (id, entry) in _failures)
        {
            if (entry.InfrastructureUntil == default) continue;
            _failures.TryUpdate(id, entry with { InfrastructureUntil = default }, entry);      // an entry with no attempt of its own is then free (MayAttempt: no attempts, no pause); Forget removes it with the verdict
        }
    }

    public void Forget(Guid document) => _failures.TryRemove(document, out _);
}
