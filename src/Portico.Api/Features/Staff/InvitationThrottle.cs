// Throttle for claim invitations (review W1.1c round 1, item 6, security F4). Inviting sends mail and RETIRES the link already
// out, so an unthrottled caller (or a compromised reviewer session) can spam an owner and keep killing the link they were sent.
//   - one invitation per business per cooldown (Invitations:PerBusinessCooldownSeconds, default 600), and
//   - at most Invitations:PerStaffPerHour (default 30) per staff member per rolling hour.
// Decided BEFORE token_issue, so a refusal never retires the invitation already out. An attempt that does not end in a sent
// invitation (refused, not found, mail down) gives its slot back, and ONLY its own: TryAcquire returns a handle, and Release is
// a no-op unless that exact handle is still held, so a concurrent attempt's slot is never taken by mistake.
//
// Elapsed time is measured with the MONOTONIC clock (TimeProvider.GetTimestamp), so a step of the wall clock (NTP, an operator,
// a VM resume) neither ends a cooldown early nor holds one forever.
//
// DEPLOYMENT REQUIREMENT: ONE INSTANCE. The counters are in memory (app-side, no migration, as the brief asked), so each
// instance counts for itself and with N instances the real limits are N times these. Running more than one needs a shared
// store first; this is recorded in PILOT-READINESS (gap 9).
namespace Portico.Api.Features.Staff;

public class InvitationThrottle(IConfiguration config, TimeProvider clock, IHostEnvironment? environment = null)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    /// <summary>Outside Development and Testing the per-business cooldown is at least this many seconds: a smaller one is "no cooldown".</summary>
    public const int MinCooldownSecondsOutsideDevelopment = 60;
    private readonly TimeSpan _cooldown = Cooldown(config, environment);

    private static TimeSpan Cooldown(IConfiguration config, IHostEnvironment? environment)
    {
        var seconds = Math.Max(0, config.GetValue("Invitations:PerBusinessCooldownSeconds", 600));
        if (environment is not null && !(environment.IsDevelopment() || environment.IsEnvironment("Testing")) && seconds < MinCooldownSecondsOutsideDevelopment)
            throw new InvalidOperationException(
                $"Invitations:PerBusinessCooldownSeconds below {MinCooldownSecondsOutsideDevelopment} is refused outside Development and Testing (environment is '{environment.EnvironmentName}'): " +
                "a cooldown that short is no cooldown, and a test override must not reach a real deployment.");
        return TimeSpan.FromSeconds(seconds);
    }

    private readonly int _perStaffPerHour = Math.Max(1, config.GetValue("Invitations:PerStaffPerHour", 30));

    private static readonly TimeSpan PruneEvery = TimeSpan.FromMinutes(1);
    private readonly object _gate = new();
    private long _lastPrune;
    private readonly Dictionary<(Guid Tenant, Guid Business), Slot> _business = new();
    private readonly Dictionary<(Guid Tenant, Guid Staff), List<Slot>> _staff = new();

    /// <summary>One reserved attempt. Compared by reference.</summary>
    public sealed class Slot(Guid tenant, Guid staff, Guid business, long at)
    {
        public Guid Tenant { get; } = tenant;
        public Guid Staff { get; } = staff;
        public Guid Business { get; } = business;
        /// <summary>A monotonic timestamp (TimeProvider.GetTimestamp), not a date.</summary>
        public long At { get; } = at;
    }

    /// <summary>Either a held <see cref="Slot"/>, or how long until the attempt would be allowed.</summary>
    public readonly record struct Acquisition(Slot? Slot, TimeSpan RetryAfter)
    {
        public bool Granted => Slot is not null;
    }

    public virtual Acquisition TryAcquire(Guid tenant, Guid staff, Guid business)
    {
        var now = clock.GetTimestamp();
        lock (_gate)
        {
            Prune(now);
            if (_cooldown > TimeSpan.Zero && _business.TryGetValue((tenant, business), out var last))
            {
                var since = clock.GetElapsedTime(last.At, now);
                if (since < _cooldown) return new Acquisition(null, _cooldown - since);
            }

            if (!_staff.TryGetValue((tenant, staff), out var window)) _staff[(tenant, staff)] = window = [];
            window.RemoveAll(s => clock.GetElapsedTime(s.At, now) >= Hour);
            if (window.Count >= _perStaffPerHour) return new Acquisition(null, Hour - clock.GetElapsedTime(window[0].At, now));

            var slot = new Slot(tenant, staff, business, now);
            window.Add(slot);
            _business[(tenant, business)] = slot;
            return new Acquisition(slot, TimeSpan.Zero);
        }
    }

    /// <summary>Gives back the slot of an attempt that did not send an invitation. A handle that is no longer held changes nothing.</summary>
    public virtual void Release(Slot slot)
    {
        lock (_gate)
        {
            if (_staff.TryGetValue((slot.Tenant, slot.Staff), out var window)) window.Remove(slot);
            if (_business.TryGetValue((slot.Tenant, slot.Business), out var held) && ReferenceEquals(held, slot))
                _business.Remove((slot.Tenant, slot.Business));
        }
    }

    /// <summary>Drops what has expired, at most once a minute (so the work done under the lock per request is O(1) amortised, not O(keys)).</summary>
    private void Prune(long now)
    {
        if (clock.GetElapsedTime(_lastPrune, now) < PruneEvery && _lastPrune != 0) return;
        _lastPrune = now;
        foreach (var key in _business.Where(kv => clock.GetElapsedTime(kv.Value.At, now) >= _cooldown).Select(kv => kv.Key).ToList()) _business.Remove(key);
        foreach (var key in _staff.Where(kv => kv.Value.All(s => clock.GetElapsedTime(s.At, now) >= Hour)).Select(kv => kv.Key).ToList()) _staff.Remove(key);
    }
}
