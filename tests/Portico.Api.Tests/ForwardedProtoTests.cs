// PILOT-READINESS gap 24 (W8 code F2): behind a TLS-terminating proxy the app sees http, so SameOriginWrites (Origin must equal "{scheme}://{host}") refused every
// browser write. X-Forwarded-Proto is now believed ONLY from the proxies in Http:TrustedProxies, the same trust set X-Forwarded-For already uses, and only the
// right-most hop(s), exactly as X-Forwarded-For is read (Http:ForwardedHeaders:ForwardLimit hops).
//
// SameOriginWrites itself is not on this branch (it arrives with W4's staff API at integration); the probe endpoint below makes the exact comparison its CheckOrigin
// makes ($"{request.Scheme}://{request.Host}" against the Origin header, ignoring case), so what these tests prove is the SCHEME the application sees. They run on
// real Kestrel on the IPv4 loopback, where the peer is 127.0.0.1: trusted when Http:TrustedProxies names it, untrusted when it names another address.
using System.Net;
using System.Net.Http.Headers;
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
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ForwardedProtoKestrelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class Host : IAsyncDisposable
    {
        public WebApplication App = null!;
        public int Port;

        public static async Task<Host> StartAsync(IDictionary<string, string?> config)
        {
            var host = new Host();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(config);
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            host.App = builder.Build();
            host.App.UsePorticoForwardedHeaders(builder.Configuration);
            host.App.MapGet("/api/scheme", (HttpContext c) => Results.Text(c.Request.Scheme + "|" + c.Connection.RemoteIpAddress));
            // The comparison SameOriginWrites.CheckOrigin makes, on the request the application sees.
            host.App.MapPost("/api/write", (HttpContext c) =>
            {
                var origin = c.Request.Headers.Origin.ToString();
                return origin.Length == 0 || string.Equals(origin, $"{c.Request.Scheme}://{c.Request.Host}", StringComparison.OrdinalIgnoreCase) ? Results.Ok("written") : Results.StatusCode(403);
            });
            await host.App.StartAsync();
            host.Port = new Uri(host.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return host;
        }

        public HttpClient Client() => new() { BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = Bound };
        public string Origin(string scheme) => $"{scheme}://127.0.0.1:{Port}";
        public async ValueTask DisposeAsync() => await App.DisposeAsync();
    }

    private static readonly Dictionary<string, string?> Trusted = new() { ["Http:TrustedProxies:0"] = "127.0.0.1" };
    private static readonly Dictionary<string, string?> NotTrusted = new() { ["Http:TrustedProxies:0"] = "10.1.2.3" };   // the peer is 127.0.0.1

    private static async Task<string> SchemeAsync(Host host, string? proto, string? forwardedFor = null)
    {
        using var client = host.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/scheme");
        if (proto is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
        if (forwardedFor is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<HttpStatusCode> WriteAsync(Host host, string? proto, string? origin)
    {
        using var client = host.Client();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/write") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        if (proto is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
        if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task A_trusted_proxy_saying_https_with_an_https_Origin_gets_the_write_through()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith("https|", await SchemeAsync(host, "https"));
        Assert.Equal(HttpStatusCode.OK, await WriteAsync(host, "https", host.Origin("https")));
    }

    [Fact]
    public async Task A_peer_that_is_not_a_trusted_proxy_saying_https_stays_http_and_the_https_write_is_refused()
    {
        await using var host = await Host.StartAsync(NotTrusted);

        Assert.StartsWith("http|", await SchemeAsync(host, "https"));
        Assert.Equal(HttpStatusCode.Forbidden, await WriteAsync(host, "https", host.Origin("https")));       // it cannot make its own scheme
        Assert.Equal(HttpStatusCode.OK, await WriteAsync(host, "https", host.Origin("http")));               // and the real one still works
    }

    [Fact]
    public async Task With_no_trusted_proxies_at_all_the_header_is_ignored_as_it_always_was()
    {
        await using var host = await Host.StartAsync(new Dictionary<string, string?>());

        Assert.StartsWith("http|", await SchemeAsync(host, "https"));
        Assert.Equal(HttpStatusCode.Forbidden, await WriteAsync(host, "https", host.Origin("https")));
    }

    [Fact]
    public async Task With_no_header_a_trusted_proxy_changes_nothing()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith("http|", await SchemeAsync(host, null));
        Assert.Equal(HttpStatusCode.OK, await WriteAsync(host, null, host.Origin("http")));
        Assert.Equal(HttpStatusCode.Forbidden, await WriteAsync(host, null, host.Origin("https")));          // today's behaviour: an https Origin against an http request is cross-site
        Assert.Equal(HttpStatusCode.OK, await WriteAsync(host, null, null));                                 // no Origin at all (a script, curl) is allowed, as before
    }

    [Fact]
    public async Task An_https_forwarded_request_with_an_http_Origin_is_refused()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.Equal(HttpStatusCode.Forbidden, await WriteAsync(host, "https", host.Origin("http")));
    }

    [Theory]
    [InlineData("http, https", "https")]        // the right-most hop is the one our proxy appended
    [InlineData("https, http", "http")]         // a client that sent its own "https" in front of what the proxy saw cannot win
    [InlineData("https,http,https", "https")]
    [InlineData("https , http", "http")]        // padding
    public async Task A_list_takes_the_right_most_hop_like_X_Forwarded_For_does(string header, string expected)
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith(expected + "|", await SchemeAsync(host, header));
    }

    [Fact]
    public async Task With_two_trusted_hops_the_proto_and_the_client_address_come_from_the_same_hop()
    {
        // ForwardLimit 2: the peer (127.0.0.1) and the right-most X-Forwarded-For address (127.0.0.1) are both trusted proxies, so the client is the next one to the left,
        // and the proto is read the same way: the two right-most values are consumed, and the second from the right is what applies.
        await using var host = await Host.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = "127.0.0.1", ["Http:ForwardedHeaders:ForwardLimit"] = "2" });

        var seen = await SchemeAsync(host, "https, http", forwardedFor: "203.0.113.9, 127.0.0.1");

        Assert.Equal("https|203.0.113.9", seen);
    }

    [Theory]
    [InlineData("ftp")]
    [InlineData("javascript")]
    [InlineData("https://evil.example")]
    [InlineData("h ttps")]
    [InlineData("")]
    public async Task A_value_that_is_not_http_or_https_is_not_believed_even_from_a_trusted_proxy(string value)
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith("http|", await SchemeAsync(host, value));
    }
}

/// <summary>The REAL Program: the forwarded-headers line is in it, and enables the proto for the proxies in configuration.</summary>
[Collection(PorticoCollection.Name)]
public sealed class ForwardedProtoPipelineTests(PorticoFixture fx)
{
    /// <summary>Puts the TCP peer at 127.0.0.1 before anything else runs: TestServer has no peer address, and a trusted proxy is judged by it.</summary>
    private sealed class PeerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, n) => { ctx.Connection.RemoteIpAddress = IPAddress.Parse("127.0.0.1"); return n(ctx); });
            next(app);
        };
    }

    private PorticoApiFactory Behind(string proxy) => new(fx.AppConnectionString, new Dictionary<string, string> { ["Http:TrustedProxies:0"] = proxy })
    {
        ExtraServices = s => s.AddTransient<IStartupFilter, PeerFilter>(),
    };

    private static async Task<string> SchemeAsync(PorticoApiFactory factory, string proto)
    {
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/_probe/scheme");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
        using var response = await client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task The_real_Program_believes_the_proto_from_a_configured_proxy()
    {
        using var factory = Behind("127.0.0.1");

        Assert.Equal("https", await SchemeAsync(factory, "https"));
    }

    [Fact]
    public async Task The_real_Program_does_not_believe_it_from_anyone_else()
    {
        using var factory = Behind("10.1.2.3");

        Assert.Equal("http", await SchemeAsync(factory, "https"));
    }
}
