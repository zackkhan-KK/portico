// W1.1c round 1 follow-ups from the QA and security approvals (27 Nov). Each test pins one of them; see the item named in its comment.
using System.Net;
using System.Net.Http.Headers;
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
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class RoundOneFollowUpTests(PorticoFixture fx)
{
    private static HttpClient ClientFor(PorticoApiFactory host) => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private static HttpContent Bytes(int n) => new ByteArrayContent(new byte[n]) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

    // ---- security 1 and 7: the body limit is 64 KB, it does not depend on the method, and larger routes are an explicit list ----

    [Fact]
    public async Task A_body_of_64_KB_passes_the_guard_and_one_byte_more_is_413_on_any_api_route()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = ClientFor(host);

        // /api/anything is not a route: 404 means the guard let the body through, 413 means it stopped it.
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/anything", Bytes(64 * 1024))).StatusCode);
        var over = await client.PostAsync("/api/anything", Bytes(64 * 1024 + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);
        Assert.Contains("\"code\":\"payload_too_large\"", await over.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("DELETE")]
    [InlineData("GET")]
    [InlineData("PUT")]
    public async Task The_guard_keys_on_the_body_not_the_method(string method)
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = ClientFor(host);

        using var request = new HttpRequestMessage(new HttpMethod(method), "/api/anything") { Content = Bytes(64 * 1024 + 1) };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task A_route_prefix_on_the_override_list_may_take_a_larger_body_and_nothing_else_may()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Http:BodyLimits:/api/uploads-probe"] = "262144" });
        var client = ClientFor(host);

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/uploads-probe/x", Bytes(100 * 1024))).StatusCode);        // allowed up to 256 KB
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/api/uploads-probe/x", Bytes(256 * 1024 + 1))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/api/other", Bytes(100 * 1024))).StatusCode);     // the default still holds elsewhere
    }

    // ---- security 2: a slow reader of the RESPONSE must not hold a portico_app connection ----

    private sealed class GateResult(TaskCompletionSource started, Task gate) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            started.TrySetResult();
            await gate;
            httpContext.Response.StatusCode = 200;
        }
    }

    private sealed class SlowResultModule(TaskCompletionSource started, Task gate) : IEndpointModule
    {
        public void Map(IEndpointRouteBuilder app) =>
            app.MapApiGroup("/api/probe-slow-result").MapGet("", () => new GateResult(started, gate));
    }

    [Fact]
    public async Task The_app_connection_is_given_back_before_the_response_is_written()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oneConnection = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString;
        using var host = new PorticoApiFactory(oneConnection)
        {
            ExtraServices = services => services.AddSingleton<IEndpointModule>(new SlowResultModule(started, open.Task)),
        };
        var client = ClientFor(host);

        var pending = client.GetAsync("/api/probe-slow-result");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));   // the endpoint has returned its result and the response is being written

        // The pool holds exactly one connection. If the request still had it, this would wait out the 1 s timeout and throw.
        var free = false;
        try { await using var c = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(); free = true; } catch (Exception) { /* held */ }
        open.SetResult();
        await pending;

        Assert.True(free, "a client reading its response slowly must not keep a portico_app connection checked out");
    }

    // ---- security 4: once the mail is in the outbox the commit must not depend on the client staying connected ----

    private sealed class CancelsTheClientAfterSending(CancellationTokenSource client, IClaimMailer inner) : IClaimMailer
    {
        public async Task SendAsync(ClaimInvitationMessage message, CancellationToken ct)
        {
            await inner.SendAsync(message, ct);
            await client.CancelAsync();                       // the client goes away right after the mail is queued...
            await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);   // ...and the server notices before it commits
        }
    }

    [Fact]
    public async Task A_client_that_disconnects_after_the_mail_is_queued_does_not_lose_the_token()
    {
        using var clientGone = new CancellationTokenSource();
        using var host = new PorticoApiFactory(fx.AppConnectionString)
        {
            ExtraServices = services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(IClaimMailer)));
                services.AddSingleton<IClaimMailer>(sp => new CancelsTheClientAfterSending(clientGone, new FileOutboxClaimMailer(sp.GetRequiredService<OutboxLocation>())));
            },
        };
        var client = ClientFor(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Disconnect Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/staff/businesses/{business}/claim-invitations") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Cookie", cookie);
        try { await client.SendAsync(request, clientGone.Token); } catch (OperationCanceledException) { /* the client left, as intended */ }

        // The mail names a token. That token must exist: poll, because the server finishes after the client has gone.
        long open = 0;
        for (var i = 0; i < 30 && open == 0; i++)
        {
            await Task.Delay(100);
            await using var db = await fx.OpenPrivilegedAsync();
            open = await db.ExecuteScalarAsync<long>("select count(*) from claim_token where business_id = @business and consumed_at is null", new { business });
        }
        Assert.Single(host.Outbox());
        Assert.Equal(1, open);
    }

    // ---- security 5: the base domain must be a real domain outside development ----

    [Theory]
    [InlineData("https://{tenant}.internal")]
    [InlineData("https://{tenant}.localhost")]
    public void A_single_label_base_domain_is_refused_outside_development_and_testing(string template)
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Public:BaseUrlTemplate"] = template }).Build();
        Assert.Throws<InvalidOperationException>(() => { _ = Portico.Api.Infrastructure.Http.PublicUrls.Create(config, new ProductionEnv()); });
        _ = Portico.Api.Infrastructure.Http.PublicUrls.Create(config, new DevelopmentEnv());   // development and testing keep working
    }

    private sealed class ProductionEnv : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class DevelopmentEnv : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    // ---- security 6 / QA 4: Release gives back the slot of ITS OWN attempt, not the newest one ----

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public void Releasing_one_attempt_keeps_the_slot_of_the_other_one()
    {
        var clock = new ManualTime(DateTimeOffset.Parse("2026-11-27T10:00:00Z"));
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Invitations:PerBusinessCooldownSeconds"] = "0", ["Invitations:PerStaffPerHour"] = "2",
        }).Build();
        var throttle = new InvitationThrottle(config, clock);
        var tenant = Guid.NewGuid(); var staff = Guid.NewGuid();
        var (b1, b2, b3, b4) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        Assert.Null(throttle.TryAcquire(tenant, staff, b1));          // t0:     attempt 1 takes a slot
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(throttle.TryAcquire(tenant, staff, b2));          // t0+30m: attempt 2 takes a slot
        throttle.Release(tenant, staff, b1);                          // attempt 1 failed: ITS slot (the older one) goes back

        clock.Advance(TimeSpan.FromMinutes(31));                      // t0+61m: attempt 1's hour is over, attempt 2's is not
        Assert.Null(throttle.TryAcquire(tenant, staff, b3));          // one slot free (cap 2, attempt 2 still counts)
        Assert.NotNull(throttle.TryAcquire(tenant, staff, b4));       // and now the cap is reached: attempt 2 must still be counted
    }
}
