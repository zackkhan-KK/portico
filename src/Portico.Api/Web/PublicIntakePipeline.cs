// Request handling that has to sit in FRONT of routing, added through an IStartupFilter so Program.cs's pipeline is untouched.
//
//  1. A request timeout of five minutes (RequestTimeoutOptions.DefaultPolicy). A body sent a byte at a time cannot hold a
//     connection and a worker for longer than that; Kestrel's own minimum data rate cuts the slowest ones sooner.
//  2. BadHttpRequestException with status 413 becomes a 413 in plain words. The RequestTooLargeGuard answers a request that
//     DECLARES too much; this catches the one that declares nothing (chunked) or lies and trips the server's limit while its
//     body is being read, which would otherwise be a bare 400 or the pipeline's JSON 500. HTML requests get the page,
//     /api requests get the API's JSON error. Any other bad request keeps its own status.
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Portico.Api.Infrastructure.Http;

namespace Portico.Api.Web;

public sealed class PublicIntakePipeline : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseRequestTimeouts();
        app.Use((context, nextMiddleware) => AnswerTooLargeAsync(context, () => nextMiddleware()));
        next(app);
    };

    private const string TrippedKey = "Portico.RequestBodyLimitTripped";

    /// <summary>
    /// Passes reads through and notes, on the request, that the server's size limit was hit while the body was being read.
    /// Needed because the exception does not always reach the handler below: the antiforgery filter reads the form first,
    /// catches whatever the read throws and answers a bare 400. Seen on a real Kestrel with a chunked 57 MB body.
    /// </summary>
    private sealed class LimitWatchingStream(Stream inner, HttpContext context) : Stream
    {
        private async ValueTask<int> WatchAsync(Func<ValueTask<int>> read)
        {
            try { return await read(); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { context.Items[TrippedKey] = true; throw; }
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { context.Items[TrippedKey] = true; throw; }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WatchAsync(() => new ValueTask<int>(inner.ReadAsync(buffer, offset, count, ct))).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => WatchAsync(() => inner.ReadAsync(buffer, ct));
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static async Task AnswerTooLargeAsync(HttpContext context, Func<Task> next)
    {
        if (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method))
            context.Request.Body = new LimitWatchingStream(context.Request.Body, context);

        try
        {
            await next();
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            await WriteTooLargeAsync(context);
            return;
        }
        catch (BadHttpRequestException e) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = e.StatusCode;
            return;
        }

        // The limit tripped while something read the body and that something turned it into its own answer (a bare 400).
        if (context.Items.ContainsKey(TrippedKey) && !context.Response.HasStarted && context.Response.StatusCode != StatusCodes.Status413PayloadTooLarge)
            await WriteTooLargeAsync(context);
    }

    private static async Task WriteTooLargeAsync(HttpContext context)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            await ApiErrors.Of(StatusCodes.Status413PayloadTooLarge, "payload_too_large", "The request body is too large.").ExecuteAsync(context);
            return;
        }
        var assets = context.RequestServices.GetRequiredService<SiteAssets>();
        // The limit the server actually applied to this request (56 MB for the form), so the page can say what to stay under.
        var applied = context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(RequestTooLargeGuardAttribute.Page(assets.CssUrl, applied is { } bytes ? RequestTooLargeGuardAttribute.Describe(bytes) : "56 MB"));
    }
}
