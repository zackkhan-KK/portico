// W8 F3 (ruling 27 Nov): the staff and business PAGES are capped too. /account/* and /staff/* hold two database pool slots during an Argon2 verification
// (CommitAndReleaseAsync is called from three places) and were outside the cap, which covered /api and /register only. They are capped with the /api budget
// (a quarter of the app pool by default; Http:Concurrency:PerClient), like any other default prefix: configured prefixes still only ADD to the defaults.
using System.Net;
using Microsoft.Extensions.Configuration;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

public sealed class ConcurrencyCapPrefixUnitTests
{
    private static ConcurrencyCapMiddleware Make(params (string Key, string Value)[] settings) =>
        new(_ => Task.CompletedTask, new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build());

    [Theory]
    [InlineData("/account")]
    [InlineData("/account/sign-in")]
    [InlineData("/account/claim/abc")]
    [InlineData("/ACCOUNT/Profile")]
    [InlineData("//account//x")]
    [InlineData("/staff")]
    [InlineData("/staff/sign-in")]
    [InlineData("/staff/submissions/42")]
    [InlineData("/Staff/x")]
    [InlineData("///staff//x/")]
    public void The_account_and_staff_pages_are_capped_with_the_API_budget(string path)
    {
        var cap = Make();

        Assert.Equal(ConcurrencyCapMiddleware.DefaultApiPerClient, cap.LimitFor(path));
    }

    [Theory]
    [InlineData("/accounts")]
    [InlineData("/staffing/x")]
    [InlineData("/account-x")]
    [InlineData("/x/account")]
    public void Only_whole_path_segments_match_so_a_neighbouring_name_is_not_capped(string path) => Assert.Null(Make().LimitFor(path));

    [Fact]
    public void The_budget_follows_PerClient_and_a_configured_list_cannot_remove_the_new_defaults()
    {
        var cap = Make(("Http:Concurrency:PerClient", "7"), ("Http:Concurrency:Prefixes:0", "/billing"));

        Assert.Equal(7, cap.LimitFor("/account/x"));
        Assert.Equal(7, cap.LimitFor("/staff/x"));
        Assert.Equal(7, cap.LimitFor("/billing/x"));     // added
        Assert.Equal(7, cap.LimitFor("/api/x"));
        Assert.Equal(ConcurrencyCapMiddleware.DefaultRegisterPerClient, cap.LimitFor("/register/x"));
    }

    [Fact]
    public void A_limit_may_be_set_for_a_path_under_the_new_prefixes()
    {
        var cap = Make(("Http:Concurrency:Limits:/account/sign-in", "2"));

        Assert.Equal(2, cap.LimitFor("/account/sign-in"));
        Assert.Equal(ConcurrencyCapMiddleware.DefaultApiPerClient, cap.LimitFor("/account/other"));
    }
}

/// <summary>The REAL pipeline: a request held anywhere takes the client's slot, and a page under /account or /staff is refused while it is held.</summary>
[Collection(PorticoCollection.Name)]
public sealed class ConcurrencyCapPrefixPipelineTests(PorticoFixture fx)
{
    private static HttpClient Client(PorticoApiFactory factory) => factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    [Theory]
    [InlineData("/account/sign-in")]
    [InlineData("/staff/anything")]
    public async Task A_page_under_the_prefix_is_refused_while_the_client_holds_its_one_slot_and_reaches_the_router_after(string path)
    {
        ProbeHold.Reset();
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Http:Concurrency:PerClient"] = "1", ["Http:Concurrency:AllowAbovePool"] = "true" });
        using var client = Client(factory);
        var held = client.GetAsync("/api/_probe/hold", HttpCompletionOption.ResponseHeadersRead);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref ProbeHold.Reached) < 1 && DateTime.UtcNow < until) await Task.Delay(10);

        using var refused = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("1", Assert.Single(refused.Headers.GetValues("Retry-After")));
        ProbeHold.Gate.SetResult();
        (await held.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
        // The slot comes back just after the held response is written: look for a short while. This branch serves no page there, so the router answers 404.
        HttpStatusCode status = HttpStatusCode.TooManyRequests;
        for (var i = 0; i < 200 && status == HttpStatusCode.TooManyRequests; i++)
        {
            if (i > 0) await Task.Delay(25);
            using var again = await client.GetAsync(path);
            status = again.StatusCode;
        }
        Assert.NotEqual(HttpStatusCode.TooManyRequests, status);
    }
}
