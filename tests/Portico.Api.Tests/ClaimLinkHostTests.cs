// Over HTTP: a forged Host cannot steer the claim link or the tenant. Review W1.1c round 1, blocker 1.
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ClaimLinkHostTests(PorticoFixture fx)
{
    private static string Path(Guid businessId) => $"/api/staff/businesses/{businessId}/claim-invitations";

    private static HttpClient Client(PorticoApiFactory factory) =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string host, string? cookie, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Host = host;
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private async Task<long> TokensAsync(Guid businessId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from claim_token where business_id = @businessId", new { businessId });
    }

    [Theory]
    [InlineData("lakeforest.attacker.example")]
    [InlineData("lakeforest.portico.test.attacker.example")]
    [InlineData("evilportico.test")]
    [InlineData("portico.test")]
    [InlineData("a.b.portico.test")]
    public async Task A_request_whose_host_is_not_one_label_under_the_base_domain_is_400_and_never_resolves_a_tenant(string host)
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(factory);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        // The slug "lakeforest" is real: if the host were resolved the way it used to be, this would be 200 (a session for it).
        var me = await SendAsync(client, HttpMethod.Get, "/api/staff/me", host, cookie);
        Assert.Equal(HttpStatusCode.BadRequest, me.StatusCode);

        var anonymous = await SendAsync(client, HttpMethod.Post, StaffLogin.LoginPath, host, null, new { email = fx.LakeReviewer.Email, password = PorticoFixture.StaffPassword });
        Assert.Equal(HttpStatusCode.BadRequest, anonymous.StatusCode);
        Assert.Null(StaffLogin.CookieHeader(anonymous));
    }

    [Fact]
    public async Task An_invitation_sent_with_a_forged_host_is_refused_and_creates_no_token_and_no_message()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(factory);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Forged Host Bakery", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await SendAsync(client, HttpMethod.Post, Path(business), "lakeforest.attacker.example", cookie, new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await TokensAsync(business));
        Assert.Empty(factory.Outbox());
    }

    [Fact]
    public async Task The_link_in_the_mail_is_the_configured_host_even_when_the_request_names_another_allowed_one()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(factory);
        var email = BusinessLogin.NewEmail("owner");
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Configured Host Bakery", email);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        // Same tenant, same domain, but a port (and upper case) the template does not have: the request's spelling must not reach the link.
        var response = await SendAsync(client, HttpMethod.Post, Path(business), "LakeForest.Portico.Test:8443", cookie, new { });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single(factory.Outbox());
        var link = message.GetProperty("text").GetString()!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        Assert.Matches(@"^https://lakeforest\.portico\.test/account/claim\?token=[A-Za-z0-9_-]{43}$", link);
    }

    [Fact]
    public async Task A_host_configured_differently_is_what_the_link_uses()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString,
            new Dictionary<string, string> { ["Public:BaseUrlTemplate"] = "https://{tenant}.portico.test:9443" });
        var client = Client(factory);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Port Template Bakery", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await SendAsync(client, HttpMethod.Post, Path(business), "lakeforest.portico.test", cookie, new { });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var link = Assert.Single(factory.Outbox()).GetProperty("text").GetString()!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        Assert.StartsWith("https://lakeforest.portico.test:9443/account/claim?token=", link);
    }
}
