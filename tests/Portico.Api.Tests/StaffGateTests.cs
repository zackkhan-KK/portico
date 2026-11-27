// The role gate on an auth-group endpoint runs BEFORE any connection or throttle work (review W1.1c round 1, QA 3 / security 3),
// and every /api/staff route carries the minimum role the contract names.
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Portico.Api.Features.Staff;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffGateTests(PorticoFixture fx)
{
    private sealed class Counter { public int AuthOpens; public int Acquisitions; }

    private sealed class SpyAuthDb(Counter counter, NpgsqlDataSource source, SessionContext session, IHttpContextAccessor http) : AuthDb(source, session, http)
    {
        internal override Task OpenAsync(HttpContext ctx, CancellationToken ct)
        {
            Interlocked.Increment(ref counter.AuthOpens);
            return base.OpenAsync(ctx, ct);
        }
    }

    private sealed class SpyThrottle(Counter counter, IConfiguration config, TimeProvider clock) : InvitationThrottle(config, clock)
    {
        public override Acquisition TryAcquire(Guid tenant, Guid staff, Guid business)
        {
            Interlocked.Increment(ref counter.Acquisitions);
            return base.TryAcquire(tenant, staff, business);
        }
    }

    private PorticoApiFactory SpyHost(Counter counter) => new(fx.AppConnectionString)
    {
        ExtraServices = services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(AuthDb)));
            services.AddScoped<AuthDb>(sp => new SpyAuthDb(counter, sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSource.Key),
                sp.GetRequiredService<SessionContext>(), sp.GetRequiredService<IHttpContextAccessor>()));
            services.Remove(services.Single(d => d.ServiceType == typeof(InvitationThrottle)));
            services.AddSingleton<InvitationThrottle>(sp => new SpyThrottle(counter, sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
        },
    };

    private static HttpClient Client(PorticoApiFactory host) => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    [Fact]
    public async Task A_caller_the_endpoint_will_refuse_costs_no_auth_connection_and_no_throttle_slot()
    {
        var counter = new Counter();
        using var host = SpyHost(counter);
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Gate Co", BusinessLogin.NewEmail("owner"));
        var path = $"/api/staff/businesses/{business}/claim-invitations";
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var (_, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeAdmin.Email, PorticoFixture.StaffPassword);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("acct"));
        var (_, businessCookie) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        var opensAfterSetup = counter.AuthOpens;   // the sign-ins above used portico_auth themselves; what follows must add nothing
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, path, null)).StatusCode);                 // anonymous
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, path, null, pending)).StatusCode);        // password step only
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, path, null, businessCookie)).StatusCode); // a business account
        Assert.Equal(HttpStatusCode.Forbidden, (await BusinessLogin.PostAsync(client, path, null, viewer)).StatusCode);            // a viewer
        Assert.Equal(opensAfterSetup, counter.AuthOpens);
        Assert.Equal(0, counter.Acquisitions);

        // Control: the spies are wired. A reviewer is let through and uses exactly one of each.
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, path, null, reviewer)).StatusCode);
        Assert.Equal(1, counter.Acquisitions);
        Assert.Equal(opensAfterSetup + 3, counter.AuthOpens);   // the reviewer signs in (password step, MFA step: 2) and the invitation itself opens one: 3
    }

    // ---- every /api/staff route carries the minimum role the contract names ----

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }

    private static string Normalise(string route) => System.Text.RegularExpressions.Regex.Replace(route.TrimEnd('/'), @"\{[^}/]+\}", "{}");

    /// <summary>(METHOD, normalised path) to x-min-role, read from the contract's own text.</summary>
    private static Dictionary<(string, string), string> ContractRoles()
    {
        var map = new Dictionary<(string, string), string>();
        string? path = null, method = null;
        foreach (var line in File.ReadAllLines(Path.Combine(Root(), "api", "openapi.yaml")))
        {
            var p = System.Text.RegularExpressions.Regex.Match(line, @"^  (/api/\S+):\s*$");
            if (p.Success) { path = p.Groups[1].Value; method = null; continue; }
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^    (get|post|put|patch|delete):\s*$");
            if (m.Success) { method = m.Groups[1].Value.ToUpperInvariant(); continue; }
            var r = System.Text.RegularExpressions.Regex.Match(line, @"^      x-min-role:\s*(staff_\w+)");
            if (r.Success && path is not null && method is not null) map[(method, Normalise(path))] = r.Groups[1].Value;
        }
        return map;
    }

    /// <summary>Contract operations under /api/staff that no route serves yet, and who owes them.</summary>
    private static readonly Dictionary<(string, string), string> KnownUnbuilt = new()
    {
        [("GET", "/api/staff/businesses/{}")] = "business detail: W3/W4 staff pages",
        [("POST", "/api/staff/exports")] = "export request: W5.1 API half",
    };

    [Fact]
    public void Every_api_staff_route_carries_the_minimum_role_the_contract_names()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        using var _ = host.CreateClient();
        var contract = ContractRoles();
        Assert.NotEmpty(contract);

        var testAssembly = typeof(StaffGateTests).Assembly;
        var allRoutes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        // /api/staff EXACTLY, and everything under it. The only exemption is a route whose handler lives in THIS test assembly (the probe modules).
        bool UnderStaff(RouteEndpoint e) => e.RoutePattern.RawText!.TrimEnd('/') == "/api/staff" || e.RoutePattern.RawText.StartsWith("/api/staff/", StringComparison.Ordinal);
        bool IsTestOnly(RouteEndpoint e) => e.Metadata.OfType<System.Reflection.MethodInfo>().Any(m => m.DeclaringType?.Assembly == testAssembly || m.DeclaringType?.DeclaringType?.Assembly == testAssembly);
        var routes = allRoutes.Where(e => UnderStaff(e) && !IsTestOnly(e)).ToList();
        Assert.NotEmpty(routes);
        Assert.True(allRoutes.Any(e => UnderStaff(e) && IsTestOnly(e)), "the probe route is the one the exemption is for: if it is gone the exemption is dead code");

        var problems = new List<string>();
        var seen = new HashSet<(string, string)>();
        foreach (var route in routes)
        {
            var metadata = route.Metadata.GetMetadata<RequiresStaffRole>();
            foreach (var method in route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            {
                var key = (method, Normalise(route.RoutePattern.RawText!));
                seen.Add(key);
                if (metadata is null) { problems.Add($"{method} {route.RoutePattern.RawText}: no RequireStaff, so no minimum role"); continue; }
                if (!contract.TryGetValue(key, out var expected)) { problems.Add($"{method} {route.RoutePattern.RawText}: not in api/openapi.yaml with an x-min-role"); continue; }
                if (expected != "staff_" + metadata.Minimum.ToString().ToLowerInvariant())
                    problems.Add($"{method} {route.RoutePattern.RawText}: contract says {expected}, endpoint requires {metadata.Minimum}");
            }
        }
        // The other direction: a contract entry for /api/staff with no route behind it is a promise nothing keeps. The ones that exist today
        // are NAMED here with an owner; a new gap fails the test, and so does a ledger entry that has since been built (delete it then).
        var unbuilt = contract.Keys.Where(k => (k.Item2.TrimEnd('/') == "/api/staff" || k.Item2.StartsWith("/api/staff/", StringComparison.Ordinal)) && !seen.Contains(k)).ToHashSet();
        foreach (var entry in unbuilt.Except(KnownUnbuilt.Keys)) problems.Add($"{entry.Item1} {entry.Item2}: in the contract (x-min-role) but no route serves it, and it is not on the ledger");
        foreach (var entry in KnownUnbuilt.Keys.Except(unbuilt)) problems.Add($"{entry.Item1} {entry.Item2}: on the unbuilt ledger ({KnownUnbuilt[entry]}) but a route now serves it: remove it from the ledger");
        Assert.True(problems.Count == 0, string.Join("; ", problems));
    }

    // ---- Kestrel's socket limits are what Program.cs says they are ----

    [Fact]
    public void The_kestrel_options_program_cs_configures_are_present_in_the_host_a_configuration_pin_not_a_wire_test()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        using var _ = host.CreateClient();
        var limits = host.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>>().Value.Limits;

        Assert.Equal(TimeSpan.FromSeconds(10), limits.RequestHeadersTimeout);
        Assert.NotNull(limits.MinRequestBodyDataRate);
        Assert.Equal(240, limits.MinRequestBodyDataRate!.BytesPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(5), limits.MinRequestBodyDataRate.GracePeriod);
    }
}
