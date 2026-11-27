// The sign-in rate limiter: per IP and per email, configurable, and impossible to leave off in production.
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class AuthRateLimiterUnitTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => "RateLimit:Auth:" + v.Key, v => (string?)v.Value)).Build();

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public void Turning_the_limiter_off_outside_development_and_testing_refuses_to_start_even_with_the_opt_in_flag(string environment)
    {
        foreach (var config in new[] { Config(("Enabled", "false")), Config(("Enabled", "false"), ("AllowDisable", "true")) })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => new AuthRateLimiter(config, new Env(environment), TimeProvider.System));
            Assert.Contains("AllowDisable", ex.Message);
        }
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void The_environment_name_alone_does_not_turn_the_limiter_off(string environment)
    {
        // Enabled=false without the explicit opt-in is refused even where the environment would allow it.
        Assert.Throws<InvalidOperationException>(() => new AuthRateLimiter(Config(("Enabled", "false")), new Env(environment), TimeProvider.System));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void The_off_switch_needs_both_the_flag_and_a_development_or_testing_environment(string environment)
    {
        using var limiter = new AuthRateLimiter(Config(("Enabled", "false"), ("AllowDisable", "true")), new Env(environment), TimeProvider.System);
        Assert.False(limiter.Enabled);
        for (var i = 0; i < 1000; i++) Assert.True(limiter.TryAcquireIp("1.2.3.4", out _));
    }

    [Fact]
    public void Past_the_key_cap_new_keys_share_overflow_shards_instead_of_growing_memory()
    {
        using var limiter = new AuthRateLimiter(Config(("PerIpPerMinute", "2"), ("MaxKeys", "3")), new Env("Production"), new Clock());

        Assert.True(limiter.TryAcquireIp("10.0.0.1", out _));
        Assert.True(limiter.TryAcquireIp("10.0.0.2", out _));
        Assert.True(limiter.TryAcquireIp("10.0.0.3", out _));
        Assert.Equal(3, limiter.TrackedKeys);
        // Every further new address lands in one of 64 overflow shards (2 per minute each): a flood is still
        // bounded, and memory is bounded by the shard count, not by the number of addresses.
        for (var i = 4; i < 300; i++) limiter.TryAcquireIp($"10.0.1.{i % 250}.{i}", out _);
        Assert.InRange(limiter.TrackedKeys, 4, 3 + 64);
        Assert.False(Enumerable.Range(0, 200).All(i => limiter.TryAcquireIp($"10.9.0.{i}", out _)), "an overflow shard still enforces its limit");
        // A key that was tracked before the cap keeps its OWN counter: one used, one left, then the limit.
        Assert.True(limiter.TryAcquireIp("10.0.0.1", out _));
        Assert.False(limiter.TryAcquireIp("10.0.0.1", out _));
    }

    [Fact]
    public void Purge_drops_ended_windows_and_runs_off_the_request_path()
    {
        var clock = new Clock();
        using var limiter = new AuthRateLimiter(Config(), new Env("Production"), clock);
        for (var i = 0; i < 50; i++) limiter.TryAcquireIp($"10.1.0.{i}", out _);
        Assert.Equal(50, limiter.TrackedKeys);

        limiter.Purge();
        Assert.Equal(50, limiter.TrackedKeys);        // windows still open
        clock.Now += TimeSpan.FromSeconds(61);
        limiter.Purge();
        Assert.Equal(0, limiter.TrackedKeys);
    }

    [Fact]
    public void Emails_are_keyed_like_citext_lowercased_and_not_trimmed()
    {
        using var limiter = new AuthRateLimiter(Config(("PerEmailPerMinute", "1")), new Env("Production"), new Clock());
        var tenant = Guid.NewGuid();

        limiter.RecordEmailFailure(tenant, "Person@Example.TEST");
        Assert.True(limiter.IsEmailThrottled(tenant, "person@example.test", out _));     // same address to the database
        Assert.False(limiter.IsEmailThrottled(tenant, "person@example.test ", out _));   // a trailing space is a different citext value
    }

    [Fact]
    public void The_email_limit_counts_failures_only_so_checking_and_succeeding_never_use_it_up()
    {
        using var limiter = new AuthRateLimiter(Config(("PerEmailPerMinute", "3")), new Env("Production"), new Clock());
        var tenant = Guid.NewGuid();

        for (var i = 0; i < 1000; i++) Assert.False(limiter.IsEmailThrottled(tenant, "owner@example.test", out _));   // checks count nothing
        limiter.RecordEmailFailure(tenant, "owner@example.test");
        limiter.RecordEmailFailure(tenant, "owner@example.test");
        Assert.False(limiter.IsEmailThrottled(tenant, "owner@example.test", out _));   // two failures: still open
        limiter.RecordEmailFailure(tenant, "owner@example.test");
        Assert.True(limiter.IsEmailThrottled(tenant, "owner@example.test", out var retry));
        Assert.InRange(retry, 1, 60);
    }

    [Fact]
    public void Checking_an_email_creates_no_key_only_recording_a_failure_does()
    {
        using var limiter = new AuthRateLimiter(Config(("PerEmailPerMinute", "3")), new Env("Production"), new Clock());
        var tenant = Guid.NewGuid();

        // A flood of sign-in attempts for addresses that never fail (or never exist) must not grow the table.
        for (var i = 0; i < 1000; i++) Assert.False(limiter.IsEmailThrottled(tenant, $"nobody-{i}@example.test", out _));
        Assert.Equal(0, limiter.TrackedKeys);

        limiter.RecordEmailFailure(tenant, "one@example.test");
        Assert.Equal(1, limiter.TrackedKeys);
    }

    [Fact]
    public void An_IPv6_client_is_keyed_by_its_slash_64_and_an_IPv4_mapped_address_by_its_IPv4()
    {
        using var limiter = new AuthRateLimiter(Config(("PerIpPerMinute", "2")), new Env("Production"), new Clock());

        Assert.True(limiter.TryAcquireIp("2001:db8:1:2::1", out _));
        Assert.True(limiter.TryAcquireIp("2001:db8:1:2:ffff:ffff:ffff:ffff", out _));   // same /64: the same budget
        Assert.False(limiter.TryAcquireIp("2001:db8:1:2:1234::9", out _));
        Assert.True(limiter.TryAcquireIp("2001:db8:1:3::1", out _));                    // another /64

        Assert.True(limiter.TryAcquireIp("1.2.3.4", out _));
        Assert.True(limiter.TryAcquireIp("::ffff:1.2.3.4", out _));                     // the same client, mapped
        Assert.False(limiter.TryAcquireIp("1.2.3.4", out _));
        Assert.Equal("2001:db8:1:2::/64", AuthRateLimiter.NormalizeIp("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));
    }

    [Fact]
    public void Past_the_key_cap_the_overflow_is_sharded_so_one_flood_does_not_lock_every_new_client_out()
    {
        using var limiter = new AuthRateLimiter(Config(("PerIpPerMinute", "1"), ("MaxKeys", "1")), new Env("Production"), new Clock());
        Assert.True(limiter.TryAcquireIp("9.9.9.9", out _));      // takes the only real key

        Assert.True(limiter.TryAcquireIp("10.0.0.1", out _));     // the flooder spends the budget of ITS overflow shard
        for (var i = 0; i < 50; i++) limiter.TryAcquireIp("10.0.0.1", out _);

        // One global overflow bucket would allow nobody (or exactly one) of these strangers. Sharded, most get their own.
        var allowed = Enumerable.Range(1, 64).Count(i => limiter.TryAcquireIp($"172.16.0.{i}", out _));
        Assert.InRange(allowed, 20, 64);
        Assert.True(limiter.TrackedKeys <= 1 + 64, $"memory stays bounded: {limiter.TrackedKeys} keys");
    }

    [Theory]
    [InlineData("Production", "PerIpPerMinute", "601", true)]
    [InlineData("Production", "PerEmailPerMinute", "101", true)]
    [InlineData("Staging", "PerIpPerMinute", "100000", true)]
    [InlineData("Production", "PerIpPerMinute", "600", false)]
    [InlineData("Production", "PerEmailPerMinute", "100", false)]
    [InlineData("Development", "PerIpPerMinute", "100000", false)]
    [InlineData("Testing", "PerEmailPerMinute", "1000", false)]
    public void The_limits_are_capped_outside_development_and_testing(string environment, string key, string value, bool refused)
    {
        Action build = () => new AuthRateLimiter(Config((key, value)), new Env(environment), TimeProvider.System).Dispose();
        if (refused) Assert.Contains("no limit", Assert.Throws<InvalidOperationException>(build).Message);
        else build();
    }

    [Fact]
    public void It_is_on_by_default_in_every_environment()
    {
        foreach (var environment in new[] { "Production", "Development", "Testing" })
            Assert.True(new AuthRateLimiter(Config(), new Env(environment), TimeProvider.System).Enabled);
    }

    [Fact]
    public void A_fixed_window_per_key_with_a_retry_after_and_a_fresh_window_after_a_minute()
    {
        var clock = new Clock();
        var limiter = new AuthRateLimiter(Config(("PerIpPerMinute", "3")), new Env("Production"), clock);

        for (var i = 0; i < 3; i++) Assert.True(limiter.TryAcquireIp("1.1.1.1", out _));
        Assert.False(limiter.TryAcquireIp("1.1.1.1", out var retry));
        Assert.InRange(retry, 1, 60);
        Assert.True(limiter.TryAcquireIp("2.2.2.2", out _));      // another address is unaffected

        clock.Now += TimeSpan.FromSeconds(61);
        Assert.True(limiter.TryAcquireIp("1.1.1.1", out _));
    }

    [Fact]
    public void The_email_limit_is_per_tenant_and_case_insensitive()
    {
        var limiter = new AuthRateLimiter(Config(("PerEmailPerMinute", "2")), new Env("Production"), new Clock());
        var tenantA = Guid.NewGuid();

        limiter.RecordEmailFailure(tenantA, "Who@Example.test");
        limiter.RecordEmailFailure(tenantA, "who@example.test");
        Assert.True(limiter.IsEmailThrottled(tenantA, "WHO@EXAMPLE.TEST", out _));
        Assert.False(limiter.IsEmailThrottled(Guid.NewGuid(), "who@example.test", out _));   // another tenant
        Assert.False(limiter.IsEmailThrottled(tenantA, "other@example.test", out _));          // another person
    }

    [Fact]
    public void Limits_below_one_are_refused()
    {
        Assert.Throws<InvalidOperationException>(() => new AuthRateLimiter(Config(("PerIpPerMinute", "0")), new Env("Production"), TimeProvider.System));
    }
}

[Collection(PorticoCollection.Name)]
public sealed class AuthRateLimiterHttpTests(PorticoFixture fx)
{
    private static readonly Dictionary<string, string> On = new()
    {
        ["RateLimit:Auth:Enabled"] = "true",
        ["RateLimit:Auth:PerIpPerMinute"] = "4",
        ["RateLimit:Auth:PerEmailPerMinute"] = "2",
    };

    private HttpClient Client(PorticoApiFactory factory) => factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    [Fact]
    public async Task The_fifth_request_from_one_address_is_a_429_with_retry_after_and_the_error_shape()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString, On);
        var client = Client(factory);
        client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "198.51.100.21");   // ONE address: the test host gives a request with no header a fresh one of its own

        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.PostAsync(client, "/api/auth/business/logout", null)).StatusCode);
        var limited = await BusinessLogin.PostAsync(client, "/api/auth/business/logout", null);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.TryGetValues("Retry-After", out var retry) && int.Parse(retry.Single()) >= 1);
        Assert.Equal("rate_limited", await BusinessLogin.ErrorCodeAsync(limited));
        // It is the middleware, before any database work: a staff endpoint outside /api/auth is untouched.
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/me", null)).StatusCode);
    }

    [Fact]
    public async Task One_addresss_bad_attempts_never_refuse_the_owners_correct_password_from_another_until_the_database_lockout_applies()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["RateLimit:Auth:Enabled"] = "true" });
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("victim"));
        var attacker = Client(factory);
        attacker.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "198.51.100.7");
        var owner = Client(factory);
        owner.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "203.0.113.9");

        for (var i = 0; i < 9; i++)   // fewer than the ten the database lockout needs
            Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.LoginAsync(attacker, account.Email, $"guess {i}")).Response.StatusCode);

        // The per-email limiter counts FAILURES, and nine is far below it: the owner's correct password gets in.
        var (response, cookie) = await BusinessLogin.LoginAsync(owner, account.Email, PorticoFixture.BusinessPassword);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.NotNull(cookie);
    }

    [Fact]
    public async Task Successful_sign_ins_are_never_throttled_by_the_per_email_limit_only_failures_are()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string>
        {
            ["RateLimit:Auth:Enabled"] = "true", ["RateLimit:Auth:PerEmailPerMinute"] = "3", ["RateLimit:Auth:PerIpPerMinute"] = "1000",
        });
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("steady"));
        var client = Client(factory);

        for (var i = 0; i < 5; i++)   // five successes against a limit of three
            Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword)).Response.StatusCode);

        for (var i = 0; i < 3; i++)   // three FAILURES use the budget up ...
            Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.LoginAsync(client, account.Email, "wrong")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await BusinessLogin.LoginAsync(client, account.Email, "wrong")).Response.StatusCode);
    }

    [Fact]
    public async Task One_email_is_limited_without_limiting_another_and_the_429_is_not_an_account_oracle()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string>(On) { ["RateLimit:Auth:PerIpPerMinute"] = "1000" });
        var client = Client(factory);
        var known = fx.LakeViewer.Email;
        var unknown = $"nobody-{Guid.NewGuid():N}@lakeforest.test";

        async Task<HttpStatusCode> Try(string email) => (await BusinessLogin.LoginAsync(client, email, "wrong password")).Response.StatusCode;

        Assert.Equal(HttpStatusCode.Unauthorized, await Try(unknown));
        Assert.Equal(HttpStatusCode.Unauthorized, await Try(unknown));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Try(unknown));
        Assert.Equal(HttpStatusCode.Unauthorized, await Try(known));
        Assert.Equal(HttpStatusCode.Unauthorized, await Try(known));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Try(known));   // same answer whether or not the address exists
    }
}
