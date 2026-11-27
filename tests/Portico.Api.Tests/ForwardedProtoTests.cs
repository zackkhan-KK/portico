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

        public static async Task<Host> StartAsync(IDictionary<string, string?> config, IPAddress? listen = null)
        {
            var host = new Host { Address = listen ?? IPAddress.Loopback };
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(config);
            builder.WebHost.ConfigureKestrel(o => o.Listen(host.Address, 0));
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

        public IPAddress Address = IPAddress.Loopback;

        public HttpClient Client() => new() { BaseAddress = new Uri(Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"http://[::1]:{Port}" : $"http://127.0.0.1:{Port}"), Timeout = Bound };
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

    // ---- W1.1e.3: the framework's DEFAULT trust (the IPv4 loopback networks and the IPv6 loopback address) is cleared, so a loopback peer is trusted only when it is NAMED ----

    [Fact]
    public async Task An_IPv6_loopback_peer_that_Http_TrustedProxies_does_not_name_is_not_trusted()
    {
        // The framework trusts ::1 by default (KnownProxies) and 127.0.0.0/8 (KnownIPNetworks). Both are cleared here, so the peer ::1 is believed only when it is named.
        Host host;
        try { host = await Host.StartAsync(NotTrusted, IPAddress.IPv6Loopback); }
        catch (Exception) { if (!Ipv6Precondition.CanProceed(false, nameof(An_IPv6_loopback_peer_that_Http_TrustedProxies_does_not_name_is_not_trusted))) return; throw; }
        await using (host)
        {
            Assert.StartsWith("http|", await SchemeAsync(host, "https"));
            Assert.Equal(HttpStatusCode.Forbidden, await WriteAsync(host, "https", host.Origin("https").Replace("127.0.0.1", "[::1]")));
        }
    }

    [Fact]
    public async Task An_IPv6_loopback_peer_that_IS_named_is_trusted()
    {
        Host host;
        try { host = await Host.StartAsync(new Dictionary<string, string?> { ["Http:TrustedProxies:0"] = "::1" }, IPAddress.IPv6Loopback); }
        catch (Exception) { if (!Ipv6Precondition.CanProceed(false, nameof(An_IPv6_loopback_peer_that_IS_named_is_trusted))) return; throw; }
        await using (host)
            Assert.StartsWith("https|", await SchemeAsync(host, "https"));
    }

    // ---- round 2 (security 5): the scheme is lower case, whatever the proxy wrote ----

    [Theory]
    [InlineData("HTTPS", "https")]
    [InlineData("Https", "https")]
    [InlineData("HTTP", "http")]
    public async Task An_accepted_scheme_is_lower_case_so_nothing_that_compares_it_exactly_is_surprised(string header, string expected)
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith(expected + "|", await SchemeAsync(host, header), StringComparison.Ordinal);
    }

    // ---- round 2 (security 4, QA 11): the proto and the client address do not have to come in equal numbers ----

    /// <summary>One request on a raw socket, so a header can be sent as two separate lines. Returns the body of the answer.</summary>
    private static async Task<string> RawAsync(Host host, params string[] headerLines)
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, host.Port);
        var stream = tcp.GetStream();
        var text = $"GET /api/scheme HTTP/1.1\r\nHost: 127.0.0.1:{host.Port}\r\nConnection: close\r\n" + string.Concat(headerLines.Select(l => l + "\r\n")) + "\r\n";
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(text));
        using var reader = new StreamReader(stream, System.Text.Encoding.ASCII);
        var all = await reader.ReadToEndAsync().WaitAsync(Bound);
        return all[(all.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..].Trim();
    }

    private static Dictionary<string, string?> Trusted2 => new() { ["Http:TrustedProxies:0"] = "127.0.0.1", ["Http:ForwardedHeaders:ForwardLimit"] = "2" };

    [Fact]
    public async Task X_Forwarded_For_without_a_proto_changes_the_client_and_leaves_the_scheme_alone()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.Equal("http|203.0.113.9", await SchemeAsync(host, proto: null, forwardedFor: "203.0.113.9"));
    }

    [Fact]
    public async Task A_proto_without_X_Forwarded_For_changes_the_scheme_and_leaves_the_peer_alone()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.Equal("https|127.0.0.1", await SchemeAsync(host, proto: "https", forwardedFor: null));
    }

    [Fact]
    public async Task With_two_trusted_hops_and_one_proto_value_the_scheme_comes_from_the_hop_nearest_us_and_the_client_from_the_second()
    {
        // XFF names two hops (the second is a trusted proxy too), XFP names only the nearest one: the scheme is what the nearest proxy said, the client is the one before it.
        await using var host = await Host.StartAsync(Trusted2);

        Assert.Equal("https|203.0.113.9", await SchemeAsync(host, proto: "https", forwardedFor: "203.0.113.9, 127.0.0.1"));
    }

    [Fact]
    public async Task With_two_trusted_hops_and_one_proto_value_and_one_forwarded_address_the_hop_is_the_same()
    {
        await using var host = await Host.StartAsync(Trusted2);

        Assert.Equal("https|203.0.113.9", await SchemeAsync(host, proto: "https", forwardedFor: "203.0.113.9"));
    }

    [Fact]
    public async Task More_proto_values_than_addresses_still_take_the_right_most()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.Equal("http|203.0.113.9", await SchemeAsync(host, proto: "https, https, http", forwardedFor: "203.0.113.9"));
    }

    [Fact]
    public async Task Two_separate_X_Forwarded_Proto_lines_are_one_list_and_the_right_most_is_the_last_line()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith("https|", await RawAsync(host, "X-Forwarded-Proto: http", "X-Forwarded-Proto: https"));
        Assert.StartsWith("http|", await RawAsync(host, "X-Forwarded-Proto: https", "X-Forwarded-Proto: http"));
    }

    [Fact]
    public async Task A_proxy_that_does_not_set_the_proto_passes_the_clients_own_value_on_which_is_why_the_proxy_must_overwrite_or_append_it()
    {
        // The client sends "X-Forwarded-Proto: https" over plain HTTP and the proxy (trusted) forwards the request untouched: the application believes it.
        // That is the documented requirement (README): the proxy overwrites the header (nginx: proxy_set_header X-Forwarded-Proto $scheme) or appends to it (Caddy).
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith("https|", await SchemeAsync(host, "https"));
    }

    [Fact]
    public async Task A_request_that_a_proxy_APPENDED_to_cannot_be_overridden_by_what_the_client_put_first()
    {
        await using var host = await Host.StartAsync(Trusted);

        Assert.StartsWith("http|", await SchemeAsync(host, "https, http"));   // the client said https, the proxy appended what it really saw: http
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
    private PorticoApiFactory Behind(string proxy) => new(fx.AppConnectionString, new Dictionary<string, string> { ["Http:TrustedProxies:0"] = proxy })
    {
        ExtraServices = s => s.AddTransient<IStartupFilter, LoopbackPeerFilter>(),   // the peer is 127.0.0.1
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
