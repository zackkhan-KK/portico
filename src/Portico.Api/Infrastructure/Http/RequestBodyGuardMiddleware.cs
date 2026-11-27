// Reads a request's body BEFORE any database connection is opened, bounded in size and in time.
//
// Why: the session-context middleware opens a portico_app connection for every /api request, ahead of routing and body
// binding. A client that sends its body a byte at a time (or promises one and never finishes it) would hold that
// connection for as long as it likes, and a few dozen such clients exhaust the pool for everyone (review W1.1c round 1,
// blocker 2). Reading the body here, first, means a slow client costs a socket and a timer and nothing else.
//
// What it does, for EVERY /api request: it reads the body, bounded. There is no "does this request carry a body?" heuristic: the
// framing headers are the client's claim (a request can say Content-Length: 0 and Transfer-Encoding: chunked, or the reverse, and a
// server or proxy in front may pass either through), so the guard does not believe them. A request with no body reaches EOF at once.
//   - the limit is also given to the server (IHttpMaxRequestBodySizeFeature), so a server that enforces it cuts the body off itself.
//   - the body is buffered in MEMORY, with a hard size limit counted as it is read. The buffer threshold covers the limit, so
//     nothing before authentication ever spills to a temp file. The limit is 64 KB by default and 4 KB under /api/auth (a
//     sign-in is an email, a password and a code). A route that needs more is an explicit entry on the override list,
//     configuration "Http:BodyLimits:<path prefix>" = bytes (longest prefix wins), and no entry may exceed 1 MiB: startup refuses.
//     There are none today. Over the limit is 413 payload_too_large, by Content-Length up front or, for a chunked body, as soon
//     as it grows past it.
//   - it must arrive within Http:BodyReadTimeoutSeconds (default 10). Slower is 408 request_timeout.
//   - the buffered body is rewound, so handlers read it exactly as before (ApiBody).
// Kestrel's own MinRequestBodyDataRate and RequestHeadersTimeout (Program.cs) are the second layer for the socket itself.
//
// SCOPE: /api only. Routes outside /api (W2's public /register, pages) have their own pipeline guard and body deadline, owned by
// their slice; this middleware deliberately does not cover them.
//
// OPEN ITEM, PILOT-READINESS gap 18 (blocks W2's public routes): a per-IP concurrent-request cap. This guard stops a slow client
// costing a database connection; it does not stop many of them costing sockets and threads.
namespace Portico.Api.Infrastructure.Http;

public sealed class RequestBodyGuardMiddleware
{
    public const int AuthBodyLimit = 4 * 1024;
    public const int ApiBodyLimit = 64 * 1024;
    public const int LargestOverride = 1024 * 1024;
    private const int ReadSize = 8 * 1024;

    private readonly RequestDelegate _next;
    private readonly TimeSpan _timeout;
    private readonly List<(string Prefix, int Limit)> _limits;

    public RequestBodyGuardMiddleware(RequestDelegate next, IConfiguration config)
    {
        _next = next;
        _timeout = TimeSpan.FromSeconds(Math.Max(1, config.GetValue("Http:BodyReadTimeoutSeconds", 10)));
        var limits = new List<(string, int)> { ("/api/auth", AuthBodyLimit) };
        foreach (var entry in config.GetSection("Http:BodyLimits").GetChildren())
        {
            if (!entry.Key.StartsWith("/api/", StringComparison.Ordinal) || !int.TryParse(entry.Value, out var bytes) || bytes <= 0 || bytes > LargestOverride)
                throw new InvalidOperationException(
                    $"Http:BodyLimits:{entry.Key} = '{entry.Value}' is not allowed: a prefix under /api/ and a size of 1 to {LargestOverride} bytes (1 MiB). " +
                    "A body is buffered in memory before the request is authenticated, so the ceiling is not configurable.");
            limits.Add((entry.Key, bytes));
        }
        _limits = [.. limits.OrderByDescending(l => l.Item1.Length)];   // the longest prefix wins
    }

    public int LimitFor(PathString path)
    {
        foreach (var (prefix, limit) in _limits)
            if (path.StartsWithSegments(prefix)) return limit;
        return ApiBodyLimit;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var request = ctx.Request;
        if (!request.Path.StartsWithSegments("/api"))
        {
            await _next(ctx);
            return;
        }

        var limit = LimitFor(request.Path);
        if (request.ContentLength > limit)
        {
            await ApiErrors.PayloadTooLarge().ExecuteAsync(ctx);
            return;
        }

        // Memory only: the threshold is the limit, so no byte of an unauthenticated body is written to disk. The buffer's own
        // limit sits one read above ours, so it never fires first: the byte count below decides.
        // The server's own cut-off, in front of ours. It may be LOWERED to our limit, never RAISED: a stage in front of this one (W2.2's
        // public routes set 256 KB) may already have set a lower one, and a configured override must not lift it.
        if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxSize)
            maxSize.MaxRequestBodySize = maxSize.MaxRequestBodySize is { } existing ? Math.Min(existing, limit) : limit;
        request.EnableBuffering(bufferThreshold: limit + ReadSize, bufferLimit: limit + ReadSize);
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
        await _next(ctx);
    }
}
