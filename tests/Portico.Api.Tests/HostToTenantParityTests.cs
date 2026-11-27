// ONE host-to-tenant rule for pages and /api (supervisor correction to integration-plan step 4, W8 code finding F6).
// W2's TenantPageModel resolved the tenant with its own copy of the rule (SessionContextMiddleware.TenantSlug, removed by W1.1c); the page
// now asks PublicUrls.TenantSlug, the same call the /api middleware makes. This test sends the SAME odd Host to a public page and to the
// public API and requires them to agree about whether a tenant was named, so a second rule cannot creep back in.
using System.Net;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class HostToTenantParityTests(PorticoFixture fx)
{
    private const string Page = "/register/commercial_registration";
    private const string Api = "/api/public/forms/commercial_registration";

    private async Task<HttpStatusCode> StatusAsync(string path, string host)
    {
        await PublicForms.EnsureSeededAsync(fx);
        using var client = fx.ClientFor(PublicForms.Slug);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("sampletown.portico.test", true)]
    [InlineData("SampleTown.PORTICO.test", true)]            // mixed case: one tenant
    [InlineData("sampletown.portico.test:8443", true)]       // a port is not part of the name
    [InlineData("sampletown.portico.test.", false)]          // a trailing dot is not the configured name
    [InlineData("sampletown.portico.test.attacker.example", false)]
    [InlineData("sampletown.attacker.example", false)]
    [InlineData("a.b.portico.test", false)]                  // one label only
    [InlineData("portico.test", false)]                      // the base domain itself names no tenant
    public async Task A_page_and_the_api_agree_about_whether_the_host_names_a_tenant(string host, bool names)
    {
        var page = await StatusAsync(Page, host);
        var api = await StatusAsync(Api, host);

        Assert.Equal(names, api == HttpStatusCode.OK);
        Assert.Equal(names, page == HttpStatusCode.OK);
    }
}
