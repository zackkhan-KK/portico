// The clamd client, against a fake TCP clamd. Contract item 7: the client FAILS CLOSED. Anything that is not a clean
// reply, and only that, is "not scanned": unreachable, a refused connection, a timeout, a reset, a size-exceeded reply,
// a reply nobody expected. Nothing here ever returns Clean by default.
using Portico.Api.Features.Scanning;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class ClamdClientTests
{
    private static ClamdClient Client(string endpoint, double timeoutSeconds = 5, long max = 10 * 1024 * 1024) =>
        new(new ClamdEndpointProvider(ClamdEndpoint.Parse(endpoint, TimeSpan.FromSeconds(timeoutSeconds), max)));

    private static Stream Bytes(int n) => new MemoryStream(Enumerable.Range(0, n).Select(i => (byte)(i % 251)).ToArray());

    // ---- the verdicts ----------------------------------------------------------------

    [Fact]
    public async Task OK_is_the_only_clean()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };

        var result = await Client(clamd.Endpoint).ScanAsync(Bytes(5000), default);

        Assert.Equal(ScanVerdict.Clean, result.Verdict);
    }

    [Fact]
    public async Task FOUND_is_infected_and_names_the_signature()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: Eicar-Test-Signature FOUND" };

        var result = await Client(clamd.Endpoint).ScanAsync(Bytes(100), default);

        Assert.Equal(ScanVerdict.Infected, result.Verdict);
        Assert.Contains("Eicar-Test-Signature", result.Detail);
    }

    [Theory]
    [InlineData("INSTREAM size limit exceeded. ERROR")]
    [InlineData("stream: ERROR")]
    [InlineData("")]
    [InlineData("stream: something nobody expected")]
    [InlineData("stream: OK but not at the end FOUND")]   // contains both words: FOUND wins, never clean
    [InlineData("stream: Foo.Bar FOUND and then more text")]   // FOUND in the MIDDLE of a reply: still never clean
    public async Task Any_other_reply_is_not_clean(string reply)
    {
        using var clamd = new FakeClamd { ReplyText = reply };

        var result = await Client(clamd.Endpoint).ScanAsync(Bytes(100), default);

        Assert.NotEqual(ScanVerdict.Clean, result.Verdict);
    }

    [Fact]
    public async Task A_size_exceeded_reply_is_a_scan_failure_not_a_verdict()
    {
        using var clamd = new FakeClamd { ReplyText = "INSTREAM size limit exceeded. ERROR" };

        var result = await Client(clamd.Endpoint).ScanAsync(Bytes(100), default);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Contains("size", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    // ---- the failures: all closed ----------------------------------------------------------------

    [Fact]
    public async Task An_unreachable_clamd_is_a_failure()
    {
        var result = await Client(FakeClamd.ClosedEndpoint()).ScanAsync(Bytes(100), default);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Contains("unreachable", result.Detail);
    }

    [Fact]
    public async Task A_clamd_that_never_answers_is_a_timeout_failure_within_the_limit()
    {
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        var started = DateTime.UtcNow;

        var result = await Client(clamd.Endpoint, timeoutSeconds: 1).ScanAsync(Bytes(100), default);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Contains("timeout", result.Detail);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4), "the timeout did not cut the wait short");
    }

    [Theory]
    [InlineData(FakeClamd.Mode.CloseWithoutReply)]
    [InlineData(FakeClamd.Mode.ReadThenReset)]
    public async Task A_clamd_that_closes_or_resets_without_a_reply_is_a_failure(FakeClamd.Mode mode)
    {
        using var clamd = new FakeClamd { Behaviour = mode };

        var result = await Client(clamd.Endpoint).ScanAsync(Bytes(100), default);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
    }

    [Fact]
    public async Task A_stream_longer_than_the_clamd_limit_is_refused_before_a_byte_is_sent()
    {
        using var clamd = new FakeClamd();

        var result = await Client(clamd.Endpoint, max: 1000).ScanAsync(Bytes(1001), default);

        Assert.Equal(ScanVerdict.Failed, result.Verdict);
        Assert.Contains("size", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, clamd.Connections);               // never even connected
    }

    [Fact]
    public async Task A_stream_exactly_at_the_limit_is_scanned()
    {
        using var clamd = new FakeClamd();

        var result = await Client(clamd.Endpoint, max: 1000).ScanAsync(Bytes(1000), default);

        Assert.Equal(ScanVerdict.Clean, result.Verdict);
    }

    [Fact]
    public async Task A_caller_that_cancels_gets_the_cancellation_not_a_clean()
    {
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(clamd.Endpoint, timeoutSeconds: 30).ScanAsync(Bytes(100), cts.Token));
    }

    // ---- the protocol ----------------------------------------------------------------

    [Fact]
    public async Task The_file_is_streamed_with_INSTREAM_framing_and_a_terminator()
    {
        using var clamd = new FakeClamd();

        await Client(clamd.Endpoint).ScanAsync(Bytes(100_000), default);

        Assert.Equal("zINSTREAM", clamd.Command);
        Assert.Equal(100_000, clamd.PayloadBytes);
        Assert.True(clamd.SawTerminator);
        Assert.True(clamd.Chunks > 1);                      // chunked, not one giant buffer
        Assert.True(clamd.MaxChunk <= 64 * 1024);
    }

    [Fact]
    public async Task An_empty_stream_is_still_a_valid_scan_and_is_terminated()
    {
        using var clamd = new FakeClamd();

        var result = await Client(clamd.Endpoint).ScanAsync(Bytes(0), default);

        Assert.Equal(ScanVerdict.Clean, result.Verdict);
        Assert.True(clamd.SawTerminator);
    }

    // ---- the endpoint setting ----------------------------------------------------------------

    [Theory]
    [InlineData("tcp://clamav:3310", "clamav", 3310, null)]
    [InlineData("tcp://127.0.0.1:3310", "127.0.0.1", 3310, null)]
    [InlineData("clamav:3310", "clamav", 3310, null)]
    [InlineData("unix:///var/run/clamav/clamd.ctl", null, 0, "/var/run/clamav/clamd.ctl")]
    public void The_endpoint_setting_is_tcp_host_port_or_a_unix_socket(string text, string? host, int port, string? socket)
    {
        var e = ClamdEndpoint.Parse(text, TimeSpan.FromSeconds(1), 1000);

        Assert.Equal(host, e.Host);
        Assert.Equal(port, e.Port);
        Assert.Equal(socket, e.UnixSocket);
    }

    [Theory]
    [InlineData("")]
    [InlineData("tcp://")]
    [InlineData("tcp://host")]
    [InlineData("tcp://host:notaport")]
    [InlineData("unix://")]
    public void A_malformed_endpoint_is_refused_at_startup_not_ignored(string text) =>
        Assert.Throws<InvalidOperationException>(() => ClamdEndpoint.Parse(text, TimeSpan.FromSeconds(1), 1000));
}
