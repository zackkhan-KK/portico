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
    public void The_tcp_only_listener_factory_is_the_LAST_IConnectionListenerFactory_on_the_real_host()
    {
        // Kestrel asks the registered factories whether they can bind an endpoint, the most recently registered first. A UseSockets/UseNamedPipes/UseQuic that runs AFTER our
        // registration adds a factory behind it in the list that is asked first, and would take the endpoint our factory refuses.
        var factories = fx.Factory.Services.GetServices<Microsoft.AspNetCore.Connections.IConnectionListenerFactory>().ToList();

        Assert.IsType<TcpOnlyListenerFactory>(factories[^1]);
    }

    [Fact]
    public void The_real_Program_registers_the_Production_proxy_advisory()
    {
        Assert.Single(fx.Factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<TrustedProxiesAdvisory>());
    }

    /// <summary>The source with its comments removed (// to the end of the line, and /* ... */), leaving string and character literals alone.</summary>
    internal static string StripComments(string source)
    {
        var text = new System.Text.StringBuilder(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '"' || c == '\'')                                             // a literal: copy it whole (a verbatim or interpolated string is close enough for this purpose)
            {
                var quote = c; text.Append(c);
                for (i++; i < source.Length; i++)
                {
                    text.Append(source[i]);
                    if (source[i] == '\\' && i + 1 < source.Length) { text.Append(source[++i]); continue; }
                    if (source[i] == quote) break;
                }
            }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '/') { while (i < source.Length && source[i] != '\n') i++; text.Append('\n'); }
            else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*') { i += 2; while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) i++; i++; text.Append(' '); }
            else text.Append(c);
        }
        return text.ToString();
    }

    /// <summary>A CALL of one of the listener-changing methods: the name, optional generic arguments, optional white space (a line break too), then "(".</summary>
    internal static readonly System.Text.RegularExpressions.Regex ListenerCall = new(
        @"\b(ConfigureEndpointDefaults|UseSockets|UseNamedPipes|UseQuic)\s*(<[^<>()]*>)?\s*\(", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    [Theory]
    [InlineData("o.ConfigureEndpointDefaults(_ => { });", true)]
    [InlineData("o.ConfigureEndpointDefaults (_ => { });", true)]              // the old per-line Contains(\"ConfigureEndpointDefaults(\") pin did not see this
    [InlineData("o.ConfigureEndpointDefaults\n    (_ => { });", true)]
    [InlineData("builder.WebHost.UseSockets();", true)]
    [InlineData("builder.WebHost.UseSockets(o => o.Backlog = 5);", true)]
    [InlineData("builder.WebHost.UseNamedPipes();", true)]
    [InlineData("builder.WebHost.UseQuic();", true)]
    [InlineData("builder.WebHost.UseQuic<Foo>();", true)]
    [InlineData("// builder.WebHost.UseSockets();", false)]                     // a comment is not a call
    [InlineData("/* UseNamedPipes(); */ var x = 1;", false)]
    [InlineData("/// ConfigureEndpointDefaults(x) is why", false)]
    [InlineData("var s = \"UseSockets(\";", true)]                               // inside a string literal the text is kept (cannot tell a call from a message): the pin errs on the side of refusing
    [InlineData("services.AddTcpOnlyListeners();", false)]
    [InlineData("var useSockets = 1; MyUseSockets();", false)]                   // a longer identifier
    // round 2 (QA 6): the literal forms the first stripper mis-scanned
    [InlineData("var p = @\"C:\\\"; // UseSockets();", false)]                   // a verbatim string ending in a backslash: the backslash is not an escape, the string ends, the rest is a comment
    [InlineData("var p = @\"C:\\\"; builder.WebHost.UseSockets();", true)]       // ... and the call after it is code
    [InlineData("var q = $@\"a\"\"b\"; // UseNamedPipes();", false)]             // verbatim interpolated, a doubled quote inside
    [InlineData("var s = \"\"\"say \"hi\" \"\"\"; // UseNamedPipes();", false)]    // a raw string literal with quotes inside
    [InlineData("var s = \"\"\"\"\"x \"\"\" y \"\"\"\"\"; UseQuic();", true)]        // a five-quote raw string, then a call
    [InlineData("var s = $\"{x(\"a // b\")}\"; UseSockets();", true)]            // nested quotes in an interpolation hole: the // is INSIDE a string, the call is code
    [InlineData("var s = $\"{{ // not code }}\"; // UseQuic();", false)]         // escaped braces are literal text, the comment after is a comment
    public void The_text_pin_sees_a_call_however_it_is_spaced_and_never_a_comment(string source, bool flagged) =>
        Assert.Equal(flagged, ListenerCall.IsMatch(StripComments(source)));

    [Fact]
    public void No_source_file_calls_ConfigureEndpointDefaults_UseSockets_UseNamedPipes_or_UseQuic_because_each_can_replace_or_add_a_listener_behind_the_refusal()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        // ALL of src/ (round 2, QA 9): a second project added later is scanned too, not only Portico.Api.
        var files = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")).ToList();
        Assert.True(files.Count >= 25, $"only {files.Count} source files were found under src/: the scan root is wrong");   // 31 today
        Assert.Contains(files, f => f.EndsWith("Program.cs", StringComparison.Ordinal));
        var offenders = files.Where(f => ListenerCall.IsMatch(StripComments(File.ReadAllText(f)))).Select(Path.GetFileName).ToList();

        // The non-TCP refusal lives in an IConnectionListenerFactory (TcpOnlyListenerFactory), which no later call can replace. A ConfigureEndpointDefaults here would
        // silently replace anyone else's (on net10 a later call REPLACES the earlier one), and a UseSockets/UseNamedPipes/UseQuic registers a factory that may sit behind
        // ours in the list Kestrel asks first. (The pipeline test above asserts the real host's order; this pin finds the call in the source, however it is spaced.)
        Assert.True(offenders.Count == 0, "a listener-changing call is made in: " + string.Join(", ", offenders));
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
