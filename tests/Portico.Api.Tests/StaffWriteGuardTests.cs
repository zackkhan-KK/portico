// Item 7 of docs/reviews/W4.2-round1.md. Tenants are sibling subdomains of one site, so SameSite cookies do not
// separate them: a page on one tenant's host can make a browser send a staff cookie to another's. Every write under
// /api/staff therefore has to be JSON and has to say it came from this origin.
//
//   Content-Type must be application/json                     -> else 415 unsupported_media_type
//   Sec-Fetch-Site, when sent, must be same-origin             -> else 403 cross_site_request (same-site is NOT enough)
//   Origin, when sent, must be this request's own origin       -> else 403 cross_site_request
//   neither header (a script or curl, not a browser)           -> allowed: a cross-site browser request always sends one
// Reads are never affected.
using System.Net;
using System.Text;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffWriteGuardTests(PorticoFixture fx)
{
    private async Task<(Guid Id, string Etag)> Submission(HttpClient client, string cookie)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status)
            select f.tenant_id, f.id, f.version, '{}'::jsonb, 'submitted'
            from form_definition f where f.tenant_id = @t and f.key = 'commercial_registration' and f.is_active returning id
            """, new { t = fx.LakeForestId });
        var etag = (await StaffLogin.GetAsync(client, $"/api/staff/submissions/{id}", cookie)).Headers.ETag!.Tag;
        return (id, etag);
    }

    private static Task<HttpResponseMessage> Patch(HttpClient client, string cookie, Guid id, string etag,
        string contentType = "application/json", Action<HttpRequestMessage>? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/staff/submissions/{id}")
        {
            Content = new StringContent("""{"status":"in_review"}""", Encoding.UTF8),
        };
        request.Content.Headers.Remove("Content-Type");
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        request.Headers.Add("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        headers?.Invoke(request);
        return client.SendAsync(request);
    }

    private async Task<string> StatusOf(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select status from submission where id = @id", new { id }) ?? "";
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    public async Task A_write_that_is_not_JSON_gets_415_and_changes_nothing(string contentType)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var (id, etag) = await Submission(client, cookie);

        var response = await Patch(client, cookie, id, etag, contentType);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("unsupported_media_type", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]      // a sibling tenant's subdomain is same-site, and must still be refused
    [InlineData("none")]
    public async Task A_browser_write_that_is_not_same_origin_gets_403_and_changes_nothing(string site)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var (id, etag) = await Submission(client, cookie);

        var response = await Patch(client, cookie, id, etag, headers: r => r.Headers.Add("Sec-Fetch-Site", site));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Theory]
    [InlineData("https://othercity.portico.test")]   // a sibling tenant
    [InlineData("https://evil.example")]
    [InlineData("http://lakeforest.portico.test")]   // same host, wrong scheme
    [InlineData("null")]
    public async Task A_write_with_a_foreign_Origin_gets_403_and_changes_nothing(string origin)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var (id, etag) = await Submission(client, cookie);

        var response = await Patch(client, cookie, id, etag, headers: r => r.Headers.Add("Origin", origin));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Fact]
    public async Task A_same_origin_browser_write_a_scripted_write_and_a_same_origin_read_are_unaffected()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var (a, etagA) = await Submission(client, cookie);
        var (b, etagB) = await Submission(client, cookie);

        var browser = await Patch(client, cookie, a, etagA, headers: r =>
        {
            r.Headers.Add("Sec-Fetch-Site", "same-origin");
            r.Headers.Add("Origin", "https://lakeforest.portico.test");
        });
        var script = await Patch(client, cookie, b, etagB);   // no browser headers at all
        var read = new HttpRequestMessage(HttpMethod.Get, "/api/staff/submissions");
        read.Headers.Add("Cookie", cookie);
        read.Headers.Add("Sec-Fetch-Site", "same-origin");
        var navigation = new HttpRequestMessage(HttpMethod.Get, "/api/staff/submissions");   // a person following an address
        navigation.Headers.Add("Cookie", cookie);
        navigation.Headers.Add("Sec-Fetch-Site", "none");

        Assert.Equal(HttpStatusCode.OK, browser.StatusCode);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(read)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(navigation)).StatusCode);
    }
}
