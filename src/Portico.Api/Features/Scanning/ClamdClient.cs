// STUB for the red run (W2.3 item 7). Replaced by the real client in the next commit.
namespace Portico.Api.Features.Scanning;

public enum ScanVerdict { Clean, Infected, Failed }
public sealed record ScanResult(ScanVerdict Verdict, string Detail);

public sealed record ClamdEndpoint(string? Host, int Port, string? UnixSocket, TimeSpan Timeout, long StreamMaxLength)
{
    public static ClamdEndpoint Parse(string text, TimeSpan timeout, long max) => new(text, 0, null, timeout, max);
}

public sealed class ClamdEndpointProvider(ClamdEndpoint initial)
{
    public ClamdEndpoint Current { get; set; } = initial;
}

public sealed class ClamdClient(ClamdEndpointProvider provider)
{
    // The stub is the dangerous shape on purpose: it says clean to everything.
    public Task<ScanResult> ScanAsync(Stream content, CancellationToken ct) => Task.FromResult(new ScanResult(ScanVerdict.Clean, "stub"));
}
