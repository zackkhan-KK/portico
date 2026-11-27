// W1.1e round 2 (docs/reviews/integration-plan.md step 3): what the per-client cap needs before W2's public routes land on it.
//   - /register is a FIXED 4 per client, and the upload POST prefix 2, whatever PerClient is;
//   - a GLOBAL in-flight ceiling on uploads (16), shed with 503 (it is not the client's doing);
//   - a limit above the app pool refuses to start unless Http:Concurrency:AllowAbovePool=true;
//   - configured Prefixes only ADD to the defaults (nothing can un-cap /api or /register);
//   - a path with doubled slashes is the same path (//api/x is /api/x);
//   - the trusted-proxy CIDR guard: transition mechanisms, and public ranges broader than /16 (IPv4) or /48 (IPv6);
//   - a Production warning when Http:TrustedProxies is empty;
//   - the IPv6-loopback precondition's ledgered opt-out.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ConcurrencyCapRound2Tests
{
    // A refused request must come back at once; without a bound a missing refusal would wait on a held endpoint and hang instead of failing.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(3);

    private static IConfiguration Cfg(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    private static ConcurrencyCapMiddleware Make(RequestDelegate next, params (string Key, string Value)[] settings) => new(next, Cfg(settings));

    private static DefaultHttpContext Request(string ip, string path)
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        ctx.Request.Path = path;
        ctx.Request.Method = "POST";
        ctx.Request.Protocol = "HTTP/1.1";
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private static async Task<string> BodyAsync(DefaultHttpContext ctx)
    {
        ctx.Response.Body.Position = 0;
        return await new StreamReader(ctx.Response.Body).ReadToEndAsync();
    }

    // ---- the budgets ----

    [Theory]
    [InlineData(null)]
    [InlineData("2")]
    [InlineData("9")]
    public void Register_is_a_fixed_4_per_client_whatever_PerClient_is(string? perClient)
    {
        var cap = perClient is null ? Make(_ => Task.CompletedTask) : Make(_ => Task.CompletedTask, ("Http:Concurrency:PerClient", perClient));

        Assert.Equal(4, cap.LimitFor("/register/business"));
    }

    [Fact]
    public void The_upload_prefix_defaults_to_2_and_Limits_can_change_it()
    {
        Assert.Equal(2, Make(_ => Task.CompletedTask).LimitFor("/api/public/submissions"));
        Assert.Equal(10, Make(_ => Task.CompletedTask).LimitFor("/api/public/forms/x"));   // the rest of /api keeps its quarter of the pool
        Assert.Equal(3, Make(_ => Task.CompletedTask, ("Http:Concurrency:Limits:/api/public/submissions", "3")).LimitFor("/api/public/submissions"));
        Assert.Equal(6, Make(_ => Task.CompletedTask, ("Http:Concurrency:Limits:/register", "6")).LimitFor("/register/x"));
    }

    [Fact]
    public void A_limit_may_name_any_path_under_a_capped_prefix_and_a_path_outside_them_is_refused()
    {
        Assert.Equal(3, Make(_ => Task.CompletedTask, ("Http:Concurrency:Limits:/api/staff/exports", "3")).LimitFor("/api/staff/exports/1"));
        var ex = Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, ("Http:Concurrency:Limits:/elsewhere", "3")));
        Assert.Contains("Http:Concurrency:Limits", ex.Message);
    }

    [Fact]
    public void Configured_prefixes_only_ADD_to_the_defaults_so_nothing_can_uncap_api_or_register()
    {
        var cap = Make(_ => Task.CompletedTask, ("Http:Concurrency:Prefixes:0", "/extra"));

        Assert.NotNull(cap.LimitFor("/extra/x"));       // added
        Assert.NotNull(cap.LimitFor("/api/staff/me"));  // still capped: the defaults cannot be replaced
        Assert.NotNull(cap.LimitFor("/register/x"));
        Assert.Null(cap.LimitFor("/assets/site.css"));
    }

    // ---- limits above the app pool ----

    [Theory]
    [InlineData("Http:Concurrency:PerClient", "40")]
    [InlineData("Http:Concurrency:PerClient", "41")]
    [InlineData("Http:Concurrency:Limits:/register", "40")]
    [InlineData("Http:Concurrency:Limits:/register", "41")]
    [InlineData("Http:Concurrency:Limits:/api/public/submissions", "40")]
    [InlineData("Http:Concurrency:Limits:/api/public/submissions", "41")]
    [InlineData("Http:Concurrency:GlobalLimits:/api/public/submissions", "40")]
    [InlineData("Http:Concurrency:GlobalLimits:/api/public/submissions", "1000000")]
    public void A_limit_AT_or_above_the_app_pool_refuses_to_start_and_says_how_to_allow_it(string key, string value)
    {
        // A limit equal to the pool lets ONE client hold every connection, which is what the ceiling exists to prevent: the pool itself is the first value refused.
        var ex = Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, (key, value)));

        Assert.Contains("Http:Concurrency:AllowAbovePool", ex.Message);
        Make(_ => Task.CompletedTask, (key, "39"));   // one below the pool is allowed
    }

    [Fact]
    public void AllowAbovePool_lifts_the_check_for_the_global_limits_too()
    {
        var cap = Make(_ => Task.CompletedTask, ("Http:Concurrency:GlobalLimits:/api/public/submissions", "1000000"), ("Http:Concurrency:AllowAbovePool", "true"));

        Assert.Equal(1000000, cap.GlobalLimitFor("/api/public/submissions"));
    }

    [Fact]
    public void A_global_limit_must_name_a_path_under_a_capped_prefix()
    {
        Make(_ => Task.CompletedTask, ("Http:Concurrency:GlobalLimits:/api/public/forms", "3"));   // under /api: allowed
        var ex = Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, ("Http:Concurrency:GlobalLimits:/elsewhere", "3")));

        Assert.Contains("Http:Concurrency:GlobalLimits", ex.Message);
        Assert.Contains("capped prefix", ex.Message);
    }

    [Fact]
    public void AllowAbovePool_lets_a_deliberate_deployment_go_above_it()
    {
        var cap = Make(_ => Task.CompletedTask, ("Http:Concurrency:PerClient", "500"), ("Http:Concurrency:AllowAbovePool", "true"));

        Assert.Equal(500, cap.LimitFor("/api/x"));
    }

    [Fact]
    public void The_pool_is_the_one_the_connection_string_says_so_a_raised_pool_raises_the_ceiling()
    {
        var raised = ("ConnectionStrings:App", "Host=db;Database=portico;Username=portico_app;Password=x;Maximum Pool Size=100");

        Make(_ => Task.CompletedTask, raised, ("Http:Concurrency:PerClient", "99"));
        Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, raised, ("Http:Concurrency:PerClient", "100")));
        Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, raised, ("Http:Concurrency:PerClient", "101")));
    }

    // ---- the global ceiling on uploads ----

    [Fact]
    public void The_global_upload_ceiling_defaults_to_16_and_covers_only_the_upload_prefix()
    {
        var cap = Make(_ => Task.CompletedTask);

        Assert.Equal(16, cap.GlobalLimitFor("/api/public/submissions"));
        Assert.Null(cap.GlobalLimitFor("/api/staff/me"));
        Assert.Null(cap.GlobalLimitFor("/register/x"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("lots")]
    public void A_global_limit_that_is_not_a_positive_number_refuses_to_start(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, ("Http:Concurrency:GlobalLimits:/api/public/submissions", value)));
        Assert.Contains("Http:Concurrency:GlobalLimits", ex.Message);
    }

    [Fact]
    public async Task When_the_global_upload_ceiling_is_full_the_next_upload_is_shed_with_503_and_the_client_keeps_its_own_budget()
    {
        var gate = new TaskCompletionSource();
        var reached = 0;
        var cap = Make(async ctx => { if (ctx.Request.Path.StartsWithSegments("/api/public/submissions")) { Interlocked.Increment(ref reached); await gate.Task; } },
                       ("Http:Concurrency:GlobalLimits:/api/public/submissions", "3"));
        var held = Enumerable.Range(1, 3).Select(i => cap.InvokeAsync(Request($"203.0.113.{i}", "/api/public/submissions"))).ToArray();   // three DIFFERENT clients
        while (Volatile.Read(ref reached) < 3) await Task.Delay(5);

        var shed = Request("203.0.113.9", "/api/public/submissions");
        await cap.InvokeAsync(shed).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, shed.Response.StatusCode);   // not 429: the client did nothing wrong, the service is full
        Assert.True(shed.Response.Headers.ContainsKey("Retry-After"));
        Assert.Contains("temporarily_unavailable", await BodyAsync(shed));
        Assert.Equal(3, Volatile.Read(ref reached));                                       // it never reached the endpoint

        var other = Request("203.0.113.9", "/api/staff/me");                              // the shed request took no slot from its client
        await cap.InvokeAsync(other).WaitAsync(Bound);
        Assert.NotEqual(StatusCodes.Status429TooManyRequests, other.Response.StatusCode);
        Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, other.Response.StatusCode);   // and uploads are the only thing the ceiling covers

        gate.SetResult();
        await Task.WhenAll(held).WaitAsync(Bound);
        var after = Request("203.0.113.9", "/api/public/submissions");
        await cap.InvokeAsync(after).WaitAsync(Bound);
        Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, after.Response.StatusCode);   // the ceiling came back when the uploads finished
    }

    [Fact]
    public async Task A_shed_request_takes_no_client_slot()
    {
        // The upload limit is 1 per client and the global ceiling 1. Client A fills the ceiling; client B is shed once; A finishes; B must now be ADMITTED.
        // If the shed request had taken a slot of B's (an increment made before the shed check), B would be at its own limit of 1 and get a 429 here.
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task,
                       ("Http:Concurrency:Limits:/api/public/submissions", "1"), ("Http:Concurrency:GlobalLimits:/api/public/submissions", "1"));
        var a = cap.InvokeAsync(Request("203.0.113.1", "/api/public/submissions"));
        await Task.Delay(30);

        var shed = Request("203.0.113.2", "/api/public/submissions");
        await cap.InvokeAsync(shed).WaitAsync(Bound);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, shed.Response.StatusCode);   // the ceiling is full: B is shed
        gate.SetResult();
        await a.WaitAsync(Bound);

        var again = Request("203.0.113.2", "/api/public/submissions");
        await cap.InvokeAsync(again).WaitAsync(Bound);
        Assert.NotEqual(StatusCodes.Status429TooManyRequests, again.Response.StatusCode);   // B's budget is whole: the shed took nothing
        Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, again.Response.StatusCode);
    }

    [Fact]
    public async Task The_per_client_check_runs_first_so_a_client_over_both_limits_is_told_429()
    {
        // The client's own budget (1) AND the global ceiling (1) are both full, by the same client: the answer is the CLIENT's, a 429, not the service's 503.
        var gate = new TaskCompletionSource();
        var cap = Make(async _ => await gate.Task,
                       ("Http:Concurrency:Limits:/api/public/submissions", "1"), ("Http:Concurrency:GlobalLimits:/api/public/submissions", "1"));
        var held = cap.InvokeAsync(Request("203.0.113.1", "/api/public/submissions"));
        await Task.Delay(30);

        var second = Request("203.0.113.1", "/api/public/submissions");
        await cap.InvokeAsync(second).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, second.Response.StatusCode);
        gate.SetResult();
        await held.WaitAsync(Bound);
    }

    [Fact]
    public async Task A_client_over_its_OWN_upload_budget_gets_429_not_503_even_while_the_global_ceiling_has_room()
    {
        var gate = new TaskCompletionSource();
        var cap = Make(async ctx => await gate.Task);
        var held = new[] { cap.InvokeAsync(Request("203.0.113.7", "/api/public/submissions")), cap.InvokeAsync(Request("203.0.113.7", "/api/public/submissions")) };
        await Task.Delay(30);

        var third = Request("203.0.113.7", "/api/public/submissions");
        await cap.InvokeAsync(third).WaitAsync(Bound);

        Assert.Equal(StatusCodes.Status429TooManyRequests, third.Response.StatusCode);   // the per-client check comes first
        gate.SetResult();
        await Task.WhenAll(held).WaitAsync(Bound);
    }

    [Fact]
    public async Task The_global_ceiling_is_given_back_when_an_upload_throws()
    {
        var calls = 0;
        var cap = Make(_ => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("boom") : Task.CompletedTask,
                       ("Http:Concurrency:GlobalLimits:/api/public/submissions", "1"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => cap.InvokeAsync(Request("203.0.113.7", "/api/public/submissions")));
        var next = Request("203.0.113.8", "/api/public/submissions");
        await cap.InvokeAsync(next).WaitAsync(Bound);

        Assert.NotEqual(StatusCodes.Status503ServiceUnavailable, next.Response.StatusCode);
    }

    // ---- doubled slashes ----

    [Theory]
    [InlineData("//api/x")]
    [InlineData("///register/y")]
    [InlineData("/api//x")]
    [InlineData("//API/x")]
    public void A_path_with_doubled_slashes_is_the_same_path_for_the_cap(string path)
    {
        Assert.NotNull(Make(_ => Task.CompletedTask).LimitFor(path));
    }

    [Fact]
    public void Doubled_slashes_do_not_make_a_different_prefix_match()
    {
        var cap = Make(_ => Task.CompletedTask);

        Assert.Null(cap.LimitFor("//apiary/x"));   // still a segment boundary
        Assert.Equal(2, cap.LimitFor("//api//public//submissions"));
    }

    // ---- the Production warning ----

    private sealed class Capture : ILogger<TrustedProxiesAdvisory>
    {
        public readonly List<(LogLevel Level, string Message)> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static async Task<Capture> AdvisoryAsync(string environment, params (string Key, string Value)[] settings)
    {
        var log = new Capture();
        await new TrustedProxiesAdvisory(Cfg(settings), new Env(environment), log).StartAsync(CancellationToken.None);
        return log;
    }

    [Fact]
    public async Task Production_with_no_trusted_proxies_warns_that_every_client_behind_a_load_balancer_shares_one_budget()
    {
        var log = await AdvisoryAsync("Production");

        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("Http:TrustedProxies", line.Message);
    }

    [Fact]
    public async Task No_warning_when_proxies_are_configured_or_outside_production()
    {
        Assert.Empty((await AdvisoryAsync("Production", ("Http:TrustedProxies:0", "10.1.2.3"))).Lines);
        Assert.Empty((await AdvisoryAsync("Development")).Lines);
        Assert.Empty((await AdvisoryAsync("Testing")).Lines);
    }

    // ---- the CIDR guard: transition mechanisms and broad public ranges ----

    private static void Forwarded(params (string Key, string Value)[] settings)
    {
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UsePorticoForwardedHeaders(Cfg(settings));
    }

    [Theory]
    [InlineData("2001::/32")]                // Teredo
    [InlineData("2002::/16")]                // 6to4
    [InlineData("64:ff9b::/96")]             // NAT64
    [InlineData("64:ff9b:1::/48")]           // local-use NAT64
    [InlineData("2002:c000:200::/40")]       // inside 6to4
    [InlineData("2001::1")]                  // one address inside Teredo
    [InlineData("2002:c000:204::1")]         // one address inside 6to4
    [InlineData("64:ff9b::c000:204")]        // one address inside NAT64
    [InlineData("2000::/12")]                // contains all four
    [InlineData("::ffff:0:0:0/96")]          // SIIT (RFC 7915): IPv4 addresses translated into IPv6
    [InlineData("::ffff:0:8.8.8.8")]         // one address inside the SIIT range
    public void The_transition_mechanism_ranges_are_refused_in_any_form(string range)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", range)));
        Assert.Contains("Http:TrustedProxies", ex.Message);
    }

    [Theory]
    [InlineData("8.0.0.0/8")]                // public, broader than /16
    [InlineData("11.0.0.0/8")]
    [InlineData("100.0.0.0/8")]              // contains CGNAT but is mostly public
    [InlineData("10.0.0.0/7")]               // contains private AND public space
    [InlineData("2a00::/32")]                // public IPv6, broader than /48
    [InlineData("2a00:1450::/47")]
    public void A_public_range_broader_than_slash_16_or_slash_48_is_refused(string range)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", range)));
        Assert.Contains("Http:TrustedProxies", ex.Message);
    }

    [Theory]
    [InlineData("::ffff:0:0:0/96")]
    [InlineData("::ffff:0:8.8.8.8")]
    public void SIIT_is_named_in_the_refusal_so_an_operator_knows_why(string range)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", range)));

        Assert.Contains("SIIT", ex.Message);
    }

    [Theory]
    [InlineData("0::/8")]                    // the whole of the reserved first IPv6 octet: only ::1 may be named out of it
    [InlineData("::/96")]                    // IPv4-compatible (deprecated) space
    [InlineData("::8.8.8.8/128")]            // one IPv4-compatible address
    [InlineData("::8.8.8.8")]
    [InlineData("::/128")]                   // the unspecified address
    [InlineData("::2")]                      // anything else in ::/8 except ::1
    public void Everything_in_the_reserved_first_octet_except_loopback_is_refused(string range)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", range)));
        Assert.Contains("Http:TrustedProxies", ex.Message);
    }

    [Theory]
    [InlineData("fe80::1%eth0")]
    [InlineData("fe80::1%1")]
    [InlineData("fe80::/10%eth0")]
    [InlineData("10.0.0.1%eth0")]
    public void An_entry_with_a_zone_id_is_refused_because_it_names_an_interface_and_not_a_network(string entry)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Forwarded(("Http:TrustedProxies:0", entry)));
        Assert.Contains("Http:TrustedProxies", ex.Message);
        Assert.Contains("zone", ex.Message);
    }

    [Theory]
    [InlineData("10.0.0.0/8")]               // private space may be as broad as the private range itself
    [InlineData("172.16.0.0/12")]
    [InlineData("192.168.0.0/16")]
    [InlineData("100.64.0.0/10")]            // carrier-grade NAT
    [InlineData("127.0.0.0/8")]              // loopback
    [InlineData("169.254.0.0/16")]           // link-local
    [InlineData("fc00::/7")]                 // unique local
    [InlineData("fe80::/10")]                // link-local
    [InlineData("::1")]
    [InlineData("8.8.0.0/16")]               // a public range no broader than /16
    [InlineData("2a00:1450::/48")]           // a public IPv6 range no broader than /48
    [InlineData("2001:db8::/48")]
    [InlineData("203.0.113.7")]
    public void Private_loopback_and_narrow_public_ranges_are_accepted(string range) => Forwarded(("Http:TrustedProxies:0", range));

    // ---- the IPv6 precondition's ledgered opt-out ----

    [Fact]
    public void Without_IPv6_and_without_the_opt_out_the_precondition_fails_loudly()
    {
        var ex = Assert.ThrowsAny<Exception>(() => Ipv6Precondition.CanProceed(false, "SomeTest", optOut: null, ledgerPath: null));

        Assert.Contains("PRECONDITION", ex.Message);
        Assert.Contains(Ipv6Precondition.OptOutVariable, ex.Message);   // it says how to opt out
    }

    [Fact]
    public void With_IPv6_the_precondition_passes_and_writes_nothing()
    {
        var ledger = Path.Combine(Path.GetTempPath(), "portico-ledger-" + Guid.NewGuid().ToString("N") + ".txt");

        Assert.True(Ipv6Precondition.CanProceed(true, "SomeTest", optOut: "1", ledgerPath: ledger));
        Assert.False(File.Exists(ledger));
    }

    [Fact]
    public void The_opt_out_skips_the_test_and_writes_a_ledger_line_naming_the_test_and_why()
    {
        var ledger = Path.Combine(Path.GetTempPath(), "portico-ledger-" + Guid.NewGuid().ToString("N") + ".txt");

        var proceed = Ipv6Precondition.CanProceed(false, "SomeTest", optOut: "1", ledgerPath: ledger);

        Assert.False(proceed);
        var text = File.ReadAllText(ledger);
        Assert.Contains("SomeTest", text);
        Assert.Contains(Ipv6Precondition.OptOutVariable, text);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("yes")]
    public void Only_the_value_1_opts_out(string value)
    {
        Assert.ThrowsAny<Exception>(() => Ipv6Precondition.CanProceed(false, "SomeTest", optOut: value, ledgerPath: null));
    }
}
