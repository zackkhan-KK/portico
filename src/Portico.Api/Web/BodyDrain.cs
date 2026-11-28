// W2.10 red stub: no drain yet.
namespace Portico.Api.Web;

public enum DrainOutcome { Drained, OverTheBound, TimedOut, Failed }

public static class BodyDrain
{
    public static Task<DrainOutcome> DrainAsync(Stream body, long? declared, long bound, TimeSpan budget, CancellationToken ct = default) => Task.FromResult(DrainOutcome.Drained);
}
