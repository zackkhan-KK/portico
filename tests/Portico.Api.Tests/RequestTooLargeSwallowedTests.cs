// Found on a REAL Kestrel (artifacts/w2/w2.2/round1-review/kestrel/): a body with no declared length (chunked) that grows past
// the limit trips the server's limit while the antiforgery filter is reading the form. The filter catches the exception and answers
// a bare 400, so the pipeline's 413 handler never saw it and a visitor with files got a blank page. TestServer enforces no request
// limits, so only a handler-level test with the same shape can pin it here.
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class RequestTooLargeSwallowedTests
{
    private sealed class FixedLimit(long? limit) : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; } = limit;
    }

    private sealed class TooLargeBody : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static DefaultHttpContext Context(Stream body, long? limit = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/register/commercial_registration";
        context.Request.Body = body;
        context.Request.ContentLength = 100;                    // a body is DECLARED
        context.Response.Body = new MemoryStream();
        var services = new ServiceCollection();
        services.AddSingleton(DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        services.AddLogging();
        context.RequestServices = services.BuildServiceProvider();
        if (limit is not null) context.Features.Set<IHttpMaxRequestBodySizeFeature>(new FixedLimit(limit));
        return context;
    }

    /// <summary>What the antiforgery filter does: read the body, and if that fails for ANY reason, answer a bare 400.</summary>
    private static Func<HttpContext, Func<Task>> SwallowsIntoA400 => context => async () =>
    {
        try { await context.Request.Body.ReadAsync(new byte[16]); }
        catch (Exception) { context.Response.StatusCode = StatusCodes.Status400BadRequest; }
    };

    private static async Task<string> BodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    [Fact]
    public async Task A_body_that_trips_the_size_limit_is_a_413_in_plain_words_even_when_a_filter_turned_it_into_a_400()
    {
        var context = Context(new TooLargeBody());

        await PublicIntakePipeline.AnswerTooLargeAsync(context, SwallowsIntoA400(context));

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
        Assert.Contains("Nothing was saved", await BodyAsync(context));
    }

    [Fact]
    public async Task A_400_for_any_other_reason_stays_a_400()
    {
        var context = Context(new MemoryStream(new byte[16]));

        await PublicIntakePipeline.AnswerTooLargeAsync(context, async () =>
        {
            await context.Request.Body.ReadAsync(new byte[16]);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        });

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.DoesNotContain("Nothing was saved", await BodyAsync(context));
    }

    [Fact]
    public async Task The_413_page_names_the_limit_the_server_applied_not_a_vague_phrase()
    {
        var context = Context(new TooLargeBody(), limit: 56L * 1024 * 1024);

        await PublicIntakePipeline.AnswerTooLargeAsync(context, SwallowsIntoA400(context));

        var html = await BodyAsync(context);
        Assert.Contains("56 MB", html);
        Assert.DoesNotContain("less than you sent", html);
    }

    [Fact]
    public async Task An_API_request_that_trips_the_limit_gets_the_API_error_even_when_swallowed()
    {
        var context = Context(new TooLargeBody());
        context.Request.Path = "/api/public/submissions";

        await PublicIntakePipeline.AnswerTooLargeAsync(context, SwallowsIntoA400(context));

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
        Assert.Contains("payload_too_large", await BodyAsync(context));
    }
}
