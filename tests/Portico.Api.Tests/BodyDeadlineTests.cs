// W2.2 round 2, security 4 (item 6): a body that arrives just fast enough to stay above Kestrel's minimum data rate (about 300 bytes a second)
// must still be ended by a deadline on the whole body. The first real-Kestrel run (artifacts/w2/w2.2/round2/slow-drip/drip-300Bps.txt) found the
// framework's request timeout did NOT end it: nothing observed the timer while the body was being read. The pipeline now keeps its own deadline on
// every body read and, when it passes, answers 408 in plain words even if a filter turned the failure into a 400.
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class BodyDeadlineTests
{
    /// <summary>A body that never delivers a byte: it waits until the token it is given says stop.</summary>
    private sealed class Stalled : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static DefaultHttpContext Context(Stream body, string path = "/register/commercial_registration", CancellationToken aborted = default)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.ContentType = "multipart/form-data; boundary=x";
        context.Request.ContentLength = 100;                    // a body is DECLARED: that is what the deadline is for
        context.Request.Body = body;
        context.Response.Body = new MemoryStream();
        context.RequestAborted = aborted;
        var services = new ServiceCollection();
        services.AddSingleton(DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        services.AddLogging();
        context.RequestServices = services.BuildServiceProvider();
        return context;
    }

    /// <summary>What the antiforgery filter does: read the body, and if that fails for ANY reason, answer a bare 400.</summary>
    private static Func<Task> ReadAndSwallow(HttpContext context) => async () =>
    {
        try { await context.Request.Body.ReadAsync(new byte[16], context.RequestAborted); }
        catch (Exception) { context.Response.StatusCode = StatusCodes.Status400BadRequest; }
    };

    private static async Task<string> BodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    [Fact]
    public async Task A_body_that_has_not_finished_by_the_deadline_is_a_408_in_plain_words_even_when_a_filter_made_it_a_400()
    {
        var context = Context(new Stalled());

        var started = DateTime.UtcNow;
        await PublicIntakePipeline.AnswerTooLargeAsync(context, ReadAndSwallow(context), bodyDeadline: TimeSpan.FromMilliseconds(150));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "the stalled read was ended by the deadline, not left to run");
        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
        var html = await BodyAsync(context);
        Assert.Contains("took too long", html);
        Assert.Contains("Nothing was saved", html);
    }

    // ---- round 4, security 4: HTTP/2 can carry a body with neither Content-Length nor Transfer-Encoding ----------------------------------------------------------------

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task A_body_with_no_declared_length_and_no_transfer_encoding_is_still_under_the_deadline_for_every_method_but_the_safe_ones(string method)
    {
        // An HTTP/2 request carries its body in DATA frames: nothing in its headers announces one. The wrapper cannot wait for a header that is never sent.
        var context = Context(new Stalled());
        context.Request.Method = method;
        context.Request.ContentLength = null;
        Assert.False(context.Request.Headers.ContainsKey("Transfer-Encoding"));

        var run = PublicIntakePipeline.AnswerTooLargeAsync(context, ReadAndSwallow(context), bodyDeadline: TimeSpan.FromMilliseconds(150));
        var ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))) == run;       // a red run FAILS here; it does not hang the suite

        Assert.True(ended, "the stalled read was not ended by the deadline: the body was never wrapped");
        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public async Task A_safe_method_with_no_declared_body_is_not_wrapped_and_is_never_held_to_a_deadline(string method)
    {
        var context = Context(new Stalled());
        context.Request.Method = method;
        context.Request.ContentLength = null;
        var original = context.Request.Body;
        var sawBody = (Stream?)null;

        await PublicIntakePipeline.AnswerTooLargeAsync(context, () => { sawBody = context.Request.Body; return Task.CompletedTask; }, bodyDeadline: TimeSpan.FromMilliseconds(150));

        Assert.Same(original, sawBody);                                              // the handler got the request's own body stream, untouched
    }

    [Fact]
    public async Task An_API_body_past_the_deadline_gets_the_API_error()
    {
        var context = Context(new Stalled(), path: "/api/public/submissions");

        await PublicIntakePipeline.AnswerTooLargeAsync(context, ReadAndSwallow(context), bodyDeadline: TimeSpan.FromMilliseconds(150));

        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
        Assert.Contains("request_timeout", await BodyAsync(context));
    }

    [Fact]
    public async Task A_body_that_arrives_in_time_is_untouched()
    {
        var context = Context(new MemoryStream(new byte[16]));

        await PublicIntakePipeline.AnswerTooLargeAsync(context, async () => { await context.Request.Body.ReadAsync(new byte[16]); context.Response.StatusCode = 200; },
            bodyDeadline: TimeSpan.FromSeconds(30));

        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task The_visitor_leaving_is_not_reported_as_a_timeout()
    {
        using var gone = new CancellationTokenSource();
        var context = Context(new Stalled(), aborted: gone.Token);
        gone.CancelAfter(100);

        await PublicIntakePipeline.AnswerTooLargeAsync(context, ReadAndSwallow(context), bodyDeadline: TimeSpan.FromSeconds(30));

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);          // the filter's own answer stands; nothing to say to nobody
        Assert.DoesNotContain("took too long", await BodyAsync(context));
    }

    [Fact]
    public async Task The_deadline_is_for_the_whole_body_not_per_read()
    {
        // Two reads that each finish in 60 ms against a 100 ms deadline: the second one is past it.
        var context = Context(new Slow(TimeSpan.FromMilliseconds(60)));

        await PublicIntakePipeline.AnswerTooLargeAsync(context, async () =>
        {
            try { for (var i = 0; i < 4; i++) await context.Request.Body.ReadAsync(new byte[1], context.RequestAborted); }
            catch (Exception) { context.Response.StatusCode = StatusCodes.Status400BadRequest; }
        }, bodyDeadline: TimeSpan.FromMilliseconds(100));

        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
    }

    private sealed class Slow(TimeSpan perRead) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(perRead, ct);
            buffer.Span[0] = 1;
            return 1;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
