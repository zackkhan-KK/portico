// A client that dribbles its request body must not hold a database connection while it does.
// Review W1.1c round 1, blocker 2 (security F2, HIGH): the session-context middleware opened the portico_app connection
// BEFORE routing and body binding, so N slow-body sign-ins held N connections of a pool of 40, and every other request
// (a normal page, a staff user) waited for a connection that never came. The body is now read first, bounded in size and
// in time, and only then is a connection opened.
using System.Net;
using System.Net.Http.Headers;
using Npgsql;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class SlowBodyTests(PorticoFixture fx)
{
    /// <summary>A body that arrives one byte at a time, as a slow-loris client sends it.</summary>
    private sealed class TrickleContent(byte[] payload, TimeSpan perByte) : HttpContent
    {
        public TrickleContent(string json, TimeSpan perByte) : this(System.Text.Encoding.UTF8.GetBytes(json), perByte)
            => Headers.ContentType = new MediaTypeHeaderValue("application/json");

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var b in payload)
            {
                await stream.WriteAsync(new[] { b });
                await stream.FlushAsync();
                await Task.Delay(perByte);
            }
        }

        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }

    private static HttpClient ClientFor(PorticoApiFactory host) => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    // A pool of 4 with a 2 s wait: a handful of slow requests would use it up if each held a connection.
    private string SmallPool => new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 4, Timeout = 2 }.ConnectionString;

    private static string LoginJson(int i) => $$"""{"email":"slow{{i}}@lakeforest.test","password":"not the password {{i}}"}""";

    [Fact]
    public async Task Slow_body_sign_ins_do_not_starve_a_normal_request()
    {
        using var host = new PorticoApiFactory(SmallPool);
        using var client = ClientFor(host);

        // Eight sign-ins, each taking about six seconds to deliver a ~60 byte body. The pool holds four connections.
        var slow = Enumerable.Range(0, 8).Select(async i =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, StaffLogin.LoginPath) { Content = new TrickleContent(LoginJson(i), TimeSpan.FromMilliseconds(100)) };
            return (await client.SendAsync(request)).StatusCode;
        }).ToArray();
        await Task.Delay(TimeSpan.FromSeconds(1.5));   // they are all mid-body now

        var started = DateTime.UtcNow;
        var normal = await client.GetAsync("/api/staff/me");
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal(HttpStatusCode.Unauthorized, normal.StatusCode);      // answered (not signed in), not 503
        Assert.True(elapsed < TimeSpan.FromSeconds(1.5), $"a normal request took {elapsed.TotalSeconds:F1}s while slow bodies were in flight");

        var finished = await Task.WhenAll(slow);
        Assert.All(finished, s => Assert.Equal(HttpStatusCode.Unauthorized, s));   // and the slow ones, once complete, are ordinary wrong-password 401s
    }

    [Fact]
    public async Task A_sign_in_body_over_four_kilobytes_is_413_before_any_connection_is_used()
    {
        using var host = new PorticoApiFactory(SmallPool);
        using var client = ClientFor(host);

        var big = $$"""{"email":"big@lakeforest.test","password":"{{new string('x', 5000)}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, StaffLogin.LoginPath)
        {
            Content = new StringContent(big, System.Text.Encoding.UTF8, "application/json"),
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("\"code\":\"payload_too_large\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_chunked_body_that_grows_past_the_limit_is_413_too()
    {
        using var host = new PorticoApiFactory(SmallPool);
        using var client = ClientFor(host);

        // No Content-Length to check up front: the limit has to hold while the body is read.
        var big = $$"""{"email":"big@lakeforest.test","password":"{{new string('x', 5000)}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, StaffLogin.LoginPath) { Content = new TrickleContent(big, TimeSpan.Zero) };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_body_that_takes_longer_than_the_read_timeout_is_408_and_uses_no_connection()
    {
        using var host = new PorticoApiFactory(SmallPool, new Dictionary<string, string> { ["Http:BodyReadTimeoutSeconds"] = "1" });
        using var client = ClientFor(host);

        using var request = new HttpRequestMessage(HttpMethod.Post, StaffLogin.LoginPath) { Content = new TrickleContent(LoginJson(1), TimeSpan.FromMilliseconds(100)) };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        Assert.Contains("\"code\":\"request_timeout\"", await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));
    }

    [Fact]
    public async Task An_ordinary_sign_in_body_is_unaffected()
    {
        using var host = new PorticoApiFactory(SmallPool);
        using var client = ClientFor(host);

        var (response, _) = await StaffLogin.PasswordStepAsync(client, "nobody-ordinary@lakeforest.test", "whatever password");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
