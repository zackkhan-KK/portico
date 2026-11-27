// The guard must not trust a framing heuristic (review W1.1c round 2, blocker 1). CarriesBody used to return false on
// "Content-Length: 0" BEFORE looking at Transfer-Encoding, so a request announcing both skipped the guard, and a body that then
// trickled held whatever the pipeline holds (a portico_app connection).
//
// Real Kestrel normalises that header pair itself and so does TestServer, so neither can reach the branch (RawSocketBodyGuardTests
// pin what Kestrel does with the pair). The middleware can be handed exactly the request a less careful server or proxy would
// forward, which is what this does: a DefaultHttpContext that says Content-Length: 0 and Transfer-Encoding, and a body that
// never finishes. The guard must stop it at the deadline, whatever the headers claim, and must not let it through to the pipeline.
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

public sealed class TransferEncodingBypassTests
{
    private sealed class NeverEndingBody : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);   // a client that has sent some bytes and now trickles forever
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<(int Status, bool ReachedThePipeline, TimeSpan Elapsed)> RunAsync(string method, Action<HttpRequest> frame)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Http:BodyReadTimeoutSeconds"] = "1" }).Build();
        var reached = false;
        var guard = new RequestBodyGuardMiddleware(_ => { reached = true; return Task.CompletedTask; }, config);
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Response.Body = new MemoryStream();
        ctx.Request.Method = method;
        ctx.Request.Path = "/api/auth/staff/login";
        ctx.Request.Body = new NeverEndingBody();
        frame(ctx.Request);

        var started = DateTime.UtcNow;
        await guard.InvokeAsync(ctx).WaitAsync(TimeSpan.FromSeconds(6));
        return (ctx.Response.StatusCode, reached, DateTime.UtcNow - started);
    }

    [Theory]
    [InlineData("POST", "Transfer-Encoding", "chunked", 0L)]       // Content-Length: 0 AND Transfer-Encoding
    [InlineData("POST", "Transfer-encoding", "ChUnKeD", 0L)]       // mixed case
    [InlineData("POST", "Transfer-Encoding", "chunked", 3L)]       // Transfer-Encoding AND Content-Length: 3
    [InlineData("DELETE", "Transfer-Encoding", "chunked", 0L)]     // and the method is not what decides
    public async Task A_body_that_never_finishes_is_stopped_at_the_deadline_whatever_the_framing_headers_claim(string method, string header, string value, long contentLength)
    {
        var (status, reached, elapsed) = await RunAsync(method, r => { r.Headers[header] = value; r.ContentLength = contentLength; });

        Assert.False(reached, "the request got past the guard with a body that never finishes");
        Assert.Equal(StatusCodes.Status408RequestTimeout, status);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"stopped after {elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public async Task A_body_with_no_framing_headers_at_all_is_bounded_too()
    {
        // No Content-Length, no Transfer-Encoding: the guard does not guess whether a body exists, it reads (a bodyless request hits EOF at once).
        var (status, reached, _) = await RunAsync("POST", _ => { });

        Assert.False(reached);
        Assert.Equal(StatusCodes.Status408RequestTimeout, status);
    }

    [Fact]
    public async Task A_request_with_no_body_goes_straight_through()
    {
        var config = new ConfigurationBuilder().Build();
        var reached = false;
        var guard = new RequestBodyGuardMiddleware(_ => { reached = true; return Task.CompletedTask; }, config);
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/api/staff/me";
        ctx.Request.Body = Stream.Null;

        await guard.InvokeAsync(ctx);

        Assert.True(reached);
    }
}
