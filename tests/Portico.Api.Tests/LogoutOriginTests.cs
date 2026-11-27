// Sign-out is a write: it must come from this origin (tenants are sibling subdomains, so a page on another tenant's host can make a
// browser send the cookie here), and with server-side sessions it must really end the session, so a copied cookie is dead afterwards.
using System.Net;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class LogoutOriginTests(PorticoFixture fx)
{
    private static Task<HttpResponseMessage> Logout(HttpClient client, string path, string? cookie, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        return client.SendAsync(request);
    }

    [Theory]
    [InlineData("/api/auth/staff/logout", "Sec-Fetch-Site", "cross-site")]
    [InlineData("/api/auth/staff/logout", "Sec-Fetch-Site", "same-site")]
    [InlineData("/api/auth/staff/logout", "Origin", "https://evil.example")]
    [InlineData("/api/auth/business/logout", "Sec-Fetch-Site", "cross-site")]
    [InlineData("/api/auth/business/logout", "Origin", "https://evil.example")]
    public async Task A_logout_that_does_not_come_from_this_origin_is_refused_and_the_session_stays(string path, string header, string value)
    {
        var client = fx.ClientFor("lakeforest");
        var business = path.Contains("business", StringComparison.Ordinal);
        var cookie = business
            ? await BusinessLogin.SignInAsync(client, await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("lo"), legalName: "Logout Origin LLC"))
            : await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var refused = await Logout(client, path, cookie, (header, value));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("cross_site_request", await BusinessLogin.ErrorCodeAsync(refused));
        var stillIn = await StaffLogin.GetAsync(client, business ? "/api/business/me" : "/api/staff/businesses", cookie);
        Assert.Equal(HttpStatusCode.OK, stillIn.StatusCode);
    }

    [Fact]
    public async Task A_same_origin_logout_with_no_body_and_no_content_type_works_and_the_old_cookie_is_refused_afterwards()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie)).StatusCode);

        var done = await Logout(client, "/api/auth/staff/logout", cookie, ("Sec-Fetch-Site", "same-origin"), ("Origin", "https://lakeforest.portico.test"));
        var replay = await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie);       // the cookie copied BEFORE the logout

        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        // and the staff member can sign in again (a fresh session), so the next test is not starved of its account
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/businesses", await StaffLogin.SignInAsync(client, fx.LakeViewer))).StatusCode);
    }

    [Fact]
    public async Task A_business_logout_revokes_the_session_for_real()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await BusinessLogin.SignInAsync(client, await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("lo2"), legalName: "Logout Real LLC"));

        var done = await Logout(client, "/api/auth/business/logout", cookie);
        var replay = await StaffLogin.GetAsync(client, "/api/business/me", cookie);

        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }
}
