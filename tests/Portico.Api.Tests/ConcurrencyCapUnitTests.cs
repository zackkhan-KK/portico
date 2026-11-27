// PILOT-READINESS gap 18: a per-client cap on requests IN FLIGHT. Unit-level behaviour of the middleware and of the client key; the
// concurrency itself is proven on real Kestrel in ConcurrencyCapKestrelTests.
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ConcurrencyCapUnitTests
{
    // A refused request must come back at once. Without a bound, a request the cap should have refused would run into the held endpoint and wait
    // for a gate that nobody opens, and the red run would hang instead of failing.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(3);

    private static ConcurrencyCapMiddleware Make(RequestDelegate next, int perClient, params string[] prefixes)
    {
        var data = new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = perClient.ToString() };
        for (var i = 0; i < prefixes.Length; i++) data[$"Http:Concurrency:Prefixes:{i}"] = prefixes[i];
        return new ConcurrencyCapMiddleware(next, new ConfigurationBuilder().AddInMemoryCollection(data).Build());
    }

    private static DefaultHttpContext Request(string ip, string path = "/api/x", Stream? body = null)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        ctx.Request.Path = path;
        ctx.Request.Method = "POST";
        ctx.Request.Body = body ?? Stream.Null;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private sealed class ExplodingBody : Stream
    {
        public bool Touched;
        public override int Read(byte[] buffer, int offset, int count) { Touched = true; throw new InvalidOperationException("the body was read"); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { Touched = true; throw new InvalidOperationException("the body was read"); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- the client key ----

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]                 // IPv4 over a dual-stack socket is the IPv4 client
    [InlineData("2001:db8:aaaa:bbbb:1:2:3:4", "2001:db8:aaaa:bbbb::/64")]
    [InlineData("2001:db8:aaaa:bbbb:ffff:ffff:ffff:ffff", "2001:db8:aaaa:bbbb::/64")]
    public void The_client_key_is_the_address_for_IPv4_and_the_slash_64_for_IPv6(string ip, string key) =>
        Assert.Equal(key, ClientNetwork.Key(IPAddress.Parse(ip)));

    [Fact]
    public void Two_addresses_in_one_slash_64_share_a_key_and_two_slash_64s_do_not()
    {
        Assert.Equal(ClientNetwork.Key(IPAddress.Parse("2001:db8:1:2::1")), ClientNetwork.Key(IPAddress.Parse("2001:db8:1:2::ffff")));
        Assert.NotEqual(ClientNetwork.Key(IPAddress.Parse("2001:db8:1:2::1")), ClientNetwork.Key(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.Equal("unknown", ClientNetwork.Key(null));
    }

    [Fact]
    public void The_key_agrees_with_the_one_the_sign_in_limiter_already_uses()
    {
        foreach (var ip in new[] { "203.0.113.7", "::ffff:203.0.113.7", "2001:db8:1:2:3:4:5:6", "fe80::1" })
            Assert.Equal(AuthRateLimiter.NormalizeIp(ip), ClientNetwork.Key(IPAddress.Parse(ip)));
    }

    // ---- the cap ----

    [Fact]
    public async Task The_request_over_the_cap_is_429_with_Retry_After_and_its_body_is_never_read_and_the_pipeline_never_sees_it()
    {
        var gate = new TaskCompletionSource();
        var reached = 0;
        var cap = Make(async _ => { Interlocked.Increment(ref reached); await gate.Task; }, perClient: 2, "/api");
        var held = new[] { cap.InvokeAsync(Request("203.0.113.7")), cap.InvokeAsync(Request("203.0.113.7")) };
        while (Volatile.Read(ref reached) < 2) await Task.Delay(5);

        var body = new ExplodingBody();
        var over = Request("203.0.113.7", body: body);
        await cap.InvokeAsync(over).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, over.Response.StatusCode);
        Assert.True(over.Response.Headers.ContainsKey("Retry-After"));
        Assert.False(body.Touched, "nothing is read from the body of a refused request");
        Assert.Equal(2, Volatile.Read(ref reached));
        gate.SetResult();
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task A_different_client_is_not_held_up_by_a_full_one()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async ctx => { if (ctx.Connection.RemoteIpAddress!.ToString() == "203.0.113.7") await gate.Task; }, perClient: 1, "/api");
        var held = cap.InvokeAsync(Request("203.0.113.7"));
        await Task.Delay(30);

        var other = Request("198.51.100.9");
        await cap.InvokeAsync(other).WaitAsync(Bound);

        Assert.NotEqual(StatusCodes.Status429TooManyRequests, other.Response.StatusCode);
        var same = Request("203.0.113.7");
        await cap.InvokeAsync(same).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status429TooManyRequests, same.Response.StatusCode);
        gate.SetResult();
        await held;
    }

    [Fact]
    public async Task An_IPv6_slash_64_is_one_client()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task, perClient: 2, "/api");
        var held = new[] { cap.InvokeAsync(Request("2001:db8:1:2::1")), cap.InvokeAsync(Request("2001:db8:1:2::2")) };   // two ADDRESSES, one /64
        await Task.Delay(30);

        var third = Request("2001:db8:1:2::ffff");
        await cap.InvokeAsync(third).WaitAsync(Bound);
        var otherNetwork = Request("2001:db8:1:3::1");
        var otherTask = cap.InvokeAsync(otherNetwork);

        Assert.Equal(StatusCodes.Status429TooManyRequests, third.Response.StatusCode);   // the third address of the same /64 is over the cap
        gate.SetResult();
        await Task.WhenAll(held);
        await otherTask;
        Assert.NotEqual(StatusCodes.Status429TooManyRequests, otherNetwork.Response.StatusCode);   // another /64 has its own budget
    }

    // ---- the slot is released ----

    [Fact]
    public async Task The_slot_is_released_when_the_request_completes()
    {
        var cap = Make(_ => Task.CompletedTask, perClient: 1, "/api");
        for (var i = 0; i < 5; i++)
        {
            var ctx = Request("203.0.113.7");
            await cap.InvokeAsync(ctx).WaitAsync(Bound);
            Assert.NotEqual(StatusCodes.Status429TooManyRequests, ctx.Response.StatusCode);
        }
    }

    [Fact]
    public async Task The_slot_is_released_when_the_request_throws()
    {
        var calls = 0;
        var cap = Make(_ => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("boom") : Task.CompletedTask, perClient: 1, "/api");

        await Assert.ThrowsAsync<InvalidOperationException>(() => cap.InvokeAsync(Request("203.0.113.7")));
        var next = Request("203.0.113.7");
        await cap.InvokeAsync(next).WaitAsync(Bound);

        Assert.NotEqual(StatusCodes.Status429TooManyRequests, next.Response.StatusCode);
    }

    [Fact]
    public async Task The_slot_is_released_when_the_client_aborts()
    {
        using var abort = new CancellationTokenSource();
        // One middleware instance throughout: /api/wait holds until its request is aborted, anything else returns at once.
        var cap = Make(ctx => ctx.Request.Path.Value!.EndsWith("/wait") ? Task.Delay(Timeout.Infinite, ctx.RequestAborted) : Task.CompletedTask, perClient: 1, "/api");
        var first = Request("203.0.113.7", "/api/wait");
        first.RequestAborted = abort.Token;
        var running = cap.InvokeAsync(first);
        await Task.Delay(30);

        var refused = Request("203.0.113.7", "/api/ok");
        await cap.InvokeAsync(refused).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.Response.StatusCode);   // while it runs, its slot is taken

        await abort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        var after = Request("203.0.113.7", "/api/ok");
        await cap.InvokeAsync(after).WaitAsync(Bound);
        Assert.NotEqual(StatusCodes.Status429TooManyRequests, after.Response.StatusCode);  // the aborted request gave its slot back
    }

    // ---- where it sits ----

    [Fact]
    public void The_cap_runs_after_the_exception_handler_and_forwarded_headers_and_before_anything_that_reads_a_body_or_opens_a_connection()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        var program = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Portico.Api", "Program.cs"));
        int At(string needle) { var i = program.IndexOf(needle, StringComparison.Ordinal); Assert.True(i >= 0, $"Program.cs does not contain {needle}"); return i; }

        var order = new[]
        {
            At("app.UseExceptionHandler("), At("app.UsePorticoForwardedHeaders("), At("app.UseMiddleware<ConcurrencyCapMiddleware>()"),
            At("app.UseMiddleware<RequestBodyGuardMiddleware>()"), At("app.UseMiddleware<AuthRateLimitMiddleware>()"), At("app.UseMiddleware<SessionContextMiddleware>()"),
        };
        Assert.Equal(order.OrderBy(i => i), order);   // a refused request must never reach the body guard, the auth limiter or a database connection
    }

    // ---- scope ----

    [Fact]
    public async Task Only_the_configured_prefixes_are_capped_and_the_default_covers_api_and_register()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task, perClient: 1, "/api", "/register");
        var held = cap.InvokeAsync(Request("203.0.113.7", "/api/staff/me"));
        await Task.Delay(30);

        var outside = Request("203.0.113.7", "/assets/site.css");
        var outsideTask = cap.InvokeAsync(outside);
        var register = Request("203.0.113.7", "/register/business");
        await cap.InvokeAsync(register).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, register.Response.StatusCode);          // /register counts against the same client budget
        gate.SetResult();
        await Task.WhenAll(held, outsideTask);
        Assert.NotEqual(StatusCodes.Status429TooManyRequests, outside.Response.StatusCode);        // a path outside the prefixes is not capped

        var defaults = new ConcurrencyCapMiddleware(async _ => await new TaskCompletionSource().Task,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = "1" }).Build());
        _ = defaults.InvokeAsync(Request("203.0.113.9", "/api/a"));
        await Task.Delay(30);
        var apiAgain = Request("203.0.113.9", "/api/b");
        var regAgain = Request("203.0.113.9", "/register/x");
        await defaults.InvokeAsync(apiAgain).WaitAsync(Bound);
        await defaults.InvokeAsync(regAgain).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status429TooManyRequests, apiAgain.Response.StatusCode);          // no configuration: /api is capped
        Assert.Equal(StatusCodes.Status429TooManyRequests, regAgain.Response.StatusCode);          // and so is /register
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("many")]
    public void A_cap_that_is_not_a_positive_number_refuses_to_start(string value)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = value }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => new ConcurrencyCapMiddleware(_ => Task.CompletedTask, cfg));
        Assert.Contains("Http:Concurrency:PerClient", ex.Message);
    }
}
