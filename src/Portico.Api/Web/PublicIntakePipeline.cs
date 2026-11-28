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

public sealed class PublicIntakePipeline(IConfiguration configuration, IHostEnvironment environment, ILogger<PublicIntakePipeline> log) : IStartupFilter
{
    /// <summary>The longest a request's whole BODY may take to arrive when nothing says otherwise (Development and Testing only; the e2e run sets a short one).</summary>
    public const int DefaultBodyDeadlineSeconds = 300;

    /// <summary>The longest deadline that may be configured: an hour for one body is a hold on the server, not a deadline.</summary>
    public const int MaxBodyDeadlineSeconds = 3600;

    /// <summary>
    /// Intake:BodyDeadlineSeconds: whole seconds, at least 1. REQUIRED outside Development and Testing (a deadline nobody chose is a deploy that looks configured and is not), and a value that is
    /// not a positive whole number is refused everywhere, never clamped: the host stops at startup with a message that names the key.
    /// </summary>
    public static TimeSpan ResolveDeadline(IConfiguration configuration, IHostEnvironment environment)
    {
        var raw = configuration["Intake:BodyDeadlineSeconds"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing"))
                throw new InvalidOperationException("Intake:BodyDeadlineSeconds must be configured outside Development and Testing (whole seconds, at least 1): there is no default, because the deadline is a decision about how long one upload may hold the server.");
            return TimeSpan.FromSeconds(DefaultBodyDeadlineSeconds);
        }
        if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds < 1 || seconds > MaxBodyDeadlineSeconds)
            throw new InvalidOperationException($"Intake:BodyDeadlineSeconds must be a whole number of seconds, from 1 to {MaxBodyDeadlineSeconds} (it is '{raw}').");
        return TimeSpan.FromSeconds(seconds);
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var deadline = ResolveDeadline(configuration, environment);
        log.LogInformation("Intake:BodyDeadlineSeconds={Seconds}", (int)deadline.TotalSeconds);     // the form bin/count-probe.sh reads
        app.UseRequestTimeouts();
        // Before anything reads a body: the server's own cap on EVERY request, chunked or not. Only [RequestSizeLimit] on the form page raises it.
        app.Use((context, nextMiddleware) => { LimitEveryBody(context); return nextMiddleware(); });
        app.Use((context, nextMiddleware) => AnswerTooLargeAsync(context, () => nextMiddleware(), deadline));
        next(app);
    };

    /// <summary>A form with no files, a JSON call, a sign-in: none of them needs more than this. Only multipart (files) may be larger.</summary>
    public const long NonMultipartLimit = RequestTooLargeGuardAttribute.NonMultipartLimit;

    /// <summary>
    /// Caps the request body at 256 KB, whatever its content type (the cap is the default; the one page that takes files raises it with
    /// [RequestSizeLimit], and nothing else can receive more). It is the SERVER's limit
    /// (IHttpMaxRequestBodySizeFeature), so it holds for a chunked body that declares no length, which the declared-length guard cannot see.
    /// It never raises a lower limit, and it leaves a feature that can no longer be changed (the body was already started) alone.
    /// </summary>
    public static void LimitEveryBody(HttpContext context)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is null || feature.IsReadOnly) return;
        if (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > NonMultipartLimit) feature.MaxRequestBodySize = NonMultipartLimit;
    }

    public static bool IsMultipart(HttpRequest request) =>
        request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) == true;

    private const string TrippedKey = "Portico.RequestBodyLimitTripped";
    private const string RawBodyKey = "Portico.RequestBodyRaw";
    private const string DeadlineKey = "Portico.RequestBodyDeadlineUtc";

    /// <summary>The body stream exactly as the server gave it (before the limit watcher), and when the body's deadline falls: what BodyDrain needs.</summary>
    public static (Stream? Raw, DateTime? DeadlineUtc) DrainSource(HttpContext context) =>
        (context.Items.TryGetValue(RawBodyKey, out var raw) ? raw as Stream : null, context.Items.TryGetValue(DeadlineKey, out var due) ? due as DateTime? : null);

    /// <summary>
    /// Passes reads through and notes, on the request, that the server's size limit was hit while the body was being read.
    /// Needed because the exception does not always reach the handler below: the antiforgery filter reads the form first,
    /// catches whatever the read throws and answers a bare 400. Seen on a real Kestrel with a chunked 57 MB body.
    /// </summary>
    private const string TimedOutKey = "Portico.RequestBodyDeadlinePassed";

    /// <summary>
    /// Passes reads through and notes, on the request, that (a) the server's size limit was hit while the body was being read, or (b) the whole
    /// body took longer than its deadline. Needed because neither failure reaches the handler below: the antiforgery filter reads the form first,
    /// catches whatever the read throws and answers a bare 400 (seen on a real Kestrel with a chunked 57 MB body); and the framework's request
    /// timeout never fired for a body arriving at 300 bytes a second (seen on a real Kestrel, 360 s). The deadline covers the whole body, not each read.
    /// </summary>
    private sealed class LimitWatchingStream(Stream inner, HttpContext context, DateTime deadlineUtc) : Stream
    {
        private async ValueTask<int> WatchAsync(Func<CancellationToken, ValueTask<int>> read, CancellationToken ct)
        {
            var remaining = deadlineUtc - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw TimedOut();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(remaining);
            try { return await read(cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && cts.IsCancellationRequested) { throw TimedOut(); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { context.Items[TrippedKey] = true; throw; }
        }

        private BadHttpRequestException TimedOut()
        {
            context.Items[TimedOutKey] = true;
            return new BadHttpRequestException("The request body took too long to arrive.", StatusCodes.Status408RequestTimeout);
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (DateTime.UtcNow >= deadlineUtc) throw TimedOut();
            try { return inner.Read(buffer, offset, count); }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { context.Items[TrippedKey] = true; throw; }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WatchAsync(t => new ValueTask<int>(inner.ReadAsync(buffer, offset, count, t)), ct).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => WatchAsync(t => inner.ReadAsync(buffer, t), ct);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static async Task AnswerTooLargeAsync(HttpContext context, Func<Task> next, TimeSpan? bodyDeadline = null)
    {
        // Wherever a body is declared (a length above zero, or Transfer-Encoding), whatever the method: a DELETE with a body is a body. And for EVERY method but
        // GET, HEAD and OPTIONS even when none is declared: an HTTP/2 request carries its body in DATA frames and announces it with neither header, so waiting for a
        // header is waiting for something that never comes. (No claim about the protocol is needed: the deadline covers every method that may carry a body.)
        var mayCarryBody = !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) || HttpMethods.IsOptions(context.Request.Method));
        if (mayCarryBody || context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            // The body as the server hands it over, and when the whole body is due: what BodyDrain needs after a 413 (it reads the raw stream, which the watcher would stop at the
            // server's limit, and it must not outlive the deadline the watcher enforces).
            var deadline = DateTime.UtcNow + (bodyDeadline ?? TimeSpan.FromSeconds(DefaultBodyDeadlineSeconds));
            context.Items[RawBodyKey] = context.Request.Body;
            context.Items[DeadlineKey] = deadline;
            context.Request.Body = new LimitWatchingStream(context.Request.Body, context, deadline);
        }

        try
        {
            await next();
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge && !context.Response.HasStarted)
        {
            await WriteTooLargeAsync(context);
            return;
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status408RequestTimeout && !context.Response.HasStarted)
        {
            await WriteTimedOutAsync(context);
            return;
        }
        catch (BadHttpRequestException e) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = e.StatusCode;
            return;
        }

        if (context.Response.HasStarted) return;
        // The limit tripped (or the deadline passed) while something read the body and that something turned it into its own answer (a bare 400).
        // A bare 413 (no body) is the framework's own answer to the same trip, from an endpoint that read the body itself: dress that too.
        var bare413 = context.Response.StatusCode == StatusCodes.Status413PayloadTooLarge && context.Response.ContentType is null && context.Response.ContentLength is null;
        if (context.Items.ContainsKey(TimedOutKey) && context.Response.StatusCode != StatusCodes.Status408RequestTimeout) { await WriteTimedOutAsync(context); return; }
        if (context.Items.ContainsKey(TrippedKey) && (context.Response.StatusCode != StatusCodes.Status413PayloadTooLarge || bare413))
            await WriteTooLargeAsync(context);
    }

    private static async Task WriteTimedOutAsync(HttpContext context)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
        context.Response.Headers.Connection = "close";
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            await ApiErrors.Of(StatusCodes.Status408RequestTimeout, "request_timeout", "The request body took too long to arrive.").ExecuteAsync(context);
            return;
        }
        var assets = context.RequestServices.GetRequiredService<SiteAssets>();
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(RequestTooLargeGuardAttribute.TimedOutPage(assets.CssUrl, RequestTooLargeGuardAttribute.BackHref(context.Request)));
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
        await context.Response.WriteAsync(RequestTooLargeGuardAttribute.Page(assets.CssUrl, applied is { } bytes ? RequestTooLargeGuardAttribute.Describe(bytes) : "56 MB", RequestTooLargeGuardAttribute.BackHref(context.Request)));
    }
}
