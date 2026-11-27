// PILOT-READINESS gap 18, supervisor decision 3 (27 Nov): a per-client, per-MINUTE limit on the public upload path, beside the per-client concurrency cap.
//
// WHY. The cap bounds how many uploads one client holds AT ONCE (2). It does not stop a client that reconnects the moment each slow upload is cut off at its 10 s
// body deadline: eight addresses (or /64s) doing that keep the global ceiling of 16 full, and everyone else gets 503. A rate bounds how often a client may START one.
//
// WHAT. At most Http:RateLimits:UploadsPerMinute (default 6, 1 to 1000) write requests to /api/public/submissions (and beneath it) per client in any 60 seconds.
//   - A sliding window of the last 60 seconds. It counts the uploads that were ADMITTED: a refused attempt does not extend the wait, so a client that hammers is let in
//     again exactly a minute after its oldest admitted upload.
//   - The client is the key the cap and the sign-in limiter use (ClientNetwork.Key: an IPv4 address, an IPv6 /64, an IPv4-mapped address is the IPv4 client; no peer address
//     is one shared client, not a free pass). Behind a proxy that is the client Http:TrustedProxies names, like everything else.
//   - The default is what a person cannot reach by hand: registering is one upload, perhaps two or three if the first is retried. An office behind one address that
//     registers many people in a minute raises the setting.
//   - Over the limit: 429 retry_later in plain words (nothing was saved, wait a minute), Retry-After in seconds until the oldest admitted upload leaves the window,
//     Connection: close on HTTP/1.x so the unread body is not drained (HTTP/2 forbids that header). The request ends HERE: its body is not read, no database connection is
//     opened, the endpoint is never reached, so no row is written.
//   - It runs AFTER the cap (Program.cs): a request the cap refused never reaches it and spends no budget, and one this refuses has already given its slot back.
//   - Methods: every write (anything but GET, HEAD, OPTIONS, TRACE). The path is canonicalised the way the cap canonicalises it (doubled slashes collapse, case ignored,
//     whole segments), so a leading slash or a different case cannot slip past.
//
// MEMORY. A client's window is a handful of timestamps, and a client whose newest upload is a minute old is forgotten: once more than 1024 clients are tracked, a sweep drops
// every idle one, so a flood of distinct addresses costs memory only for the minute it lasts. SINGLE INSTANCE: the counts are in memory, so with N instances the real
// rate is N times this (the same deployment requirement as the cap, PILOT-READINESS gap 9a).
using System.Globalization;

namespace Portico.Api.Infrastructure.Http;

public sealed class UploadRateLimitMiddleware
{
    public const string Setting = "Http:RateLimits:UploadsPerMinute";
    public const int DefaultPerMinute = 6;
    public const int MaxPerMinute = 1000;
    private const int PruneAbove = 1024;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private sealed class Clientele
    {
        public readonly Queue<long> Admitted = new();   // timestamps of the admitted uploads, oldest first
        public long Newest;                             // the newest of them (what idleness is judged by)
    }

    private readonly RequestDelegate _next;
    private readonly TimeProvider _clock;
    private readonly int _limit;
    private readonly object _gate = new();
    private readonly Dictionary<string, Clientele> _clients = new();

    public UploadRateLimitMiddleware(RequestDelegate next, IConfiguration config, TimeProvider? clock = null)
    {
        _next = next;
        _clock = clock ?? TimeProvider.System;
        var raw = config[Setting];
        if (raw is null) _limit = DefaultPerMinute;
        else if (!(int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out _limit) && _limit is >= 1 and <= MaxPerMinute))
            throw new InvalidOperationException($"{Setting} = '{raw}' is not allowed: a whole number of uploads per client per minute, from 1 to {MaxPerMinute}.");
    }

    /// <summary>How many clients have a window being tracked (for the test that idle clients are forgotten).</summary>
    public int TrackedClients { get { lock (_gate) return _clients.Count; } }

    // W1.1e.2 round 2 RED STUBS (compile-only): the hard ceiling on tracked clients and the count of sweeps made.
    public const int MaxClients = 10_000;
    public int Sweeps => 0;

    private double SecondsSince(long timestamp, long now) => (double)(now - timestamp) / _clock.TimestampFrequency;

    public async Task InvokeAsync(HttpContext ctx)
    {
        var method = ctx.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method)
            || !ConcurrencyCapMiddleware.Under(ConcurrencyCapMiddleware.Canonical(ctx.Request.Path.Value ?? ""), ConcurrencyCapMiddleware.UploadPath))
        {
            await _next(ctx);
            return;
        }

        var key = ClientNetwork.Key(ctx.Connection.RemoteIpAddress);
        var now = _clock.GetTimestamp();
        int? retryAfter = null;
        lock (_gate)
        {
            if (_clients.Count > PruneAbove) Prune(now);
            if (!_clients.TryGetValue(key, out var client)) _clients[key] = client = new Clientele();
            while (client.Admitted.Count > 0 && SecondsSince(client.Admitted.Peek(), now) >= Window.TotalSeconds) client.Admitted.Dequeue();
            if (client.Admitted.Count >= _limit)
                retryAfter = Math.Max(1, (int)Math.Ceiling(Window.TotalSeconds - SecondsSince(client.Admitted.Peek(), now)));
            else
            {
                client.Admitted.Enqueue(now);
                client.Newest = now;
            }
        }

        if (retryAfter is { } seconds)
        {
            ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            // HTTP/1.x only: do not drain a body this request was never going to use. Connection is a connection-specific header that HTTP/2 forbids.
            if (HttpProtocol.IsHttp10(ctx.Request.Protocol) || HttpProtocol.IsHttp11(ctx.Request.Protocol)) ctx.Response.Headers.Connection = "close";
            await ApiErrors.UploadRate().ExecuteAsync(ctx);
            return;
        }
        await _next(ctx);
    }

    /// <summary>Drops every client whose newest admitted upload is a window old (or that has none): it has nothing left to count.</summary>
    private void Prune(long now)
    {
        List<string>? idle = null;
        foreach (var (key, client) in _clients)
            if (client.Admitted.Count == 0 || SecondsSince(client.Newest, now) >= Window.TotalSeconds) (idle ??= []).Add(key);
        if (idle is not null) foreach (var key in idle) _clients.Remove(key);
    }
}
