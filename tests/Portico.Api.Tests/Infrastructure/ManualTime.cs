namespace Portico.Api.Tests.Infrastructure;

/// <summary>A clock a test moves by hand. Only GetUtcNow is overridden: timers still run on real time.</summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
