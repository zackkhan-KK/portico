// PILOT-READINESS gap 18, supervisor decision 3 (27 Nov): a per-client, per-MINUTE limit on the public upload POST, beside the per-client concurrency cap.
// The cap bounds how many uploads one client holds at once; it does not stop a client that reconnects the moment each slow upload is cut off at its 10 s body
// deadline, so eight addresses (or /64s) could still keep the global ceiling of 16 full. A rate bounds how often a client may START one.
//
//   - 6 uploads per client per minute by default (Http:RateLimits:UploadsPerMinute, 1..1000): a person registering does one, perhaps two; nobody does six in a minute by hand;
//   - a sliding window of the last 60 seconds, counting the uploads that were ADMITTED (a refused attempt does not extend the wait);
//   - the client is the same key the cap and the sign-in limiter use (ClientNetwork.Key: IPv4 address, IPv6 /64, IPv4-mapped is the IPv4 client);
//   - over the limit: 429 retry_later in plain words, Retry-After in seconds, Connection: close on HTTP/1.x, the body not read, the endpoint not reached, so no row is written;
//   - it runs AFTER the cap: a request the cap refused does not use up a rate budget it never got to spend.
using System.Net;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class UploadRateLimitTests
{
    private const string Upload = "/api/public/submissions";
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private sealed class Reached { public int Count; }

    private static UploadRateLimitMiddleware Make(ManualTime clock, Reached reached, string? perMinute = null)
    {
        var data = new Dictionary<string, string?>();
        if (perMinute is not null) data[UploadRateLimitMiddleware.Setting] = perMinute;
        return new UploadRateLimitMiddleware(_ => { Interlocked.Increment(ref reached.Count); return Task.CompletedTask; }, new ConfigurationBuilder().AddInMemoryCollection(data).Build(), clock);
    }

    private static DefaultHttpContext Request(string ip, string path = Upload, string method = "POST", Stream? body = null, string protocol = "HTTP/1.1")
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        ctx.Request.Path = path;
        ctx.Request.Method = method;
        ctx.Request.Protocol = protocol;
        ctx.Request.Body = body ?? Stream.Null;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static string Body(HttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        return new StreamReader(ctx.Response.Body).ReadToEnd();
    }

    private static async Task<int> SendAsync(UploadRateLimitMiddleware mw, string ip, string path = Upload, string method = "POST")
    {
        var ctx = Request(ip, path, method);
        await mw.InvokeAsync(ctx);
        return ctx.Response.StatusCode == 200 ? 200 : ctx.Response.StatusCode;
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

    // ---- the number ----

    [Fact]
    public async Task The_default_is_six_a_minute_per_client_and_the_seventh_is_refused()
    {
        Assert.Equal(6, UploadRateLimitMiddleware.DefaultPerMinute);
        var clock = new ManualTime(Start); var reached = new Reached();
        var mw = Make(clock, reached);

        for (var i = 0; i < 6; i++) Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));

        Assert.Equal(6, reached.Count);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("3", 3)]
    [InlineData("1000", 1000)]
    public async Task The_setting_is_honoured(string setting, int allowed)
    {
        var clock = new ManualTime(Start); var reached = new Reached();
        var mw = Make(clock, reached, setting);

        for (var i = 0; i < allowed; i++) Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1001")]
    [InlineData("many")]
    [InlineData("")]
    [InlineData("2.5")]
    public void A_setting_that_is_not_a_whole_number_from_1_to_1000_refuses_to_start(string setting)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Make(new ManualTime(Start), new Reached(), setting));
        Assert.Contains(UploadRateLimitMiddleware.Setting, ex.Message);
    }

    // ---- the refusal ----

    [Fact]
    public async Task The_refusal_is_a_429_in_plain_words_with_Retry_After_and_the_endpoint_is_not_reached()
    {
        var clock = new ManualTime(Start); var reached = new Reached();
        var mw = Make(clock, reached, "2");
        await SendAsync(mw, "203.0.113.7"); await SendAsync(mw, "203.0.113.7");
        clock.Advance(TimeSpan.FromSeconds(20));

        var refused = Request("203.0.113.7");
        await mw.InvokeAsync(refused);

        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.Response.StatusCode);
        Assert.Equal(2, reached.Count);                                                     // the endpoint was not reached: nothing was saved
        var text = Body(refused);
        Assert.Contains("retry_later", text);
        Assert.Contains("uploads", text);
        Assert.Contains("Nothing was saved", text);
        Assert.Contains("minute", text);
        // the oldest upload was 20 s ago, so it leaves the window in 40 s
        Assert.Equal("40", Assert.Single(refused.Response.Headers.RetryAfter.ToArray()));
    }

    [Fact]
    public async Task A_refused_request_does_not_read_its_body_and_on_HTTP_1_closes_the_connection()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");
        await SendAsync(mw, "203.0.113.7");
        var body = new ExplodingBody();
        var refused = Request("203.0.113.7", body: body);

        await mw.InvokeAsync(refused);

        Assert.Equal(429, refused.Response.StatusCode);
        Assert.False(body.Touched);
        Assert.Equal("close", refused.Response.Headers.Connection.ToString());
        var h2 = Request("203.0.113.7", protocol: "HTTP/2");
        await mw.InvokeAsync(h2);
        Assert.Equal(429, h2.Response.StatusCode);
        Assert.False(h2.Response.Headers.ContainsKey("Connection"), "HTTP/2 forbids the Connection header");
    }

    // ---- the window ----

    [Fact]
    public async Task The_window_slides_a_slot_frees_when_the_oldest_upload_is_a_minute_old()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "2");
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));          // t = 0
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));          // t = 30
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));

        clock.Advance(TimeSpan.FromSeconds(29));                         // t = 59: the first is 59 s old, still inside
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));
        clock.Advance(TimeSpan.FromSeconds(2));                          // t = 61: the first has left, the second (31 s old) has not
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));
    }

    [Fact]
    public async Task A_refused_attempt_does_not_extend_the_wait()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
        for (var i = 0; i < 11; i++) { clock.Advance(TimeSpan.FromSeconds(5)); Assert.Equal(429, await SendAsync(mw, "203.0.113.7")); }   // t = 55, hammering

        clock.Advance(TimeSpan.FromSeconds(6));                          // t = 61

        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
    }

    // ---- one client ----

    [Fact]
    public async Task Each_client_has_its_own_budget()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");

        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));
        Assert.Equal(200, await SendAsync(mw, "203.0.113.8"));          // another IPv4 address is another client
    }

    [Fact]
    public async Task An_IPv6_client_is_its_slash_64_and_an_IPv4_mapped_address_is_the_IPv4_client()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");

        Assert.Equal(200, await SendAsync(mw, "2001:db8:1:2::1"));
        Assert.Equal(429, await SendAsync(mw, "2001:db8:1:2:ffff:ffff:ffff:ffff"));   // the same /64: the same subscriber
        Assert.Equal(200, await SendAsync(mw, "2001:db8:1:3::1"));                   // the next /64 is someone else
        Assert.Equal(200, await SendAsync(mw, "203.0.113.9"));
        Assert.Equal(429, await SendAsync(mw, "::ffff:203.0.113.9"));                 // the same client over a dual-stack socket
    }

    [Fact]
    public async Task A_request_with_no_peer_address_is_one_client_not_a_free_pass()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");
        var a = Request("203.0.113.7"); a.Connection.RemoteIpAddress = null;
        var b = Request("203.0.113.7"); b.Connection.RemoteIpAddress = null;

        await mw.InvokeAsync(a); await mw.InvokeAsync(b);

        Assert.Equal(200, a.Response.StatusCode);
        Assert.Equal(429, b.Response.StatusCode);
    }

    // ---- what is counted ----

    [Fact]
    public async Task Only_writes_to_the_upload_path_are_counted()
    {
        var clock = new ManualTime(Start); var reached = new Reached();
        var mw = Make(clock, reached, "1");

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(200, await SendAsync(mw, "203.0.113.7", Upload, "GET"));          // reads of it
            Assert.Equal(200, await SendAsync(mw, "203.0.113.7", "/api/other", "POST"));   // other paths
            Assert.Equal(200, await SendAsync(mw, "203.0.113.7", "/api/public/submissionsx", "POST"));   // whole segments only
        }
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));                              // and the one upload is still the first
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));
    }

    [Theory]
    [InlineData("//api/public/submissions")]
    [InlineData("/api//public///submissions/")]
    [InlineData("/API/Public/Submissions")]
    [InlineData("/api/public/submissions/abc123")]   // anything beneath it
    public async Task The_path_is_judged_the_way_the_cap_judges_it(string path)
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");

        Assert.Equal(200, await SendAsync(mw, "203.0.113.7", path));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7", Upload));                      // the same budget as the plain path
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Every_write_method_counts_not_only_POST(string method)
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");

        Assert.Equal(200, await SendAsync(mw, "203.0.113.7", Upload, method));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7", Upload, "POST"));
    }

    // ---- round 2 (QA 5, 7): exempt methods, the exact boundary, concurrency ----

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("TRACE")]
    public async Task A_safe_method_to_the_upload_path_is_never_counted_and_never_refused(string method)
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");

        for (var i = 0; i < 20; i++) Assert.Equal(200, await SendAsync(mw, "203.0.113.7", Upload, method));

        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));      // the one allowed upload is still the first
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));
    }

    [Fact]
    public async Task A_slot_frees_at_exactly_sixty_seconds_and_not_a_millisecond_before()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "1");
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));

        clock.Advance(TimeSpan.FromSeconds(59.999));
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));        // 59.999 s: still inside the window
        clock.Advance(TimeSpan.FromMilliseconds(1));                  // 60.000 s exactly: the upload has left it
        Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));
    }

    [Fact]
    public async Task Two_hundred_parallel_requests_from_one_client_admit_exactly_the_limit()
    {
        var clock = new ManualTime(Start); var reached = new Reached();
        var mw = Make(clock, reached, "6");
        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 200).Select(_ => Task.Run(async () => { start.Wait(); return await SendAsync(mw, "203.0.113.7"); })).ToArray();

        start.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(6, results.Count(r => r == 200));
        Assert.Equal(194, results.Count(r => r == 429));
        Assert.Equal(6, reached.Count);                                // and the endpoint was reached exactly six times
    }

    [Fact]
    public void Hammered_by_dedicated_threads_the_limiter_admits_exactly_the_limit_in_every_round()
    {
        // Sixteen threads are released together by a barrier, each round on a fresh client: a limiter without its lock lets two threads create the client's window, or both
        // see "five admitted" and admit a sixth, in some of the 400 rounds. 200 tasks on the thread pool (the test above) can happen to run one after the other; these cannot.
        const int threads = 16, rounds = 400, limit = 6;
        var mw = Make(new ManualTime(Start), new Reached(), limit.ToString());
        var admitted = new int[rounds];
        var errors = new List<string>();
        using var barrier = new Barrier(threads);
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            try
            {
                for (var r = 0; r < rounds; r++)
                {
                    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("the other threads did not arrive");
                    var ctx = Request(Address(r));                        // every thread of a round is the same client
                    mw.InvokeAsync(ctx).GetAwaiter().GetResult();
                    if (ctx.Response.StatusCode == 200) Interlocked.Increment(ref admitted[r]);
                }
            }
            catch (Exception e) { lock (errors) errors.Add(e.GetType().Name + ": " + e.Message); }
        })).ToList();

        workers.ForEach(t => t.Start());
        foreach (var t in workers) Assert.True(t.Join(TimeSpan.FromSeconds(60)), "a worker thread did not finish");

        Assert.True(errors.Count == 0, "the limiter threw under contention: " + string.Join("; ", errors.Distinct()));
        var wrong = Enumerable.Range(0, rounds).Where(r => admitted[r] != limit).Select(r => $"round {r}: {admitted[r]}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {rounds} rounds did not admit exactly {limit}: " + string.Join(", ", wrong.Take(10)));
    }

    // ---- round 2 (security 1, QA 4): the table is bounded ----

    private static string Address(int i) => $"10.{i / 65536}.{i / 256 % 256}.{i % 256}";

    [Fact]
    public async Task A_flood_of_live_distinct_clients_keeps_the_table_within_the_ceiling_and_sweeps_at_most_once_in_the_interval()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "6");

        for (var i = 0; i < 12_000; i++) await SendAsync(mw, Address(i));   // the clock does not move: every client is live

        Assert.True(mw.TrackedClients <= UploadRateLimitMiddleware.MaxClients + 64, $"{mw.TrackedClients} clients are tracked, the ceiling is {UploadRateLimitMiddleware.MaxClients} plus 64 overflow shards");
        Assert.True(mw.Sweeps <= 1, $"{mw.Sweeps} sweeps in one instant: the table is walked on every request, and a flood of live clients makes that quadratic");
    }

    [Fact]
    public async Task Past_the_ceiling_new_clients_share_hashed_overflow_budgets_while_the_clients_already_tracked_keep_their_own()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "6");
        Assert.Equal(200, await SendAsync(mw, Address(0)));            // tracked from the very first request: it has its own entry

        var refused = 0;
        for (var i = 1; i < 12_000; i++) if (await SendAsync(mw, Address(i)) == 429) refused++;

        Assert.True(refused >= 1000, $"only {refused} of the 2000 clients past the ceiling were refused: the overflow shards are not shared (64 shards of 6 uploads admit at most 384)");
        for (var i = 0; i < 5; i++) Assert.Equal(200, await SendAsync(mw, Address(0)));   // its own budget, untouched by the flood: five more is six in all
        Assert.Equal(429, await SendAsync(mw, Address(0)));
    }

    [Fact]
    public async Task A_client_that_exhausted_its_limit_is_still_refused_after_a_flood_forces_a_sweep()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "6");
        for (var i = 0; i < 6; i++) Assert.Equal(200, await SendAsync(mw, "203.0.113.7"));   // X: its whole budget at t = 0
        clock.Advance(TimeSpan.FromSeconds(30));

        for (var i = 0; i < 1100; i++) await SendAsync(mw, Address(i));                       // more than PruneAbove: a sweep is due at +30 s

        Assert.True(mw.Sweeps >= 1, "the flood did not force a sweep, so this test proves nothing");
        Assert.Equal(429, await SendAsync(mw, "203.0.113.7"));         // X is 30 s into its window: a sweep must not forget it
    }

    // ---- memory ----

    [Fact]
    public async Task A_client_that_has_been_quiet_for_a_minute_is_forgotten()
    {
        var clock = new ManualTime(Start);
        var mw = Make(clock, new Reached(), "6");
        for (var i = 0; i < 3000; i++) await SendAsync(mw, $"10.{i / 65536}.{i / 256 % 256}.{i % 256}");   // 3000 distinct clients, one upload each
        Assert.True(mw.TrackedClients >= 3000);

        clock.Advance(TimeSpan.FromSeconds(61));
        await SendAsync(mw, "203.0.113.7");

        Assert.True(mw.TrackedClients <= 10, $"{mw.TrackedClients} clients are still tracked a minute after their one upload");
    }
}

/// <summary>The REAL Program: the middleware is registered, after the cap, and the setting reaches it.</summary>
[Collection(PorticoCollection.Name)]
public sealed class UploadRateLimitPipelineTests(PorticoFixture fx)
{
    private const string Upload = "/api/public/submissions";

    private PorticoApiFactory Factory(int perMinute, int? perClient = null)
    {
        var settings = new Dictionary<string, string> { [UploadRateLimitMiddleware.Setting] = perMinute.ToString() };
        // the upload POST has its own fixed per-client limit of 2 (not a share of PerClient), so a limit of 1 on it is named too
        if (perClient is { } n) { settings["Http:Concurrency:PerClient"] = n.ToString(); settings["Http:Concurrency:AllowAbovePool"] = "true"; settings["Http:Concurrency:Limits:" + Upload] = n.ToString(); }
        return new PorticoApiFactory(fx.AppConnectionString, settings);
    }

    private static HttpClient Client(PorticoApiFactory factory) => factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client) =>
        await client.PostAsync(Upload, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

    private async Task<(long Submissions, long Audit)> RowsAsync()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.ExecuteScalarAsync<long>("select count(*) from submission"), await db.ExecuteScalarAsync<long>("select count(*) from audit_event"));
    }

    [Fact]
    public async Task The_real_pipeline_refuses_the_third_upload_in_a_minute_in_plain_words_and_writes_no_row()
    {
        using var factory = Factory(perMinute: 2);
        using var client = Client(factory);
        var before = await RowsAsync();

        using var first = await PostAsync(client);
        using var second = await PostAsync(client);
        using var third = await PostAsync(client);

        Assert.NotEqual(System.Net.HttpStatusCode.TooManyRequests, first.StatusCode);      // it got as far as the router (this branch has no upload endpoint to answer it)
        Assert.NotEqual(System.Net.HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Contains("Nothing was saved", await third.Content.ReadAsStringAsync());
        Assert.InRange(int.Parse(Assert.Single(third.Headers.GetValues("Retry-After"))), 1, 60);
        Assert.Equal(before, await RowsAsync());
    }

    [Fact]
    public async Task A_request_the_cap_refused_did_not_spend_the_rate_budget()
    {
        ProbeHold.Reset();
        using var factory = Factory(perMinute: 1, perClient: 1);
        using var client = Client(factory);
        var held = client.GetAsync("/api/_probe/hold", HttpCompletionOption.ResponseHeadersRead);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref ProbeHold.Reached) < 1 && DateTime.UtcNow < until) await Task.Delay(10);

        // The client's one slot is taken: these are refused by the CAP ("at once"), before the rate limit sees them.
        for (var i = 0; i < 3; i++)
        {
            using var refused = await PostAsync(client);
            Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.Contains("at once", await refused.Content.ReadAsStringAsync());
        }
        ProbeHold.Gate.SetResult();
        (await held.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();

        // The slot comes back just after the held response is written: look for a short while. The FIRST upload now admitted must still have its whole budget.
        System.Net.HttpStatusCode status = System.Net.HttpStatusCode.TooManyRequests; string text = "";
        for (var i = 0; i < 200; i++)                                                       // up to five seconds, and it stops at the first admitted request
        {
            if (i > 0) await Task.Delay(25);
            using var attempt = await PostAsync(client);
            status = attempt.StatusCode; text = await attempt.Content.ReadAsStringAsync();
            if (!text.Contains("at once")) break;
        }
        Assert.NotEqual(System.Net.HttpStatusCode.TooManyRequests, status);                // admitted: the three refusals above spent nothing
        using var next = await PostAsync(client);
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, next.StatusCode);          // and now the one-a-minute budget is gone
        Assert.Contains("Nothing was saved", await next.Content.ReadAsStringAsync());
    }
}

/// <summary>Round 2 (security 2, QA 3): the rate key is the client Http:TrustedProxies lets the application see, so the limiter must run AFTER the forwarded-headers middleware.</summary>
[Collection(PorticoCollection.Name)]
public sealed class UploadRateLimitKeyPipelineTests(PorticoFixture fx)
{
    private const string Upload = "/api/public/submissions";

    /// <summary>The peer is 127.0.0.1 (LoopbackPeerFilter); <paramref name="proxy"/> is the one Http:TrustedProxies names; one upload a minute.</summary>
    private PorticoApiFactory Behind(string proxy) => new(fx.AppConnectionString, new Dictionary<string, string>
    {
        ["Http:TrustedProxies:0"] = proxy, [UploadRateLimitMiddleware.Setting] = "1",
    })
    {
        ExtraServices = s => s.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, LoopbackPeerFilter>(),
    };

    private static async Task<System.Net.HttpStatusCode> PostAsync(PorticoApiFactory factory, string forwardedFor)
    {
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, Upload) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_two_forwarded_clients_have_separate_upload_budgets()
    {
        using var factory = Behind("127.0.0.1");

        var a1 = await PostAsync(factory, "203.0.113.50");
        var a2 = await PostAsync(factory, "203.0.113.50");
        var b1 = await PostAsync(factory, "203.0.113.51");

        Assert.NotEqual(System.Net.HttpStatusCode.TooManyRequests, a1);
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, a2);                       // client A has used its one upload
        Assert.NotEqual(System.Net.HttpStatusCode.TooManyRequests, b1);                    // client B has its own: keyed on the proxy, B would share A's
    }

    [Fact]
    public async Task A_peer_that_is_not_a_trusted_proxy_cannot_rotate_its_key_with_a_spoofed_X_Forwarded_For()
    {
        using var factory = Behind("10.1.2.3");                                            // the peer is 127.0.0.1: not trusted

        var first = await PostAsync(factory, "203.0.113.50");
        var rotated = await PostAsync(factory, "203.0.113.51");
        var again = await PostAsync(factory, "203.0.113.50");

        Assert.NotEqual(System.Net.HttpStatusCode.TooManyRequests, first);
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, rotated);                  // still the one client 127.0.0.1: a new address in the header buys nothing
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, again);
    }
}
