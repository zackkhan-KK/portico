// PILOT-READINESS gap 18: a per-client cap on requests IN FLIGHT. Unit-level behaviour of the middleware and of the client key; the
// concurrency itself is proven on real Kestrel in ConcurrencyCapKestrelTests.
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Db;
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

    private static DefaultHttpContext Request(string ip, string path = "/api/x", Stream? body = null, string protocol = "HTTP/1.1")
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        ctx.Request.Path = path;
        ctx.Request.Method = "POST";
        ctx.Request.Protocol = protocol;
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
        Assert.Equal("1", over.Response.Headers["Retry-After"].ToString());
        Assert.Equal("close", over.Response.Headers.Connection.ToString());   // HTTP/1.x: do not keep the connection open to drain a body nobody will use
        over.Response.Body.Position = 0;
        Assert.Contains("retry_later", await new StreamReader(over.Response.Body).ReadToEndAsync());
        Assert.False(body.Touched, "nothing is read from the body of a refused request");
        Assert.Equal(2, Volatile.Read(ref reached));
        gate.SetResult();
        await Task.WhenAll(held).WaitAsync(Bound);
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

    // ---- the defaults are a fraction of the app pool (security 1) ----

    [Fact]
    public void The_defaults_leave_most_of_the_app_pool_to_everyone_else()
    {
        var cap = new ConcurrencyCapMiddleware(_ => Task.CompletedTask, new ConfigurationBuilder().Build());

        var api = cap.LimitFor("/api/staff/me");
        var register = cap.LimitFor("/register/business");

        Assert.Equal(PoolDefaults.AppMaxPoolSize / 4, api);          // 10 of 40: the session middleware opens a connection for every admitted /api request
        Assert.Equal(4, register);                                   // the public pages: a FIXED 4 (round 2), not a share of the pool
        Assert.Equal(2, cap.LimitFor("/api/public/submissions"));    // the upload POST: 2
        Assert.True(register < api && api < PoolDefaults.AppMaxPoolSize, "no single client may be allowed the whole pool");
    }

    [Fact]
    public void A_limit_can_be_set_per_prefix_and_the_longest_matching_prefix_wins()
    {
        var cfg = new Dictionary<string, string?>
        {
            ["Http:Concurrency:PerClient"] = "5", ["Http:Concurrency:Prefixes:0"] = "/api", ["Http:Concurrency:Prefixes:1"] = "/api/staff",
            ["Http:Concurrency:Limits:/api/staff"] = "2",
        };
        var cap = new ConcurrencyCapMiddleware(_ => Task.CompletedTask, new ConfigurationBuilder().AddInMemoryCollection(cfg).Build());

        Assert.Equal(5, cap.LimitFor("/api/public/forms"));
        Assert.Equal(2, cap.LimitFor("/api/staff/me"));
        Assert.Null(cap.LimitFor("/healthz"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("lots")]
    public void A_per_prefix_limit_that_is_not_a_positive_number_refuses_to_start(string value)
    {
        var cfg = new Dictionary<string, string?> { ["Http:Concurrency:Limits:/api"] = value };
        var ex = Assert.Throws<InvalidOperationException>(() => new ConcurrencyCapMiddleware(_ => Task.CompletedTask, new ConfigurationBuilder().AddInMemoryCollection(cfg).Build()));
        Assert.Contains("Http:Concurrency:Limits", ex.Message);
    }

    // ---- exactly the budget, under parallel load (qa 5) ----

    [Fact]
    public async Task Hold_N_refuse_several_release_one_and_exactly_one_more_is_admitted()
    {
        const int n = 3;
        var gates = new TaskCompletionSource[n + 2];
        for (var i = 0; i < gates.Length; i++) gates[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var cap = Make(async ctx => { var id = Interlocked.Increment(ref entered) - 1; await gates[id].Task; }, perClient: n, "/api");
        var held = Enumerable.Range(0, n).Select(_ => cap.InvokeAsync(Request("203.0.113.7"))).ToArray();
        while (Volatile.Read(ref entered) < n) await Task.Delay(5);

        for (var i = 0; i < 4; i++)   // several refusals: a REFUSED request must not free a slot
        {
            var refused = Request("203.0.113.7");
            await cap.InvokeAsync(refused).WaitAsync(Bound);
            Assert.Equal(StatusCodes.Status429TooManyRequests, refused.Response.StatusCode);
        }

        gates[0].SetResult();          // release ONE
        await held[0].WaitAsync(Bound);
        var admitted = Request("203.0.113.7");
        var admittedTask = cap.InvokeAsync(admitted);                     // takes the freed slot and waits on its own gate
        while (Volatile.Read(ref entered) < n + 1) await Task.Delay(5);
        var extra = Request("203.0.113.7");
        await cap.InvokeAsync(extra).WaitAsync(Bound);

        Assert.Equal(n + 1, Volatile.Read(ref entered));                  // exactly one more got in...
        Assert.Equal(StatusCodes.Status429TooManyRequests, extra.Response.StatusCode);   // ...and the next is refused again
        foreach (var g in gates) g.TrySetResult();
        await Task.WhenAll(held.Append(admittedTask)).WaitAsync(Bound);
    }

    [Fact]
    public async Task Under_a_few_hundred_parallel_requests_the_observed_concurrency_never_exceeds_the_cap_and_the_budget_is_whole_afterwards()
    {
        const int cap8 = 8;
        var current = 0;
        var max = 0;
        var admitted = 0;
        var cap = Make(async _ =>
        {
            var now = Interlocked.Increment(ref current);
            int seen;
            while (now > (seen = Volatile.Read(ref max))) Interlocked.CompareExchange(ref max, now, seen);
            Interlocked.Increment(ref admitted);
            await Task.Delay(2);
            await Task.Yield();
            Interlocked.Decrement(ref current);
        }, perClient: cap8, "/api");

        var results = await Task.WhenAll(Enumerable.Range(0, 400).Select(_ => Task.Run(async () =>
        {
            var ctx = Request("203.0.113.7");
            await cap.InvokeAsync(ctx);
            return ctx.Response.StatusCode;
        }))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(Volatile.Read(ref max) <= cap8, $"observed {max} requests in flight at once with a cap of {cap8}");
        Assert.Equal(400, results.Length);
        Assert.Equal(results.Count(r => r != StatusCodes.Status429TooManyRequests), Volatile.Read(ref admitted));   // every non-refused request really ran
        Assert.Contains(StatusCodes.Status429TooManyRequests, results);                                            // and the load really did exceed the cap

        // Afterwards nothing leaked: 8 fresh requests are all admitted together, and the 9th is refused.
        var gate = new TaskCompletionSource();
        var fresh = Make(async _ => await gate.Task, perClient: cap8, "/api");
        var eight = Enumerable.Range(0, cap8).Select(_ => fresh.InvokeAsync(Request("203.0.113.9"))).ToArray();
        await Task.Delay(30);
        var ninth = Request("203.0.113.9");
        await fresh.InvokeAsync(ninth).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status429TooManyRequests, ninth.Response.StatusCode);
        gate.SetResult();
        await Task.WhenAll(eight).WaitAsync(Bound);

        // The same cap instance that took the load is whole too: nothing leaked in IT.
        var after = new List<DefaultHttpContext>();
        var again = Enumerable.Range(0, cap8).Select(_ => { var c = Request("203.0.113.7"); after.Add(c); return cap.InvokeAsync(c); }).ToArray();
        await Task.WhenAll(again).WaitAsync(Bound);
        Assert.All(after, c => Assert.NotEqual(StatusCodes.Status429TooManyRequests, c.Response.StatusCode));
    }

    [Fact]
    public void Hammered_by_dedicated_threads_released_together_the_cap_is_never_exceeded_and_the_counts_are_never_corrupted()
    {
        // Thread-pool tasks rarely hit the check-then-act window; 32 dedicated threads released by a barrier hit it every round.
        const int cap8 = 8, threads = 32, rounds = 40;
        var current = 0;
        var max = 0;
        Exception? error = null;
        var cap = Make(_ =>
        {
            var now = Interlocked.Increment(ref current);
            int seen;
            while (now > (seen = Volatile.Read(ref max))) Interlocked.CompareExchange(ref max, now, seen);
            Thread.SpinWait(20_000);   // long enough that over-admitted requests overlap
            Interlocked.Decrement(ref current);
            return Task.CompletedTask;
        }, perClient: cap8, "/api");

        using var barrier = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            try
            {
                for (var round = 0; round < rounds; round++)
                {
                    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("a worker never reached the barrier");
                    cap.InvokeAsync(Request("203.0.113.7")).GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref error, ex, null);   // a corrupted dictionary throws here
                barrier.RemoveParticipant();
            }
        })).ToList();
        workers.ForEach(t => t.Start());
        foreach (var t in workers) Assert.True(t.Join(TimeSpan.FromSeconds(60)), "a worker did not finish");

        Assert.Null(error);
        Assert.True(Volatile.Read(ref max) <= cap8, $"observed {max} requests inside the endpoint at once with a cap of {cap8}");
    }

    // ---- HTTP/2 has no Connection header ----

    [Fact]
    public async Task A_refusal_on_an_HTTP2_request_does_not_set_the_connection_specific_Connection_header()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task, perClient: 1, "/api");
        var held = cap.InvokeAsync(Request("203.0.113.7", protocol: "HTTP/2"));
        await Task.Delay(30);

        var over = Request("203.0.113.7", protocol: "HTTP/2");
        await cap.InvokeAsync(over).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, over.Response.StatusCode);
        Assert.Equal("1", over.Response.Headers["Retry-After"].ToString());
        Assert.False(over.Response.Headers.ContainsKey("Connection"));
        gate.SetResult();
        await held.WaitAsync(Bound);
    }

    // ---- scope: path segments (qa 6) ----

    [Theory]
    [InlineData("/api/x", true)]
    [InlineData("/api", true)]
    [InlineData("/API/x", true)]            // paths are case-insensitive, like routing
    [InlineData("/Register/page", true)]
    [InlineData("/apiary", false)]          // a segment boundary, not a string prefix
    [InlineData("/apiary/x", false)]
    [InlineData("/registered", false)]
    [InlineData("/assets/site.css", false)]
    public void A_prefix_matches_whole_path_segments_only(string path, bool capped)
    {
        var cap = new ConcurrencyCapMiddleware(_ => Task.CompletedTask, new ConfigurationBuilder().Build());

        Assert.Equal(capped, cap.LimitFor(path).HasValue);
    }

    [Fact]
    public async Task A_trailing_slash_in_a_configured_prefix_is_ignored()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task, perClient: 1, "/api/");
        var held = cap.InvokeAsync(Request("203.0.113.7", "/api/a"));
        await Task.Delay(30);

        var over = Request("203.0.113.7", "/api/b");
        await cap.InvokeAsync(over).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, over.Response.StatusCode);
        gate.SetResult();
        await held.WaitAsync(Bound);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("api")]
    public void A_prefix_that_is_the_whole_site_or_has_no_leading_slash_refuses_to_start(string prefix)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, 1, prefix));
        Assert.Contains("Http:Concurrency:Prefixes", ex.Message);
    }

    // ---- the forwarded-headers settings (security 2, 6) ----

    private static void Forwarded(params (string key, string value)[] settings)
    {
        var data = settings.ToDictionary(s => s.key, s => (string?)s.value);
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UsePorticoForwardedHeaders(new ConfigurationBuilder().AddInMemoryCollection(data).Build());
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("128.0.0.0/1")]
    [InlineData("10.0.0.0/7")]
    [InlineData("::/0")]
    [InlineData("2000::/3")]
    [InlineData("2001::/31")]
    [InlineData("::ffff:0:0/96")]           // the whole IPv4 internet, written as IPv4-mapped IPv6
    [InlineData("::ffff:0:0/100")]          // the same as an IPv4 /4
    [InlineData("::/64")]                    // an IPv6 range that contains the IPv4-mapped space
    public void A_range_that_is_far_too_broad_is_refused(string range) =>
        Assert.Contains("Http:TrustedProxies", Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", range))).Message);

    [Theory]
    [InlineData("10.0.0.0/8")]
    [InlineData("10.1.2.3")]
    [InlineData("10.1.2.3/32")]
    [InlineData("2001:db8::/48")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:10.0.0.0/104")]     // the IPv4-mapped spelling of 10.0.0.0/8
    public void The_broadest_allowed_ranges_and_single_addresses_are_accepted(string range) =>
        Forwarded(("Http:TrustedProxies:0", range));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("many")]
    [InlineData("11")]
    public void The_number_of_trusted_hops_must_be_a_small_positive_number(string value) =>
        Assert.Contains("Http:ForwardedHeaders:ForwardLimit", Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", "10.1.2.3"), ("Http:ForwardedHeaders:ForwardLimit", value))).Message);

    [Fact]
    public void The_number_of_trusted_hops_defaults_to_one_and_can_be_raised_for_a_chain_of_proxies()
    {
        Forwarded(("Http:TrustedProxies:0", "10.1.2.3"));
        Forwarded(("Http:TrustedProxies:0", "10.1.2.3"), ("Http:ForwardedHeaders:ForwardLimit", "2"));
        Assert.Equal(1, TrustedProxies.DefaultForwardLimit);
    }

    // ---- scope ----

    [Fact]
    public async Task Only_the_capped_prefixes_are_capped_and_api_and_register_share_one_in_flight_count_per_client()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task, perClient: 4, "/api", "/register");
        var held = Enumerable.Range(0, 4).Select(_ => cap.InvokeAsync(Request("203.0.113.7", "/api/staff/me"))).ToArray();   // four /api requests: /api's whole budget
        await Task.Delay(30);

        var outside = Request("203.0.113.7", "/assets/site.css");
        var outsideTask = cap.InvokeAsync(outside);
        var register = Request("203.0.113.7", "/register/business");
        await cap.InvokeAsync(register).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, register.Response.StatusCode);          // /register counts against the same client budget
        gate.SetResult();
        await Task.WhenAll(held.Append(outsideTask)).WaitAsync(Bound);
        Assert.NotEqual(StatusCodes.Status429TooManyRequests, outside.Response.StatusCode);        // a path outside the prefixes is not capped

        var gate2 = new TaskCompletionSource();
        var defaults = new ConcurrencyCapMiddleware(async _ => await gate2.Task,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Http:Concurrency:PerClient"] = "1" }).Build());
        var apiHeld = defaults.InvokeAsync(Request("203.0.113.9", "/api/a"));
        await Task.Delay(30);
        var apiAgain = Request("203.0.113.9", "/api/b");
        await defaults.InvokeAsync(apiAgain).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status429TooManyRequests, apiAgain.Response.StatusCode);          // no configuration: /api is capped at PerClient

        var regHeld = Enumerable.Range(0, 3).Select(i => defaults.InvokeAsync(Request("203.0.113.9", "/register/x" + i))).ToArray();   // /register has a FIXED 4: three more fit beside the held /api
        await Task.Delay(30);
        var regOver = Request("203.0.113.9", "/register/y");
        await defaults.InvokeAsync(regOver).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status429TooManyRequests, regOver.Response.StatusCode);           // the in-flight count (4) is shared and /register's limit is 4
        gate2.SetResult();
        await Task.WhenAll(regHeld.Append(apiHeld)).WaitAsync(Bound);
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
