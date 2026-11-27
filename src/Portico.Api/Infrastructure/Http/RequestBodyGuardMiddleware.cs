// Reads a request's body BEFORE any database connection is opened, bounded in size and in time.
//
// Why: the session-context middleware opens a portico_app connection for every /api request, ahead of routing and body
// binding. A client that sends its body a byte at a time (or promises one and never finishes it) would hold that
// connection for as long as it likes, and a few dozen such clients exhaust the pool for everyone (review W1.1c round 1,
// blocker 2). Reading the body here, first, means a slow client costs a socket and a timer and nothing else.
//
// What it does, for POST/PUT/PATCH under /api:
//   - the body is buffered (memory up to 32 KB, then a temp file) with a hard size limit, counted as it is read: 4 KB under /api/auth (a sign-in
//     is an email, a password and a code), 1 MiB elsewhere. Over the limit is 413 payload_too_large, by Content-Length
//     up front or, for a chunked body, as soon as it grows past it.
//   - it must arrive within Http:BodyReadTimeoutSeconds (default 10). Slower is 408 request_timeout.
//   - the buffered body is rewound, so handlers read it exactly as before (ApiBody).
// Kestrel's own MinRequestBodyDataRate and RequestHeadersTimeout (Program.cs) are the second layer for the socket itself.
namespace Portico.Api.Infrastructure.Http;

public sealed class RequestBodyGuardMiddleware(RequestDelegate next, IConfiguration config)
{
    public const int AuthBodyLimit = 4 * 1024;
    public const int ApiBodyLimit = 1024 * 1024;
    private const int MemoryThreshold = 32 * 1024;
    private const int ReadSize = 8 * 1024;

    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Http:BodyReadTimeoutSeconds", 10)));

    public async Task InvokeAsync(HttpContext ctx)
    {
        var request = ctx.Request;
        if (!request.Path.StartsWithSegments("/api") || !CarriesBody(request))
        {
            await next(ctx);
            return;
        }

        var limit = request.Path.StartsWithSegments("/api/auth") ? AuthBodyLimit : ApiBodyLimit;
        if (request.ContentLength > limit)
        {
            await ApiErrors.PayloadTooLarge().ExecuteAsync(ctx);
            return;
        }

        // The buffer's own limit sits one read above ours, so it never fires first: the byte count below decides.
        request.EnableBuffering(bufferThreshold: Math.Min(limit, MemoryThreshold), bufferLimit: limit + ReadSize);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        deadline.CancelAfter(_timeout);
        try
        {
            var chunk = new byte[ReadSize];
            long total = 0;
            int read;
            while ((read = await request.Body.ReadAsync(chunk, deadline.Token)) > 0)
            {
                total += read;
                if (total > limit)
                {
                    await ApiErrors.PayloadTooLarge().ExecuteAsync(ctx);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)   // our deadline, not a client that left
        {
            await ApiErrors.RequestTimeout().ExecuteAsync(ctx);
            return;
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is StatusCodes.Status408RequestTimeout or StatusCodes.Status413PayloadTooLarge)
        {
            await (ex.StatusCode == StatusCodes.Status408RequestTimeout ? ApiErrors.RequestTimeout() : ApiErrors.PayloadTooLarge()).ExecuteAsync(ctx);
            return;
        }

        request.Body.Position = 0;
        await next(ctx);
    }

    private static bool CarriesBody(HttpRequest request) =>
        (HttpMethods.IsPost(request.Method) || HttpMethods.IsPut(request.Method) || HttpMethods.IsPatch(request.Method))
        && request.ContentLength != 0;
}
