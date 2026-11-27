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
    public void Past_the_key_cap_new_keys_share_one_overflow_counter_instead_of_growing_memory()
    {
        using var limiter = new AuthRateLimiter(Config(("PerIpPerMinute", "2"), ("MaxKeys", "3")), new Env("Production"), new Clock());

        Assert.True(limiter.TryAcquireIp("10.0.0.1", out _));
        Assert.True(limiter.TryAcquireIp("10.0.0.2", out _));
        Assert.True(limiter.TryAcquireIp("10.0.0.3", out _));
        Assert.Equal(3, limiter.TrackedKeys);
        // Every further new address lands in the shared overflow bucket (2 per minute), and nothing new is tracked.
        Assert.True(limiter.TryAcquireIp("10.0.0.4", out _));
        Assert.True(limiter.TryAcquireIp("10.0.0.5", out _));
        Assert.False(limiter.TryAcquireIp("10.0.0.6", out _));
        Assert.Equal(4, limiter.TrackedKeys);   // the three + the one overflow key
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

        Assert.True(limiter.TryAcquireEmail(tenant, "Person@Example.TEST", out _));
        Assert.False(limiter.TryAcquireEmail(tenant, "person@example.test", out _));    // same address to the database
        Assert.True(limiter.TryAcquireEmail(tenant, "person@example.test ", out _));    // a trailing space is a different citext value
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

        Assert.True(limiter.TryAcquireEmail(tenantA, "Who@Example.test", out _));
        Assert.True(limiter.TryAcquireEmail(tenantA, "who@example.test", out _));
        Assert.False(limiter.TryAcquireEmail(tenantA, "WHO@EXAMPLE.TEST", out _));
        Assert.True(limiter.TryAcquireEmail(Guid.NewGuid(), "who@example.test", out _));   // another tenant
        Assert.True(limiter.TryAcquireEmail(tenantA, "other@example.test", out _));          // another person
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
