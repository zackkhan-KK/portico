// The concurrency cap on REAL Kestrel (loopback), not TestServer: the claim is about sockets and in-flight requests, which TestServer does
// not model. Two distinct clients are the IPv4 loopback and the IPv6 loopback (different keys: 127.0.0.1 and ::1/64); the tests that need two
// clients FAIL LOUDLY, naming the reason, if the machine cannot give them (see RequireTwoClientsAsync).
// Also the forwarded-headers rules (W2.2 security finding 12): X-Forwarded-For is believed ONLY from a configured trusted proxy.
// These tests need the real network stack: run them outside a restrictive sandbox (artifacts/w1/w1.1e/README.md says why).
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ConcurrencyCapKestrelTests
{
    // Every await on the network is bounded: a failing assertion must fail, never wait for a gate that nobody opens.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Loopback : IAsyncDisposable
    {
        public WebApplication App = null!;
        public int Port;
        public TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reached;

        public static async Task<Loopback> StartAsync(IDictionary<string, string?> config, HttpProtocols protocols = HttpProtocols.Http1, string? unixSocket = null, string? codeUnixSocket = null, Action<KestrelServerOptions>? kestrel = null)
        {
            var host = new Loopback();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(config);
            builder.WebHost.ConfigureKestrel(o =>
            {
                kestrel?.Invoke(o);
                if (codeUnixSocket is not null) o.ListenUnixSocket(codeUnixSocket);   // asked for in CODE: no address is listed for it anywhere
                else if (unixSocket is null) o.ListenAnyIP(0, l => l.Protocols = protocols);   // dual-stack: 127.0.0.1 and ::1 are different clients
            });
            // A Unix socket the way an operator asks for one: a Kestrel endpoint in configuration (Kestrel does not list code-configured endpoints as addresses).
            builder.Services.AddTcpOnlyListeners();   // the same refusal of a non-IP endpoint the real host registers
            if (unixSocket is not null) builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Kestrel:Endpoints:Sock:Url"] = $"http://unix:{unixSocket}" });
            host.App = builder.Build();
            host.App.UsePorticoForwardedHeaders(builder.Configuration);
            host.App.UseMiddleware<ConcurrencyCapMiddleware>();
            // The slow endpoints stop when their client goes away, like any real endpoint that honours RequestAborted: a handler that ignores the
            // abort is still running, and its slot is rightly still taken.
            host.App.MapGet("/api/slow", async (HttpContext c) => { Interlocked.Increment(ref host.Reached); await host.Gate.Task.WaitAsync(c.RequestAborted); return Results.Ok("slow"); });
            host.App.MapGet("/register/slow", async (HttpContext c) => { Interlocked.Increment(ref host.Reached); await host.Gate.Task.WaitAsync(c.RequestAborted); return Results.Ok("slow"); });
            host.App.MapGet("/api/fast", () => Results.Ok("fast"));
            host.App.MapGet("/api/ip", (HttpContext c) => Results.Text(c.Connection.RemoteIpAddress?.ToString() ?? "none"));
            await host.App.StartAsync();
            if (unixSocket is null)
                host.Port = new Uri(host.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return host;
        }

        public HttpClient V4() => new() { BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = Bound };
        public HttpClient V6() => new() { BaseAddress = new Uri($"http://[::1]:{Port}"), Timeout = Bound };

        /// <summary>One HTTP/2 connection (prior knowledge, cleartext): every request is a stream on it.</summary>
        public HttpClient H2() => new(new SocketsHttpHandler { EnableMultipleHttp2Connections = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = Bound,
            DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        public async ValueTask DisposeAsync() { Gate.TrySetResult(); await App.DisposeAsync(); }
    }

    private static Task<HttpResponseMessage> Hold(HttpClient c, string path) => c.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.True(condition(), "the held requests did not all reach the endpoint");
    }

    /// <summary>The tests below that use two clients need ::1 AND 127.0.0.1 to be two different cap keys. If this machine cannot give that, say so and fail.</summary>
    /// <summary>False when the machine has no IPv6 loopback AND PORTICO_ALLOW_NO_IPV6=1 opted out (the skip is written to the ledger); fails loudly otherwise.</summary>
    private static async Task<bool> RequireTwoClientsAsync(HttpClient v4, HttpClient v6, [System.Runtime.CompilerServices.CallerMemberName] string test = "")
    {
        string a = "", b = "";
        var works = true;
        try { a = await v4.GetStringAsync("/api/ip"); b = await v6.GetStringAsync("/api/ip"); }
        catch (Exception) { works = false; }
        if (!Ipv6Precondition.CanProceed(works, test)) return false;
        Assert.NotEqual(ClientNetwork.Key(IPAddress.Parse(a)), ClientNetwork.Key(IPAddress.Parse(b)));
        return true;
    }

    private static async Task<string> SeenKeyAsync(HttpClient client, string? forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ip");
        if (forwardedFor is not null) request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request);
        return ClientNetwork.Key(IPAddress.Parse(await response.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task The_two_loopback_clients_are_two_cap_keys()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>());
        using var v4 = host.V4();
        using var v6 = host.V6();

        if (!await RequireTwoClientsAsync(v4, v6)) return;
    }

    [Fact]
    public async Task N_slow_requests_from_one_IP_hold_and_the_N_plus_1st_is_refused_at_once_while_another_IP_gets_through()
    {
        const int n = 4;
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = n.ToString() });
        using var v4 = host.V4();
        using var v6 = host.V6();
        if (!await RequireTwoClientsAsync(v4, v6)) return;   // also warms both connections and the JIT

        var held = Enumerable.Range(0, n).Select(_ => Hold(v4, "/api/slow")).ToArray();
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == n);

        using (await Hold(v4, "/api/fast")) { }   // one UNTIMED refusal warms the 429 path, so the timed one below measures the cap and not the first use of the code

        var timer = Stopwatch.StartNew();
        using var over = await Hold(v4, "/api/fast");
        timer.Stop();
        // The PRIMARY assertions are what the refusal says; the clock is a smoke bound (a refusal is answered, not queued behind the held requests).
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.Equal("1", Assert.Single(over.Headers.GetValues("Retry-After")));
        Assert.True(over.Headers.ConnectionClose, "a refused request must not keep its connection open to be drained");
        Assert.Contains("retry_later", await over.Content.ReadAsStringAsync());
        Assert.Equal(n, Volatile.Read(ref host.Reached));   // it never reached the endpoint
        Assert.True(timer.ElapsedMilliseconds < 1000, $"smoke bound: the extra request took {timer.ElapsedMilliseconds} ms to be refused");

        using var other = await v6.GetAsync("/api/fast");   // a DIFFERENT client is not held up
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);

        host.Gate.SetResult();
        foreach (var r in await Task.WhenAll(held).WaitAsync(Bound)) { Assert.Equal(HttpStatusCode.OK, r.StatusCode); r.Dispose(); }
        using var afterwards = await v4.GetAsync("/api/fast");
        Assert.Equal(HttpStatusCode.OK, afterwards.StatusCode);   // the slots came back when the held requests completed
    }

    [Fact]
    public async Task A_client_that_aborts_its_slow_request_gives_the_slot_back()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = "1" });
        using var v4 = host.V4();
        using var abort = new CancellationTokenSource();
        var held = v4.GetAsync("/api/slow", HttpCompletionOption.ResponseHeadersRead, abort.Token);
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == 1);
        using (var refused = await v4.GetAsync("/api/fast")) Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);

        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);

        HttpStatusCode status = HttpStatusCode.TooManyRequests;
        for (var i = 0; i < 40 && status == HttpStatusCode.TooManyRequests; i++)   // the server notices the abort a moment later
        {
            if (i > 0) await Task.Delay(50);
            using var r = await v4.GetAsync("/api/fast");
            status = r.StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task The_register_prefix_shares_the_clients_budget_with_api()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = "1" });
        using var v4 = host.V4();
        var held = Hold(v4, "/register/slow");
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == 1);

        using var api = await v4.GetAsync("/api/fast");

        Assert.Equal(HttpStatusCode.TooManyRequests, api.StatusCode);
        host.Gate.SetResult();
        (await held.WaitAsync(Bound)).Dispose();
    }

    // ---- HTTP/2: many streams on ONE connection (security 5) ----

    [Fact]
    public async Task On_one_HTTP2_connection_the_N_plus_1st_stream_is_refused_without_harming_the_others_or_the_connection()
    {
        const int n = 3;
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = n.ToString() }, HttpProtocols.Http2);
        using var h2 = host.H2();
        var held = Enumerable.Range(0, n).Select(_ => Hold(h2, "/api/slow")).ToArray();
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == n);

        using var over = await Hold(h2, "/api/fast");

        Assert.Equal(HttpVersion.Version20, over.Version);   // it really was a stream on the HTTP/2 connection
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.Equal("1", Assert.Single(over.Headers.GetValues("Retry-After")));
        Assert.False(over.Headers.Contains("Connection"), "Connection is a connection-specific header: it must not be sent on an HTTP/2 stream");
        Assert.Equal(n, Volatile.Read(ref host.Reached));

        host.Gate.SetResult();
        foreach (var r in await Task.WhenAll(held).WaitAsync(Bound)) { Assert.Equal(HttpStatusCode.OK, r.StatusCode); r.Dispose(); }   // the connection and the held streams survived the refusal
        using var afterwards = await h2.GetAsync("/api/fast");
        Assert.Equal(HttpStatusCode.OK, afterwards.StatusCode);
    }

    // ---- forwarded headers: believed only from a configured trusted proxy ----

    [Fact]
    public async Task An_untrusted_X_Forwarded_For_is_ignored()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>());   // no trusted proxies configured
        using var v4 = host.V4();

        var seen = await SeenKeyAsync(v4, "203.0.113.50");

        // The TCP peer (a dual-stack socket reports IPv4 as ::ffff:127.0.0.1, which is the same client), not what the client claimed.
        Assert.Equal("127.0.0.1", seen);
    }

    [Fact]
    public async Task An_X_Forwarded_For_from_a_peer_that_is_NOT_in_the_trusted_list_is_ignored_even_though_a_list_is_configured()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = "10.1.2.3" });   // the peer is 127.0.0.1
        using var v4 = host.V4();

        Assert.Equal("127.0.0.1", await SeenKeyAsync(v4, "203.0.113.50"));
    }

    [Fact]
    public async Task A_CIDR_range_that_contains_the_peer_makes_it_trusted()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = "127.0.0.0/8" });
        using var v4 = host.V4();

        Assert.Equal("203.0.113.50", await SeenKeyAsync(v4, "203.0.113.50"));
    }

    [Fact]
    public async Task With_several_hops_the_right_most_address_is_the_client_and_a_forged_left_part_is_ignored()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = "127.0.0.1" });
        using var v4 = host.V4();

        // "198.51.100.9" is whatever the client wrote; "203.0.113.50" is what the trusted proxy appended.
        Assert.Equal("203.0.113.50", await SeenKeyAsync(v4, "198.51.100.9, 203.0.113.50"));
    }

    [Fact]
    public async Task A_forged_X_Forwarded_For_does_not_move_a_client_into_another_clients_budget()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = "1" });
        using var v4 = host.V4();
        var held = Hold(v4, "/api/slow");
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == 1);

        using var forged = new HttpRequestMessage(HttpMethod.Get, "/api/fast");
        forged.Headers.Add("X-Forwarded-For", "198.51.100.77");   // pretends to be someone else to dodge its own full budget
        using var response = await v4.SendAsync(forged);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        host.Gate.SetResult();
        (await held.WaitAsync(Bound)).Dispose();
    }

    [Fact]
    public async Task X_Forwarded_For_is_believed_from_a_configured_trusted_proxy_and_the_cap_keys_on_the_forwarded_client()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>
        {
            ["Http:TrustedProxies:0"] = "127.0.0.1", ["Http:TrustedProxies:1"] = "::1", ["Http:Concurrency:PerClient"] = "1",
        });
        using var v4 = host.V4();
        Assert.Equal("203.0.113.50", await SeenKeyAsync(v4, "203.0.113.50"));

        // Two different clients behind the one proxy do not share a budget; the same forwarded client does.
        using var a = new HttpRequestMessage(HttpMethod.Get, "/api/slow"); a.Headers.Add("X-Forwarded-For", "203.0.113.50");
        var held = v4.SendAsync(a, HttpCompletionOption.ResponseHeadersRead);
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == 1);
        using var sameClient = new HttpRequestMessage(HttpMethod.Get, "/api/fast"); sameClient.Headers.Add("X-Forwarded-For", "203.0.113.50");
        using var otherClient = new HttpRequestMessage(HttpMethod.Get, "/api/fast"); otherClient.Headers.Add("X-Forwarded-For", "203.0.113.51");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await v4.SendAsync(sameClient)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await v4.SendAsync(otherClient)).StatusCode);
        host.Gate.SetResult();
        (await held.WaitAsync(Bound)).Dispose();
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.1/abc")]
    [InlineData("")]
    [InlineData("*")]
    // A range that trusts a large part of the internet is as good as a wildcard: IPv4 shorter than /8 and IPv6 shorter than /32 refuse to start.
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/7")]
    [InlineData("::/0")]
    [InlineData("2001::/31")]
    [InlineData("2002::/16")]      // 6to4
    [InlineData("64:ff9b::/96")]   // NAT64
    [InlineData("8.0.0.0/8")]      // public, broader than /16
    public async Task A_malformed_or_overly_broad_trusted_proxy_list_refuses_to_start(string entry)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = entry });
        });
        Assert.Contains("Http:TrustedProxies", ex.ToString());
    }

    [Fact]
    public async Task Addresses_and_cidr_ranges_are_both_accepted_in_the_trusted_proxy_list_down_to_the_limits()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>
        {
            ["Http:TrustedProxies:0"] = "10.1.2.3", ["Http:TrustedProxies:1"] = "10.9.0.0/16", ["Http:TrustedProxies:2"] = "2001:db8::/48", ["Http:TrustedProxies:3"] = "::1",
            ["Http:TrustedProxies:4"] = "10.0.0.0/8",   // the broadest IPv4 range allowed
        });
        using var v4 = host.V4();
        Assert.Equal(HttpStatusCode.OK, (await v4.GetAsync("/api/fast")).StatusCode);
    }

    // ---- doubled slashes: the same path ----

    [Fact]
    public async Task A_path_with_a_doubled_leading_slash_is_capped_like_the_path_it_names()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = "1" });
        using var v4 = host.V4();
        var held = Hold(v4, "/api/slow");
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == 1);

        // Absolute URIs: a relative "//api/fast" is a network-path reference to a HOST called api, not a path with a doubled slash.
        using var doubled = await v4.GetAsync(new Uri($"http://127.0.0.1:{host.Port}//api/fast"));
        using var tripled = await v4.GetAsync(new Uri($"http://127.0.0.1:{host.Port}///api//fast"));   // (/register has its own fixed 4, so /api is the path to prove it with)

        Assert.Equal(HttpStatusCode.TooManyRequests, doubled.StatusCode);   // not slipped past the cap by a leading slash
        Assert.Equal(HttpStatusCode.TooManyRequests, tripled.StatusCode);
        host.Gate.SetResult();
        (await held.WaitAsync(Bound)).Dispose();
    }

    // ---- the listener ----

    [Fact]
    public async Task ListenHandle_and_systemd_activated_sockets_are_refused_like_any_endpoint_that_is_not_TCP()
    {
        // A descriptor number that is KNOWN to be invalid: this process opens a file, takes its descriptor number and closes it, so the number names nothing open
        // (a made-up one such as 1234 could be a live descriptor of this test process). The refusal must come from the listener factory, before the number is used.
        var path = Path.GetTempFileName();
        ulong closed;
        try
        {
            var handle = File.OpenHandle(path);
            closed = (ulong)handle.DangerousGetHandle().ToInt64();
            handle.Dispose();
        }
        finally { File.Delete(path); }

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), kestrel: o => o.ListenHandle(closed));
        });
        Assert.Contains("not TCP", ex.ToString());
    }

    [Fact]
    public async Task A_Unix_socket_asked_for_with_HTTP_1_and_2_is_refused_by_OUR_factory_and_says_not_TCP()
    {
        // The HTTP/3 case below may be refused by Kestrel itself before our factory is asked; with HTTP/1 and 2 only, nothing else can refuse it, so the message must be ours.
        var socket = Path.Combine("/tmp", $"pc{Guid.NewGuid():N}"[..14] + ".sock");
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), kestrel: o => o.ListenUnixSocket(socket, l => l.Protocols = HttpProtocols.Http1AndHttp2));
            });
            Assert.Contains("not TCP", ex.ToString());
            Assert.False(File.Exists(socket), "a socket file was created: the endpoint was bound");
        }
        finally { if (File.Exists(socket)) File.Delete(socket); }
    }

    [Fact]
    public async Task A_Unix_socket_asked_for_with_HTTP_3_is_refused_too_not_bound_as_a_QUIC_listener()
    {
        // HTTP/3 rides on a different transport (QUIC, a multiplexed listener) than HTTP/1 and 2. Whatever it does on a Unix socket, the endpoint must not come up:
        // it has no peer address either. The endpoint is refused at bind time by our factory or by Kestrel's own refusal of HTTP/3 there; either way the host never starts.
        var socket = Path.Combine("/tmp", $"pc{Guid.NewGuid():N}"[..14] + ".sock");
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), kestrel: o => o.ListenUnixSocket(socket, l => l.Protocols = HttpProtocols.Http1AndHttp2AndHttp3));
            });
            Assert.True(ex.ToString().Contains("not TCP") || ex.ToString().Contains("HTTP/3") || ex.ToString().Contains("Http3") || ex.ToString().Contains("QUIC", StringComparison.OrdinalIgnoreCase),
                "the host did not start, but not for the reason expected: " + ex.Message);
            Assert.False(File.Exists(socket), "a socket file was created: the endpoint was bound");
        }
        finally { if (File.Exists(socket)) File.Delete(socket); }
    }

    [Fact]
    public async Task A_named_pipe_is_refused_like_any_endpoint_that_is_not_TCP()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), kestrel: o => o.ListenNamedPipe("portico-test-" + Guid.NewGuid().ToString("N")[..12]));
        });
        Assert.Contains("not TCP", ex.ToString());
    }

    [Fact]
    public async Task A_later_ConfigureEndpointDefaults_does_not_lift_the_refusal_and_neither_does_the_order_of_the_calls()
    {
        var socket = Path.Combine("/tmp", $"pc{Guid.NewGuid():N}"[..14] + ".sock");
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                // The socket is asked for FIRST, then the endpoint defaults are replaced: on net10 the second call replaces whatever the first installed.
                await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), kestrel: o => { o.ListenUnixSocket(socket); o.ConfigureEndpointDefaults(_ => { }); });
            });
            Assert.Contains("not TCP", ex.ToString());
        }
        finally { if (File.Exists(socket)) File.Delete(socket); }
    }

    [Fact]
    public async Task A_Unix_socket_asked_for_in_CODE_refuses_to_start_at_bind_time()
    {
        var socket = Path.Combine("/tmp", $"pc{Guid.NewGuid():N}"[..14] + ".sock");
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), codeUnixSocket: socket);
            });
            Assert.Contains("not TCP", ex.ToString());
        }
        finally { if (File.Exists(socket)) File.Delete(socket); }
    }

    [Fact]
    public async Task A_listener_that_is_not_TCP_refuses_to_start_because_every_client_would_have_the_same_cap_key()
    {
        var socket = Path.Combine("/tmp", $"pc{Guid.NewGuid():N}"[..14] + ".sock");
        try
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await using var host = await Loopback.StartAsync(new Dictionary<string, string?>(), unixSocket: socket);
            });
            Assert.Contains("TCP", ex.ToString());
        }
        finally { if (File.Exists(socket)) File.Delete(socket); }
    }
}
