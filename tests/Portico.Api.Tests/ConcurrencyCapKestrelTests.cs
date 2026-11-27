// The concurrency cap on REAL Kestrel (loopback), not TestServer: the claim is about sockets and in-flight requests, which TestServer does
// not model. Two distinct clients are the IPv4 loopback and the IPv6 loopback (different keys: 127.0.0.1 and ::/64).
// Also the forwarded-headers rules (W2.2 security finding 12): X-Forwarded-For is believed ONLY from a configured trusted proxy.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ConcurrencyCapKestrelTests
{
    private sealed class Loopback : IAsyncDisposable
    {
        public WebApplication App = null!;
        public int Port;
        public TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reached;

        public static async Task<Loopback> StartAsync(IDictionary<string, string?> config)
        {
            var host = new Loopback();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(config);
            builder.WebHost.ConfigureKestrel(o => o.ListenAnyIP(0));   // dual-stack: 127.0.0.1 and ::1 are different clients
            host.App = builder.Build();
            host.App.UsePorticoForwardedHeaders(builder.Configuration);
            host.App.UseMiddleware<ConcurrencyCapMiddleware>();
            host.App.MapGet("/api/slow", async (HttpContext c) => { Interlocked.Increment(ref host.Reached); await host.Gate.Task.WaitAsync(c.RequestAborted); return Results.Ok("slow"); });
            host.App.MapGet("/register/slow", async (HttpContext c) => { Interlocked.Increment(ref host.Reached); await host.Gate.Task.WaitAsync(c.RequestAborted); return Results.Ok("slow"); });
            host.App.MapGet("/api/fast", () => Results.Ok("fast"));
            host.App.MapGet("/api/ip", (HttpContext c) => Results.Text(c.Connection.RemoteIpAddress?.ToString() ?? "none"));
            await host.App.StartAsync();
            host.Port = new Uri(host.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return host;
        }

        public HttpClient V4() => new() { BaseAddress = new Uri($"http://127.0.0.1:{Port}") };
        public HttpClient V6() => new() { BaseAddress = new Uri($"http://[::1]:{Port}") };
        public async ValueTask DisposeAsync() { Gate.TrySetResult(); await App.DisposeAsync(); }
    }

    // The slow endpoints stop when their client goes away, like any real endpoint that honours RequestAborted: a handler that ignores the abort is
    // still running, and its slot is rightly still taken.
    private static Task<HttpResponseMessage> Hold(HttpClient c, string path) => c.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.True(condition(), "the held requests did not all reach the endpoint");
    }

    [Fact]
    public async Task N_slow_requests_from_one_IP_hold_and_the_N_plus_1st_is_429_within_100_ms_while_another_IP_gets_through()
    {
        const int n = 4;
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = n.ToString() });
        using var v4 = host.V4();
        using var v6 = host.V6();
        _ = await v4.GetStringAsync("/api/fast");   // warm the connection and the JIT so the timing below is the cap, not the cold start

        var held = Enumerable.Range(0, n).Select(_ => Hold(v4, "/api/slow")).ToArray();
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == n);

        var timer = Stopwatch.StartNew();
        using var over = await Hold(v4, "/api/fast");
        timer.Stop();
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.True(over.Headers.Contains("Retry-After"));
        Assert.True(timer.ElapsedMilliseconds < 100, $"the extra request took {timer.ElapsedMilliseconds} ms to be refused");
        Assert.Equal(n, Volatile.Read(ref host.Reached));   // it never reached the endpoint

        using var other = await v6.GetAsync("/api/fast");   // a DIFFERENT client is not held up
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);

        host.Gate.SetResult();
        foreach (var r in await Task.WhenAll(held)) { Assert.Equal(HttpStatusCode.OK, r.StatusCode); r.Dispose(); }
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
        (await held).Dispose();
    }

    // ---- forwarded headers: believed only from a configured trusted proxy ----

    [Fact]
    public async Task An_untrusted_X_Forwarded_For_is_ignored()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>());   // no trusted proxies configured
        using var v4 = host.V4();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ip");
        request.Headers.Add("X-Forwarded-For", "203.0.113.50");

        var seen = await (await v4.SendAsync(request)).Content.ReadAsStringAsync();

        // The TCP peer (a dual-stack socket reports IPv4 as ::ffff:127.0.0.1, which is the same client), not what the client claimed.
        Assert.Equal("127.0.0.1", ClientNetwork.Key(IPAddress.Parse(seen)));
        Assert.NotEqual("203.0.113.50", ClientNetwork.Key(IPAddress.Parse(seen)));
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
        (await held).Dispose();
    }

    [Fact]
    public async Task X_Forwarded_For_is_believed_from_a_configured_trusted_proxy_and_the_cap_keys_on_the_forwarded_client()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>
        {
            ["Http:TrustedProxies:0"] = "127.0.0.1", ["Http:TrustedProxies:1"] = "::1", ["Http:Concurrency:PerClient"] = "1",
        });
        using var v4 = host.V4();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/ip");
        request.Headers.Add("X-Forwarded-For", "203.0.113.50");
        Assert.Equal("203.0.113.50", await (await v4.SendAsync(request)).Content.ReadAsStringAsync());

        // Two different clients behind the one proxy do not share a budget; the same forwarded client does.
        using var a = new HttpRequestMessage(HttpMethod.Get, "/api/slow"); a.Headers.Add("X-Forwarded-For", "203.0.113.50");
        var held = v4.SendAsync(a, HttpCompletionOption.ResponseHeadersRead);
        await WaitForAsync(() => Volatile.Read(ref host.Reached) == 1);
        using var sameClient = new HttpRequestMessage(HttpMethod.Get, "/api/fast"); sameClient.Headers.Add("X-Forwarded-For", "203.0.113.50");
        using var otherClient = new HttpRequestMessage(HttpMethod.Get, "/api/fast"); otherClient.Headers.Add("X-Forwarded-For", "203.0.113.51");

        Assert.Equal(HttpStatusCode.TooManyRequests, (await v4.SendAsync(sameClient)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await v4.SendAsync(otherClient)).StatusCode);
        host.Gate.SetResult();
        (await held).Dispose();
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.1/abc")]
    [InlineData("")]
    [InlineData("*")]
    public async Task A_malformed_trusted_proxy_list_refuses_to_start(string entry)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var host = await Loopback.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = entry });
        });
        Assert.Contains("Http:TrustedProxies", ex.ToString());
    }

    [Fact]
    public async Task Addresses_and_cidr_ranges_are_both_accepted_in_the_trusted_proxy_list()
    {
        await using var host = await Loopback.StartAsync(new Dictionary<string, string?>
        {
            ["Http:TrustedProxies:0"] = "10.1.2.3", ["Http:TrustedProxies:1"] = "10.9.0.0/16", ["Http:TrustedProxies:2"] = "2001:db8::/32", ["Http:TrustedProxies:3"] = "::1",
        });
        using var v4 = host.V4();
        Assert.Equal(HttpStatusCode.OK, (await v4.GetAsync("/api/fast")).StatusCode);
    }
}
