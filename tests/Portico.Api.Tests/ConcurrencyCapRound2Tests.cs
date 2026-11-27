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
    [InlineData("Http:Concurrency:PerClient", "41")]
    [InlineData("Http:Concurrency:Limits:/register", "41")]
    [InlineData("Http:Concurrency:Limits:/api/public/submissions", "41")]
    public void A_limit_above_the_app_pool_refuses_to_start_and_says_how_to_allow_it(string key, string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Make(_ => Task.CompletedTask, (key, value)));

        Assert.Contains("Http:Concurrency:AllowAbovePool", ex.Message);
        Make(_ => Task.CompletedTask, (key, "40"));   // exactly the pool is allowed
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

        Make(_ => Task.CompletedTask, raised, ("Http:Concurrency:PerClient", "100"));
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
    public async Task The_Production_warning_names_the_upload_budget_everyone_behind_the_proxy_would_share()
    {
        var line = Assert.Single((await AdvisoryAsync("Production")).Lines);

        Assert.Contains("upload", line.Message);
        Assert.Contains($"{UploadRateLimitMiddleware.DefaultPerMinute} per minute", line.Message);      // the number everyone would share: 6 a minute by default
        var configured = Assert.Single((await AdvisoryAsync("Production", (UploadRateLimitMiddleware.Setting, "9"))).Lines);
        Assert.Contains("9 per minute", configured.Message);                                           // and the configured one when it is set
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
