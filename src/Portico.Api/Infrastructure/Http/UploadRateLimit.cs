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
// MEMORY, BOUNDED (round 2, security 1). A client's window is at most `limit` timestamps. The table is bounded two ways:
//   - SWEEP: a client whose newest admitted upload is a minute old is idle and is dropped, by a sweep that runs at most once per 10 seconds and only when more than 1024
//     clients are tracked (it used to run on EVERY request past 1024, so a flood of live clients made each request walk the whole table). A sweep keeps every client
//     whose window is not over, so one that has used its whole budget is still refused after it.
//   - CEILING: at most 10 000 clients are tracked by their own key. Past that a NEW client shares one of 64 overflow windows chosen by a hash of its key (AuthRateLimiter's
//     design): the table stops growing whatever the flood, a client already tracked keeps its own budget, and the price is paid by the flood's own shard: clients that hash to a
//     full shard are refused until it empties (64 shards of 6 uploads admit at most 384 uploads a minute from everyone past the ceiling). So the flood costs memory for a
//     bounded table, and, to honest clients who arrive during it, possible 429s for up to a minute: the limiter protects the service first, as it is meant to.
// SINGLE INSTANCE: the counts are in memory, so with N instances the real rate is N times this (the same deployment requirement as the cap, PILOT-READINESS gap 9a).
// The client is the one Http:TrustedProxies lets the application see (this runs after UsePorticoForwardedHeaders): behind a proxy that is not named there, everyone is the
// proxy and shares ONE budget (the Production warning at start says so).
using System.Globalization;

namespace Portico.Api.Infrastructure.Http;

public sealed class UploadRateLimitMiddleware
{
    public const string Setting = "Http:RateLimits:UploadsPerMinute";
    public const int DefaultPerMinute = 6;
    public const int MaxPerMinute = 1000;
    private const int PruneAbove = 1024;
    /// <summary>The most clients tracked by their own key. Past it a new client shares one of <see cref="OverflowShards"/> hashed overflow windows (as AuthRateLimiter does).</summary>
    public const int MaxClients = 10_000;
    private const int OverflowShards = 64;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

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
    private long _nextSweep;   // the earliest timestamp a sweep may run again: the table is walked at most once per SweepInterval, never on every request
    private int _sweeps;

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

    /// <summary>How many sweeps of the table have been made (for the test that a flood of live clients does not make every request walk it).</summary>
    public int Sweeps { get { lock (_gate) return _sweeps; } }

    /// <summary>The configured limit, or the default when the setting is absent or malformed (the middleware itself refuses to start on a malformed one): for messages.</summary>
    public static int ConfiguredLimit(IConfiguration config) =>
        int.TryParse(config[Setting], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxPerMinute ? n : DefaultPerMinute;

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
            if (_clients.Count > PruneAbove && now >= _nextSweep)
            {
                Prune(now);
                _nextSweep = now + (long)(SweepInterval.TotalSeconds * _clock.TimestampFrequency);
                _sweeps++;
            }
            if (!_clients.TryGetValue(key, out var client))
            {
                // At the ceiling a NEW client does not get an entry of its own: it shares one of 64 overflow windows (chosen by a hash of its key), so a flood of
                // distinct addresses cannot grow the table, and costs only the clients that hash to the same shard. A client already tracked keeps its own.
                if (_clients.Count >= MaxClients)
                {
                    key = $"overflow:{(uint)StringComparer.Ordinal.GetHashCode(key) % OverflowShards}";
                    _clients.TryGetValue(key, out client);
                }
                if (client is null) _clients[key] = client = new Clientele();
            }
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
