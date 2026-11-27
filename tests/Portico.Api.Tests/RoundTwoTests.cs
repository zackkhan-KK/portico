// W1.1c round 2 (security, 27 Nov), same-pass items 7 to 11. Each test names its item.
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Features.Staff;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class RoundTwoTests(PorticoFixture fx)
{
    private static HttpClient ClientFor(PorticoApiFactory host) => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private static string Path(Guid businessId) => $"/api/staff/businesses/{businessId}/claim-invitations";

    // ---- item 7: an auth-group endpoint gives back its portico_auth connection before the result is written ----

    private sealed class GateResult(TaskCompletionSource started, Task gate) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            started.TrySetResult();
            await gate;
            httpContext.Response.StatusCode = 200;
        }
    }

    private sealed class SlowAuthResultModule(TaskCompletionSource started, Task gate) : IEndpointModule
    {
        public void Map(IEndpointRouteBuilder app) =>
            app.MapAuthApiGroup("/api/auth/_probe-slow-result").MapGet("", () => new GateResult(started, gate));
    }

    [Fact]
    public async Task The_portico_auth_connection_is_given_back_before_the_response_is_written()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oneConnection = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString;   // the sign-in string follows it
        using var host = new PorticoApiFactory(oneConnection)
        {
            ExtraServices = services => services.AddSingleton<IEndpointModule>(new SlowAuthResultModule(started, open.Task)),
        };
        var client = ClientFor(host);

        var pending = client.GetAsync("/api/auth/_probe-slow-result");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var free = false;
        try { await using var c = await host.Services.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSource.Key).OpenConnectionAsync(); free = true; } catch (Exception) { /* held */ }
        open.SetResult();
        await pending;

        Assert.True(free, "a slow reader of a sign-in response must not keep a portico_auth connection checked out");
    }

    // ---- item 8: a slot is kept only if the invitation really committed ----

    private sealed class KillsTheConnectionOnceThenSends(PorticoFixture fx, string application, IClaimMailer inner) : IClaimMailer
    {
        private int _calls;

        public async Task SendAsync(ClaimInvitationMessage message, CancellationToken ct)
        {
            await inner.SendAsync(message, ct);
            if (Interlocked.Increment(ref _calls) != 1) return;
            await using var db = await fx.OpenPrivilegedAsync();   // the database goes away between the mail and the commit
            await db.ExecuteAsync("select pg_terminate_backend(pid) from pg_stat_activity where application_name = @application and usename = 'portico_auth' and state = 'idle in transaction'", new { application });
        }
    }

    [Fact]
    public async Task An_invitation_whose_commit_fails_gives_its_throttle_slot_back()
    {
        var application = "w11c-commit-" + Guid.NewGuid().ToString("N")[..10];
        var cs = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { ApplicationName = application }.ConnectionString;
        using var host = new PorticoApiFactory(cs)
        {
            ExtraServices = services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(IClaimMailer)));
                services.AddSingleton<IClaimMailer>(sp => new KillsTheConnectionOnceThenSends(fx, application, new FileOutboxClaimMailer(sp.GetRequiredService<OutboxLocation>())));
            },
        };
        var client = ClientFor(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Commit Fails Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        // The commit failed: nothing was invited. The server answers 500, but the test client may see it as a 500, a broken body copy
        // or a cancelled read (the server aborts the response when the connection under it was killed). Any of those is "the request failed".
        try { Assert.Equal(HttpStatusCode.InternalServerError, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { /* the same failure, seen from the client */ }

        // The slot is released as the failed request unwinds on the server, which may still be running when this client returns: allow
        // it up to 3 s. A slot that was KEPT stays held for the whole ten minute cooldown and answers 429 throughout, so this still fails.
        var status = HttpStatusCode.TooManyRequests;
        for (var attempt = 0; attempt < 20 && status == HttpStatusCode.TooManyRequests; attempt++)
        {
            if (attempt > 0) await Task.Delay(150);
            status = (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.Accepted, status);                                       // so the 10 minute cooldown must NOT be standing
    }

    // ---- item 8: the throttle measures elapsed time with a monotonic clock ----

    [Fact]
    public void A_step_of_the_wall_clock_neither_ends_a_cooldown_nor_the_staff_window_early()
    {
        var clock = new ManualTime(DateTimeOffset.Parse("2026-11-27T10:00:00Z"));
        var throttle = new InvitationThrottle(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Invitations:PerBusinessCooldownSeconds"] = "600", ["Invitations:PerStaffPerHour"] = "1",
        }).Build(), clock);
        var tenant = Guid.NewGuid(); var staff = Guid.NewGuid(); var business = Guid.NewGuid();
        Assert.NotNull(throttle.TryAcquire(tenant, staff, business).Slot);

        clock.JumpWallClock(TimeSpan.FromHours(3));                                   // NTP, an operator, a VM resume: no time has elapsed

        Assert.Null(throttle.TryAcquire(tenant, staff, business).Slot);              // still on cooldown
        Assert.Null(throttle.TryAcquire(tenant, staff, Guid.NewGuid()).Slot);        // and the hourly cap of 1 still holds
    }

    // ---- item 9: once the token row exists the mail is not cancellable ----

    private sealed class RecordsCancellability(IClaimMailer inner) : IClaimMailer
    {
        public bool? CanBeCancelled;

        public Task SendAsync(ClaimInvitationMessage message, CancellationToken ct)
        {
            CanBeCancelled = ct.CanBeCanceled;
            return inner.SendAsync(message, ct);
        }
    }

    [Fact]
    public async Task The_mailer_is_called_with_a_token_that_cannot_be_cancelled()
    {
        RecordsCancellability? mailer = null;
        using var host = new PorticoApiFactory(fx.AppConnectionString)
        {
            ExtraServices = services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(IClaimMailer)));
                services.AddSingleton<IClaimMailer>(sp => mailer = new RecordsCancellability(new FileOutboxClaimMailer(sp.GetRequiredService<OutboxLocation>())));
            },
        };
        var client = ClientFor(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Mail Token Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);

        Assert.NotNull(mailer);
        Assert.False(mailer!.CanBeCancelled, "a client that disconnects between the token row and the mail must not leave a token nobody was told about");
    }

    // ---- item 10: an override may not lift the limit past 1 MiB ----

    [Theory]
    [InlineData("1048577")]
    [InlineData("1073741824")]
    public void A_body_limit_override_above_one_MiB_refuses_to_start(string bytes)
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Http:BodyLimits:/api/big"] = bytes });
        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("Http:BodyLimits", Flatten(ex));
    }

    [Fact]
    public void A_body_limit_override_of_exactly_one_MiB_is_accepted()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Http:BodyLimits:/api/big"] = "1048576" });
        using var _ = host.CreateClient();
    }

    // ---- item 11: the outbox directory must be one this service owns ----

    [Fact]
    public void An_outbox_directory_owned_by_someone_else_refuses_to_start()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;   // ownership by uid; root could chmod anything
        // /usr exists on every Unix this runs on and is owned by root: this service cannot tighten it, so it cannot own it.
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Mail:OutboxPath"] = "/usr" });
        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("Mail:OutboxPath", Flatten(ex));
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) parts.Add(e.Message);
        return string.Join(" | ", parts);
    }
}
