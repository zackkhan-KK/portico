// The concurrency cap in the REAL pipeline (PorticoApiFactory: the real Program, the real body guard, the real session middleware, a real
// database), not a hand-built one. What these prove that the unit and Kestrel tests cannot: a refused request costs the database nothing
// and never meets the body guard, and nothing the host serves sits outside the capped prefixes by accident.
using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ConcurrencyCapPipelineTests(PorticoFixture fx)
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private PorticoApiFactory Capped(int perClient) =>
        new(fx.AppConnectionString, new Dictionary<string, string> { ["Http:Concurrency:PerClient"] = perClient.ToString(), ["Http:Concurrency:AllowAbovePool"] = "true" });

    private static HttpClient Client(PorticoApiFactory factory) => factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private static async Task WaitReachedAsync(int n)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref ProbeHold.Reached) < n && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.True(Volatile.Read(ref ProbeHold.Reached) >= n, "the held request did not reach the endpoint");
    }

    private async Task<long> AppBackendsAsync()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from pg_stat_activity where datname = current_database() and usename in ('portico_app', 'portico_auth')");
    }

    [Fact]
    public async Task With_one_request_held_the_second_from_the_same_client_is_429_and_the_slot_comes_back_when_it_ends()
    {
        ProbeHold.Reset();
        using var factory = Capped(1);
        using var client = Client(factory);
        var held = client.GetAsync("/api/_probe/hold", HttpCompletionOption.ResponseHeadersRead);
        await WaitReachedAsync(1);

        using var second = await client.GetAsync("/api/staff/me");

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal("1", Assert.Single(second.Headers.GetValues("Retry-After")));
        Assert.Contains("retry_later", await second.Content.ReadAsStringAsync());
        ProbeHold.Gate.SetResult();
        using (var done = await held.WaitAsync(Bound)) Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        // The server gives the slot back just after the response is written, so the client may be a moment ahead of it: look for a short while.
        HttpStatusCode status = HttpStatusCode.TooManyRequests;
        for (var i = 0; i < 40 && status == HttpStatusCode.TooManyRequests; i++)
        {
            if (i > 0) await Task.Delay(25);
            using var third = await client.GetAsync("/api/staff/me");
            status = third.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, status);   // admitted: it reached the real endpoint, which asks who you are
    }

    [Fact]
    public async Task A_refused_oversized_POST_never_meets_the_body_guard_and_opens_no_database_connection()
    {
        ProbeHold.Reset();
        using var factory = Capped(1);
        using var client = Client(factory);
        var held = client.GetAsync("/api/_probe/hold", HttpCompletionOption.ResponseHeadersRead);
        await WaitReachedAsync(1);
        // Idle pooled connections (this host's and the shared host's, and the driver's own pools) would blur the count: close them first, so what
        // is counted is the connection the HELD request is using and nothing else. ClearAllPools does not touch data-source pools, so those too.
        Npgsql.NpgsqlConnection.ClearAllPools();
        fx.Factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().Clear();
        fx.Factory.Services.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>(Portico.Api.Infrastructure.Db.AuthDataSource.Key).Clear();
        factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().Clear();
        factory.Services.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>(Portico.Api.Infrastructure.Db.AuthDataSource.Key).Clear();
        var before = await AppBackendsAsync();

        // 200 000 bytes to /api/auth/staff/login: the body guard answers an oversized body 413 (its limit there is 4 KB). While the client's slot is
        // taken the cap must answer FIRST, so the answer is 429, the body is not read, and the database is not touched.
        for (var i = 0; i < 20; i++)
        {
            using var content = new ByteArrayContent(new byte[200_000]);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var refused = await client.PostAsync("/api/auth/staff/login", content);
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }
        var after = await AppBackendsAsync();

        Assert.True(after <= before, $"refused requests opened database connections: {before} before, {after} after");
        ProbeHold.Gate.SetResult();
        (await held.WaitAsync(Bound)).Dispose();

        // The control: once the client's slot is free the SAME request meets the body guard.
        // The server gives the slot back just after the held response is written, so the client can be a moment ahead of it: ask again for a short while.
        HttpStatusCode status = HttpStatusCode.TooManyRequests;
        for (var i = 0; i < 40 && status == HttpStatusCode.TooManyRequests; i++)
        {
            if (i > 0) await Task.Delay(25);
            using var again = new ByteArrayContent(new byte[200_000]);
            again.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var guarded = await client.PostAsync("/api/auth/staff/login", again);
            status = guarded.StatusCode;
        }
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
    }

    // ---- the Program.cs wiring is pinned by the REAL host, not by a copy of it (round 2 closure) ----

    [Fact]
    public void The_real_Program_registers_the_tcp_only_listener_factory()
    {
        // Deleting the registration in Program.cs leaves a host that binds a Unix socket, and no other test would notice.
        Assert.Single(fx.Factory.Services.GetServices<Microsoft.AspNetCore.Connections.IConnectionListenerFactory>().OfType<TcpOnlyListenerFactory>());
    }

    [Fact]
    public void The_real_Program_registers_the_Production_proxy_advisory()
    {
        Assert.Single(fx.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<TrustedProxiesAdvisory>());
    }

    [Fact]
    public void No_source_file_calls_ConfigureEndpointDefaults_because_on_net10_a_later_call_REPLACES_the_earlier_one()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        var offenders = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Portico.Api"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllLines(f).Any(l => l.Contains("ConfigureEndpointDefaults(") && !l.TrimStart().StartsWith("//") && !l.TrimStart().StartsWith("///")))
            .Select(Path.GetFileName).ToList();

        // The non-TCP refusal lives in an IConnectionListenerFactory (TcpOnlyListenerFactory), which no later call can replace. A ConfigureEndpointDefaults
        // here would silently replace anyone else's, and a guard written as one is lifted by the next call.
        Assert.True(offenders.Count == 0, "ConfigureEndpointDefaults is called in: " + string.Join(", ", offenders));
    }

    // At the integrated merge W2's /register routes arrive; this is the check that nothing public is served outside the capped prefixes.
    [Fact]
    public void Every_route_the_host_serves_is_inside_a_capped_prefix_or_on_the_reviewed_list()
    {
        var cap = new ConcurrencyCapMiddleware(_ => Task.CompletedTask, fx.Factory.Services.GetRequiredService<IConfiguration>());
        var routes = fx.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText ?? "").Where(r => r.Length > 0).Distinct().Order().ToList();

        var uncapped = routes.Where(r => !cap.LimitFor("/" + r.TrimStart('/')).HasValue).Where(r => !ReviewedUncapped.Contains(r)).ToList();

        Assert.True(routes.Count > 5, "the route table was not enumerated");
        Assert.True(uncapped.Count == 0, "routes served outside the capped prefixes (cap them, or add them to ReviewedUncapped with a reason): " + string.Join(", ", uncapped));
    }

    /// <summary>Routes that are deliberately not capped, each with the reason. Empty means every route is under /api or /register.</summary>
    private static readonly HashSet<string> ReviewedUncapped = new(StringComparer.Ordinal);
}
