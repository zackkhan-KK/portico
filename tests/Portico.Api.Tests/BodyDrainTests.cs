// W2.10 (gap 27): after the server answers 413 on a body it will not use, it reads and throws away what is still arriving, within a bound, before it lets the connection close.
// Without that, the close leaves megabytes unread in its receive buffer, the kernel answers with a reset, and the reset can overtake the 413: a registrant with a too-large
// post sees "connection reset" and nothing else. The bound keeps it honest: never more than twice the post cap, never longer than the body deadline, never a body that DECLARES
// more than the bound (nothing is read, the answer goes out and the connection closes as it did). What this proves is the drain itself; that a real browser-shaped post gets its
// 413 is proved against the real Kestrel by tests/e2e/request-limits.spec.ts (no Expect: 100-continue, 60 repeats, under load).
using Microsoft.AspNetCore.Http;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class BodyDrainTests
{
    private static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    /// <summary>A body that never ends and never gives a byte: a client that stopped sending without closing.</summary>
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Endless bytes: a chunked body that goes on and on.</summary>
    private sealed class EndlessStream : Stream
    {
        public long Served;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Served += count; return count; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { Served += buffer.Length; return ValueTask.FromResult(buffer.Length); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw failure;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw failure;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_declared_body_inside_the_bound_is_read_to_its_end_and_thrown_away()
    {
        using var body = new MemoryStream(new byte[5 * 1024 * 1024]);

        var outcome = await BodyDrain.DrainAsync(body, declared: body.Length, bound: 112L * 1024 * 1024, Plenty);

        Assert.Equal(DrainOutcome.Drained, outcome);
        Assert.Equal(body.Length, body.Position);                                 // every byte the client sent has been taken: nothing is left to turn the close into a reset
    }

    [Fact]
    public async Task A_body_that_declares_more_than_the_bound_is_not_read_at_all()
    {
        using var body = new MemoryStream(new byte[1024]);

        var outcome = await BodyDrain.DrainAsync(body, declared: 500L * 1024 * 1024, bound: 112L * 1024 * 1024, Plenty);

        Assert.Equal(DrainOutcome.OverTheBound, outcome);
        Assert.Equal(0, body.Position);
    }

    [Fact]
    public async Task A_body_with_no_declared_length_that_never_ends_is_read_up_to_the_bound_and_no_further()
    {
        var body = new EndlessStream();
        const long bound = 4L * 1024 * 1024;

        var outcome = await BodyDrain.DrainAsync(body, declared: null, bound, Plenty);

        Assert.Equal(DrainOutcome.OverTheBound, outcome);
        Assert.InRange(body.Served, bound, bound + 128 * 1024);                   // the bound, give or take one read: never unbounded
    }

    [Fact]
    public async Task A_client_that_stops_sending_holds_the_drain_for_the_budget_and_not_a_moment_longer()
    {
        var started = DateTime.UtcNow;

        // A drain with no budget never returns on a stalled body. The test must FAIL then, not hang: WaitAsync turns a hang into a TimeoutException after 10 seconds.
        var outcome = await BodyDrain.DrainAsync(new StalledStream(), declared: 1024 * 1024, bound: 112L * 1024 * 1024, TimeSpan.FromMilliseconds(250))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(DrainOutcome.TimedOut, outcome);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("bad-request")]
    [InlineData("disposed")]
    public async Task A_body_that_fails_while_it_is_read_is_a_Failed_outcome_never_an_exception(string kind)
    {
        Exception failure = kind switch
        {
            "io" => new IOException("the client went away"),
            "bad-request" => new BadHttpRequestException("too large", StatusCodes.Status413PayloadTooLarge),
            _ => new ObjectDisposedException("body"),
        };

        var outcome = await BodyDrain.DrainAsync(new FailingStream(failure), declared: 1024, bound: 1024 * 1024, Plenty);

        Assert.Equal(DrainOutcome.Failed, outcome);
    }

    [Fact]
    public async Task A_cancelled_request_ends_the_drain_quietly()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var outcome = await BodyDrain.DrainAsync(new StalledStream(), declared: 1024, bound: 1024 * 1024, Plenty, cancelled.Token);

        Assert.Equal(DrainOutcome.Failed, outcome);
    }

    [Fact]
    public void The_drain_bound_for_a_request_is_twice_the_limit_the_guard_enforces()
    {
        Assert.Equal(2L * 56 * 1024 * 1024, RequestTooLargeGuardAttribute.DrainBoundFor(56L * 1024 * 1024));
    }
}
