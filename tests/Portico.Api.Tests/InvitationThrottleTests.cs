// Review W1.1c round 1, item 6 (security F4): inviting is a mail-sending, token-retiring action, so it is throttled app-side
// (no migration): one invitation per business per cooldown (default 10 min), and a per-staff hourly cap. The refusal is 429
// retry_later and happens BEFORE token_issue, so it never retires the invitation already out.
using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class InvitationThrottleTests(PorticoFixture fx)
{
    private static string Path(Guid businessId) => $"/api/staff/businesses/{businessId}/claim-invitations";

    private static PorticoApiFactory Host(PorticoFixture fx, string cooldownSeconds = "600", string perStaffPerHour = "1000",
        Action<IServiceCollection>? extraServices = null) =>
        new(fx.AppConnectionString, new Dictionary<string, string>
        {
            ["Invitations:PerBusinessCooldownSeconds"] = cooldownSeconds,
            ["Invitations:PerStaffPerHour"] = perStaffPerHour,
        })
        { ExtraServices = extraServices };

    private static HttpClient Client(PorticoApiFactory factory) =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });

    private async Task<(long Open, long Total, string? OpenHash)> TokensAsync(Guid businessId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var (open, total) = await db.QuerySingleAsync<(long, long)>(
            "select count(*) filter (where consumed_at is null), count(*) from claim_token where business_id = @businessId", new { businessId });
        var hash = await db.ExecuteScalarAsync<string?>("select token_hash from claim_token where business_id = @businessId and consumed_at is null", new { businessId });
        return (open, total, hash);
    }

    private static string TokenFrom(System.Text.Json.JsonElement message)
    {
        var link = message.GetProperty("text").GetString()!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        return System.Web.HttpUtility.ParseQueryString(new Uri(link).Query)["token"]!;
    }

    [Fact]
    public async Task A_second_invitation_inside_the_cooldown_is_429_and_does_not_retire_the_first_link()
    {
        using var host = Host(fx);
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Cooldown Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);
        var firstToken = TokenFrom(Assert.Single(host.Outbox()));
        var before = await TokensAsync(business);

        var second = await BusinessLogin.PostAsync(client, Path(business), null, cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Contains("\"code\":\"retry_later\"", await second.Content.ReadAsStringAsync());
        Assert.True(second.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero && wait <= TimeSpan.FromSeconds(600), "429 carries a Retry-After within the cooldown");
        var after = await TokensAsync(business);
        Assert.Equal((1L, 1L), (after.Open, after.Total));          // nothing was retired and nothing was issued
        Assert.Equal(before.OpenHash, after.OpenHash);
        Assert.Equal(TokenHash.Of(firstToken), after.OpenHash);     // the link already sent still names the live token
        Assert.Single(host.Outbox());                               // and no second message
    }

    [Fact]
    public async Task The_cooldown_is_per_business_and_ends()
    {
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        using var host = Host(fx, cooldownSeconds: "600", extraServices: services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(TimeProvider)));
            services.AddSingleton<TimeProvider>(clock);
        });
        var client = Client(host);
        var a = await fx.SeedBusinessAsync(fx.LakeForestId, "Cooldown A Co", BusinessLogin.NewEmail("a"));
        var b = await fx.SeedBusinessAsync(fx.LakeForestId, "Cooldown B Co", BusinessLogin.NewEmail("b"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(a), null, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(b), null, cookie)).StatusCode);   // another business is not held up
        Assert.Equal(HttpStatusCode.TooManyRequests, (await BusinessLogin.PostAsync(client, Path(a), null, cookie)).StatusCode);

        clock.Advance(TimeSpan.FromSeconds(601));                                                                           // no sleeping: the clock is the test's
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(a), null, cookie)).StatusCode);   // the cooldown ended
        var tokens = await TokensAsync(a);
        Assert.Equal((1L, 2L), (tokens.Open, tokens.Total));       // and re-inviting then retired the old link, as it should
    }

    [Fact]
    public async Task Two_parallel_invitations_for_one_business_give_exactly_one_202_one_429_and_one_token()
    {
        using var host = Host(fx);
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Parallel Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ => (int)(await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode));

        Assert.Equal([202, 429], statuses.Order().ToArray());
        var tokens = await TokensAsync(business);
        Assert.Equal((1L, 1L), (tokens.Open, tokens.Total));
        Assert.Single(host.Outbox());
    }

    [Fact]
    public void The_shipped_defaults_are_ten_minutes_per_business_and_thirty_per_staff_per_hour()
    {
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var throttle = new Portico.Api.Features.Staff.InvitationThrottle(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), clock);   // no configuration at all
        var tenant = Guid.NewGuid(); var staff = Guid.NewGuid(); var business = Guid.NewGuid();

        Assert.True(throttle.TryAcquire(tenant, staff, business).Granted);
        var refused = throttle.TryAcquire(tenant, staff, business);
        Assert.False(refused.Granted);
        Assert.Equal(TimeSpan.FromSeconds(600), refused.RetryAfter);
        for (var i = 0; i < 29; i++) Assert.True(throttle.TryAcquire(tenant, staff, Guid.NewGuid()).Granted, $"invitation {i + 2} of the first 30 is allowed");
        Assert.False(throttle.TryAcquire(tenant, staff, Guid.NewGuid()).Granted);   // the 31st inside the hour is not
    }

    [Fact]
    public async Task A_staff_member_is_capped_per_hour_and_the_cap_is_theirs_alone()
    {
        using var host = Host(fx, cooldownSeconds: "0", perStaffPerHour: "2");
        var client = Client(host);
        var businesses = new List<Guid>();
        for (var i = 0; i < 4; i++) businesses.Add(await fx.SeedBusinessAsync(fx.LakeForestId, $"Cap {i} Co", BusinessLogin.NewEmail($"cap{i}")));
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var admin = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(businesses[0]), null, reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(businesses[1]), null, reviewer)).StatusCode);
        var third = await BusinessLogin.PostAsync(client, Path(businesses[2]), null, reviewer);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Contains("\"code\":\"retry_later\"", await third.Content.ReadAsStringAsync());
        var refused = await TokensAsync(businesses[2]);
        Assert.Equal((0L, 0L), (refused.Open, refused.Total));
        Assert.Equal(2, host.Outbox().Count);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(businesses[3]), null, admin)).StatusCode);   // another person's cap is untouched
    }

    [Fact]
    public async Task A_refused_or_failed_attempt_does_not_use_up_the_cooldown_or_the_cap()
    {
        using var host = Host(fx, perStaffPerHour: "1");
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Refusals Co", BusinessLogin.NewEmail("owner"));
        var noEmail = await fx.SeedBusinessAsync(fx.LakeForestId, "No Address Co", null);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Forbidden, (await BusinessLogin.PostAsync(client, Path(business), null, viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await BusinessLogin.PostAsync(client, Path(Guid.NewGuid()), null, reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await BusinessLogin.PostAsync(client, Path(noEmail), null, reviewer)).StatusCode);

        // A cap of one, three refusals behind us: the one real invitation still goes out, and the business was not put on cooldown.
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, reviewer)).StatusCode);
    }

    [Fact]
    public async Task A_mailer_that_fails_does_not_use_up_the_cooldown()
    {
        using var host = Host(fx, extraServices: services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(Portico.Api.Infrastructure.Mail.IClaimMailer)));
            services.AddSingleton<Portico.Api.Infrastructure.Mail.IClaimMailer, FailOnceMailer>();
        });
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Mail Down Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.InternalServerError, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);   // retry at once: nothing was sent, so no cooldown
    }

    private sealed class FailOnceMailer : Portico.Api.Infrastructure.Mail.IClaimMailer
    {
        private int _calls;
        public Task SendAsync(Portico.Api.Infrastructure.Mail.ClaimInvitationMessage message, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) == 1 ? throw new IOException("mail is down") : Task.CompletedTask;
    }
}
