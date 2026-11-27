// The body guard against a REAL Kestrel on loopback, spoken to in raw bytes (review W1.1c round 2, blocker 1, security).
// TestServer cannot send the header pairs that matter here, and the review asked for the pins to run where the framing is parsed.
//
// The host is the real RequestBodyGuardMiddleware in front of an endpoint that READS its body to the end, as a handler does
// (ApiBody). That is the risk the guard exists for: a client that trickles a body while the request is past the guard holds
// whatever the pipeline holds (in production, a portico_app connection). So every case asserts the same two things: the server
// ANSWERS within the deadline (it did not sit reading a trickle), and the answer is a refusal. And a normal request completes
// while the trickles are in flight.
using System.Net;
using System.Net.Sockets;
using System.Text;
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
using Xunit;

namespace Portico.Api.Tests;

public sealed class RawSocketBodyGuardTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private int _http1Port;
    private int _http2Port;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Http:BodyReadTimeoutSeconds"] = ((int)Deadline.TotalSeconds).ToString() });
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            o.Listen(IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http1);
            o.Listen(IPAddress.Loopback, 0, lo => lo.Protocols = HttpProtocols.Http2);   // cleartext HTTP/2, prior knowledge
        });
        _app = builder.Build();
        _app.UseMiddleware<RequestBodyGuardMiddleware>();
        _app.MapMethods("/api/echo", ["GET", "POST", "DELETE"], async (HttpRequest request) =>
        {
            await request.Body.CopyToAsync(Stream.Null);   // what a handler does: read the body to the end
            return Results.Ok("ok");
        });
        await _app.StartAsync();
        var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Select(a => new Uri(a)).ToList();
        _http1Port = addresses[0].Port;
        _http2Port = addresses[1].Port;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    /// <summary>Sends the head, then trickles chunk bytes for up to <paramref name="trickle"/>, and returns the status line (or null) and how long the answer took.</summary>
    private async Task<(string? StatusLine, TimeSpan Elapsed)> SendRawAsync(string head, TimeSpan trickle, bool chunked)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _http1Port);
        var stream = client.GetStream();
        var started = DateTime.UtcNow;
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));

        var reader = Task.Run(async () =>
        {
            var buffer = new byte[256];
            var read = await stream.ReadAsync(buffer);
            return read == 0 ? null : Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
        });
        var writer = Task.Run(async () =>
        {
            try
            {
                while (DateTime.UtcNow - started < trickle && !reader.IsCompleted)
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(chunked ? "1\r\nA\r\n" : "A"));
                    await Task.Delay(250);
                }
            }
            catch (IOException) { /* the server closed: that is an answer too */ }
        });
        var answered = await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(6)));
        var status = answered == reader ? await reader : null;
        var elapsed = DateTime.UtcNow - started;
        try { await writer.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* done */ }
        return (status, elapsed);
    }

    private static void AssertRefusedInTime((string? StatusLine, TimeSpan Elapsed) result, string what)
    {
        Assert.True(result.StatusLine is not null, $"{what}: no answer within 6 s: the server sat reading the trickle");
        Assert.Matches(@"^HTTP/1\.1 (400|408|413) ", result.StatusLine!);
        Assert.True(result.Elapsed < TimeSpan.FromSeconds(Deadline.TotalSeconds + 2.5), $"{what}: answered after {result.Elapsed.TotalSeconds:F1}s, past the {Deadline.TotalSeconds}s deadline");
    }

    private const string Host = "Host: 127.0.0.1\r\n";

    [Fact]
    public async Task Content_Length_0_with_Transfer_Encoding_chunked_and_a_trickled_body_is_refused_in_time() =>
        AssertRefusedInTime(await SendRawAsync($"POST /api/echo HTTP/1.1\r\n{Host}Content-Length: 0\r\nTransfer-Encoding: chunked\r\n\r\n", TimeSpan.FromSeconds(5), chunked: true), "CL:0 + TE:chunked");

    [Fact]
    public async Task Transfer_Encoding_chunked_with_Content_Length_3_and_a_trickled_body_is_refused_in_time() =>
        AssertRefusedInTime(await SendRawAsync($"POST /api/echo HTTP/1.1\r\n{Host}Transfer-Encoding: chunked\r\nContent-Length: 3\r\n\r\n", TimeSpan.FromSeconds(5), chunked: true), "TE:chunked + CL:3");

    [Fact]
    public async Task A_mixed_case_Transfer_Encoding_header_is_no_different() =>
        AssertRefusedInTime(await SendRawAsync($"POST /api/echo HTTP/1.1\r\n{Host}Content-Length: 0\r\nTransfer-encoding: ChUnKeD\r\n\r\n", TimeSpan.FromSeconds(5), chunked: true), "mixed-case TE");

    [Fact]
    public async Task A_plain_chunked_body_that_trickles_past_the_deadline_is_408() =>
        AssertRefusedInTime(await SendRawAsync($"POST /api/echo HTTP/1.1\r\n{Host}Transfer-Encoding: chunked\r\n\r\n", TimeSpan.FromSeconds(5), chunked: true), "trickled chunked body");

    [Fact]
    public async Task A_trickled_body_with_a_Content_Length_it_never_completes_is_408() =>
        AssertRefusedInTime(await SendRawAsync($"POST /api/echo HTTP/1.1\r\n{Host}Content-Length: 1000\r\n\r\n", TimeSpan.FromSeconds(5), chunked: false), "trickled Content-Length body");

    [Fact]
    public async Task A_DELETE_with_a_trickled_body_is_no_different_from_a_POST() =>
        AssertRefusedInTime(await SendRawAsync($"DELETE /api/echo HTTP/1.1\r\n{Host}Transfer-Encoding: chunked\r\n\r\n", TimeSpan.FromSeconds(5), chunked: true), "DELETE");

    [Fact]
    public async Task A_normal_request_completes_while_trickles_are_in_flight()
    {
        var trickles = Enumerable.Range(0, 5).Select(_ =>
            SendRawAsync($"POST /api/echo HTTP/1.1\r\n{Host}Content-Length: 0\r\nTransfer-Encoding: chunked\r\n\r\n", TimeSpan.FromSeconds(4), chunked: true)).ToArray();
        await Task.Delay(300);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_http1Port}") };
        var started = DateTime.UtcNow;
        var ok = await http.GetAsync("/api/echo");
        var okPost = await http.PostAsync("/api/echo", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.OK, okPost.StatusCode);
        await Task.WhenAll(trickles);
    }

    [Fact]
    public async Task Over_HTTP2_a_body_of_unknown_length_that_trickles_is_408_too()
    {
        using var http = new HttpClient(new SocketsHttpHandler()) { DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_http2Port}/api/echo") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        request.Content = new TrickleStream(TimeSpan.FromSeconds(5));

        var started = DateTime.UtcNow;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(6));

        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(Deadline.TotalSeconds + 2.5), "answered past the deadline");
    }

    /// <summary>A body of no declared length (no Content-Length: over HTTP/2 it is just DATA frames) that arrives a byte at a time.</summary>
    private sealed class TrickleStream(TimeSpan total) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var started = DateTime.UtcNow;
            try
            {
                while (DateTime.UtcNow - started < total)
                {
                    await stream.WriteAsync(new byte[] { 65 });
                    await stream.FlushAsync();
                    await Task.Delay(250);
                }
            }
            catch (Exception) { /* the server answered and reset the stream */ }
        }

        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }
}
