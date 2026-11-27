namespace Portico.Api.Tests.Infrastructure;

/// <summary>
/// A clock a test moves by hand. UtcNow and the monotonic timestamp advance together with <see cref="Advance"/>; the wall clock alone
/// can be jumped with <see cref="JumpWallClock"/> (an operator or NTP stepping it), which must not change anything that measures elapsed time.
/// </summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _utc = start;
    private long _ticks;

    public override DateTimeOffset GetUtcNow() => _utc;
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Advance(TimeSpan by) { _utc += by; _ticks += by.Ticks; }
    public void JumpWallClock(TimeSpan by) => _utc += by;
}
