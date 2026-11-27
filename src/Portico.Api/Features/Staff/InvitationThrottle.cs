// Throttle for claim invitations (review W1.1c round 1, item 6, security F4). Inviting sends mail and RETIRES the link already
// out, so an unthrottled caller (or a compromised reviewer session) can spam an owner and keep killing the link they were sent.
//   - one invitation per business per cooldown (Invitations:PerBusinessCooldownSeconds, default 600), and
//   - at most Invitations:PerStaffPerHour (default 30) per staff member per rolling hour.
// Decided BEFORE token_issue, so a refusal never retires the invitation already out. An attempt that does not end in a sent
// invitation (refused, not found, mail down) gives its slot back. App-side and in memory, as the brief asked (no migration):
// each instance counts for itself, so with N instances the real limits are N times these. A shared store is the follow-up if
// the deployment runs more than one.
using System.Collections.Concurrent;

namespace Portico.Api.Features.Staff;

public sealed class InvitationThrottle(IConfiguration config, TimeProvider clock)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly TimeSpan _cooldown = TimeSpan.FromSeconds(Math.Max(0, config.GetValue("Invitations:PerBusinessCooldownSeconds", 600)));
    private readonly int _perStaffPerHour = Math.Max(1, config.GetValue("Invitations:PerStaffPerHour", 30));

    private readonly object _gate = new();
    private readonly Dictionary<(Guid Tenant, Guid Business), DateTimeOffset> _business = new();
    private readonly Dictionary<(Guid Tenant, Guid Staff), Queue<DateTimeOffset>> _staff = new();

    /// <summary>Reserves a slot. Null means go ahead; otherwise how long until it would be allowed.</summary>
    public TimeSpan? TryAcquire(Guid tenant, Guid staff, Guid business)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            if (_cooldown > TimeSpan.Zero && _business.TryGetValue((tenant, business), out var last) && now - last < _cooldown)
                return _cooldown - (now - last);

            if (!_staff.TryGetValue((tenant, staff), out var window)) _staff[(tenant, staff)] = window = new Queue<DateTimeOffset>();
            while (window.Count > 0 && now - window.Peek() >= Hour) window.Dequeue();
            if (window.Count >= _perStaffPerHour) return Hour - (now - window.Peek());

            window.Enqueue(now);
            _business[(tenant, business)] = now;
            return null;
        }
    }

    /// <summary>Gives back a slot taken by <see cref="TryAcquire"/> for an attempt that did not send an invitation.</summary>
    public void Release(Guid tenant, Guid staff, Guid business)
    {
        lock (_gate)
        {
            _business.Remove((tenant, business));
            if (_staff.TryGetValue((tenant, staff), out var window) && window.Count > 0)
            {
                // The newest entry is the one this attempt added (a slot is only ever released by its own attempt, newest last).
                var keep = window.ToArray();
                window.Clear();
                foreach (var t in keep.Take(keep.Length - 1)) window.Enqueue(t);
            }
        }
    }

    private void Prune(DateTimeOffset now)
    {
        if (_business.Count < 1024 && _staff.Count < 1024) return;
        foreach (var key in _business.Where(kv => now - kv.Value >= _cooldown).Select(kv => kv.Key).ToList()) _business.Remove(key);
        foreach (var key in _staff.Where(kv => kv.Value.Count == 0 || now - kv.Value.Peek() >= Hour && now - kv.Value.Last() >= Hour).Select(kv => kv.Key).ToList()) _staff.Remove(key);
    }
}
