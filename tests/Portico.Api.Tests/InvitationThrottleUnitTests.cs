// The throttle's own rules, on a clock the test moves (review W1.1c round 1: no sleeping, the rolling hour is tested, and a
// release gives back the slot of ITS attempt and nothing else).
using Microsoft.Extensions.Configuration;
using Portico.Api.Features.Staff;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class InvitationThrottleUnitTests
{
    private static (InvitationThrottle Throttle, ManualTime Clock) Make(int cooldownSeconds, int perStaffPerHour)
    {
        var clock = new ManualTime(DateTimeOffset.Parse("2026-11-27T10:00:00Z"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Invitations:PerBusinessCooldownSeconds"] = cooldownSeconds.ToString(), ["Invitations:PerStaffPerHour"] = perStaffPerHour.ToString(),
        }).Build();
        return (new InvitationThrottle(config, clock), clock);
    }

    private static readonly Guid Tenant = Guid.NewGuid();

    [Fact]
    public void The_business_cooldown_holds_until_it_has_passed_and_then_ends()
    {
        var (throttle, clock) = Make(cooldownSeconds: 600, perStaffPerHour: 100);
        var staff = Guid.NewGuid(); var business = Guid.NewGuid();

        Assert.True(throttle.TryAcquire(Tenant, staff, business).Granted);
        clock.Advance(TimeSpan.FromSeconds(599));
        var refused = throttle.TryAcquire(Tenant, staff, business);
        Assert.False(refused.Granted);
        Assert.Equal(TimeSpan.FromSeconds(1), refused.RetryAfter);
        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);          // another business is not held up
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(throttle.TryAcquire(Tenant, staff, business).Granted);                 // the cooldown ended on the dot
    }

    [Fact]
    public void The_staff_cap_is_a_rolling_hour_not_a_fixed_window()
    {
        var (throttle, clock) = Make(cooldownSeconds: 0, perStaffPerHour: 2);
        var staff = Guid.NewGuid();

        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);           // t0
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);           // t0 + 30 min
        clock.Advance(TimeSpan.FromMinutes(29));                                           // t0 + 59 min: both still inside the hour
        var refused = throttle.TryAcquire(Tenant, staff, Guid.NewGuid());
        Assert.False(refused.Granted);
        Assert.Equal(TimeSpan.FromMinutes(1), refused.RetryAfter);                         // the first one leaves the window in a minute
        clock.Advance(TimeSpan.FromMinutes(2));                                            // t0 + 61 min: the first has rolled out, the second has not
        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);
        Assert.False(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);          // 30 min + 61 min: still two inside the hour
        clock.Advance(TimeSpan.FromMinutes(30));                                           // t0 + 91 min: the second has rolled out too
        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);
    }

    [Fact]
    public void One_staff_members_cap_is_not_anothers()
    {
        var (throttle, _) = Make(cooldownSeconds: 0, perStaffPerHour: 1);
        Assert.True(throttle.TryAcquire(Tenant, Guid.NewGuid(), Guid.NewGuid()).Granted);
        Assert.True(throttle.TryAcquire(Tenant, Guid.NewGuid(), Guid.NewGuid()).Granted);
    }

    [Fact]
    public void Releasing_an_attempt_gives_back_its_own_slot_and_leaves_the_other_attempts_slot_counted()
    {
        var (throttle, clock) = Make(cooldownSeconds: 0, perStaffPerHour: 2);
        var staff = Guid.NewGuid();

        var first = throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Slot!;              // t0
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);           // t0 + 30 min: a second attempt in flight
        throttle.Release(first);                                                           // the FIRST failed: its slot (the older one) goes back

        clock.Advance(TimeSpan.FromMinutes(31));                                           // t0 + 61 min: the first's hour is over, the second's is not
        Assert.True(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);           // one slot is free (cap 2, the second still counts)
        Assert.False(throttle.TryAcquire(Tenant, staff, Guid.NewGuid()).Granted);          // and now the cap is reached: the second was NOT taken back
    }

    [Fact]
    public void A_handle_released_twice_or_after_its_business_was_reserved_again_changes_nothing()
    {
        var (throttle, _) = Make(cooldownSeconds: 600, perStaffPerHour: 100);
        var staff = Guid.NewGuid(); var business = Guid.NewGuid();

        var first = throttle.TryAcquire(Tenant, staff, business).Slot!;
        throttle.Release(first);
        var second = throttle.TryAcquire(Tenant, staff, business).Slot!;                   // the business was free again and is reserved by a NEW attempt
        throttle.Release(first);                                                           // the stale handle: a no-op

        Assert.False(throttle.TryAcquire(Tenant, staff, business).Granted);                // the second attempt's reservation still stands
        throttle.Release(second);
        Assert.True(throttle.TryAcquire(Tenant, staff, business).Granted);
    }

    [Fact]
    public async Task Concurrent_attempts_for_one_staff_member_never_exceed_the_cap_and_a_release_only_frees_its_own()
    {
        var (throttle, _) = Make(cooldownSeconds: 0, perStaffPerHour: 10);
        var staff = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => throttle.TryAcquire(Tenant, staff, Guid.NewGuid()))));
        var granted = results.Where(r => r.Granted).Select(r => r.Slot!).ToList();
        Assert.Equal(10, granted.Count);

        foreach (var slot in granted.Take(4)) throttle.Release(slot);                      // four fail
        var again = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => throttle.TryAcquire(Tenant, staff, Guid.NewGuid()))));
        Assert.Equal(4, again.Count(r => r.Granted));                                      // exactly the four freed, no more, no fewer
    }
}
