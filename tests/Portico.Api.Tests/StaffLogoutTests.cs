// POST /api/auth/staff/logout (W4.2 round 1, item 18: the console needs a sign-out). It ends the browser's
// staff session: the cookie is cleared and an auth.logout event is recorded for the tenant.
//
// LIMIT, stated here so nobody assumes more: staff sessions are stateless cookies, so this cannot revoke a copy of
// the cookie that someone already took. The cookie still expires at the absolute lifetime and stops working at
// once if the staff member is suspended. Server-side revocation needs the app_session table wired into sign-in,
// which is the authentication workstream's change, not this one.
using System.Net;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffLogoutTests(PorticoFixture fx)
{
    private const string Path = "/api/auth/staff/logout";

    private static Task<HttpResponseMessage> Post(HttpClient client, string? cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task A_signed_in_member_signs_out_the_cookie_is_cleared_and_one_logout_event_is_recorded()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        await using var db = await fx.OpenPrivilegedAsync();
        var before = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'auth.logout' and tenant_id = @t", new { t = fx.LakeForestId });

        var response = await Post(client, cookie);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cleared = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-portico-staff=", StringComparison.Ordinal));
        Assert.Matches(@"__Host-portico-staff=;|expires=Thu, 01 Jan 1970", cleared);
        Assert.Equal("no-store", string.Join(",", response.Headers.GetValues("Cache-Control")));
        Assert.Equal(before + 1, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'auth.logout' and tenant_id = @t", new { t = fx.LakeForestId }));
    }

    [Fact]
    public async Task Sign_out_with_a_prefetch_header_is_not_refused_because_a_write_is_never_speculative()
    {
        // W1.2 refuses a prefetch READ; a sign-out is a write, so the origin half it uses must not refuse on Sec-Purpose (a refusal here would be a different bug).
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var request = new HttpRequestMessage(HttpMethod.Post, Path);
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Sec-Purpose", "prefetch");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData("Origin", "https://evil.example")]
    public async Task A_logout_that_does_not_come_from_this_origin_is_refused_and_the_session_stays(string header, string value)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        await using var db = await fx.OpenPrivilegedAsync();
        var before = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'auth.logout' and tenant_id = @t", new { t = fx.LakeForestId });
        var request = new HttpRequestMessage(HttpMethod.Post, Path);
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add(header, value);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(response));
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out _));            // the cookie was not cleared
        Assert.Equal(before, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'auth.logout' and tenant_id = @t", new { t = fx.LakeForestId }));
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie)).StatusCode);   // still signed in
    }

    [Fact]
    public async Task A_same_origin_logout_with_no_body_and_no_content_type_still_works()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var request = new HttpRequestMessage(HttpMethod.Post, Path);
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Origin", "https://lakeforest.portico.test");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task With_no_session_it_is_401_and_records_nothing()
    {
        var client = fx.ClientFor("lakeforest");
        await using var db = await fx.OpenPrivilegedAsync();
        var before = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'auth.logout'");

        var response = await Post(client, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'auth.logout'"));
    }

    [Fact]
    public async Task A_pending_MFA_cookie_cannot_sign_out_a_session_it_does_not_have()
    {
        var client = fx.ClientFor("lakeforest");
        var (_, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeViewer.Email, PorticoFixture.StaffPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(client, pending)).StatusCode);
    }
}
