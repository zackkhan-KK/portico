// The public base URL is configuration, never the request. Review W1.1c round 1, blocker 1 (security F1, HIGH): the claim
// link used to be built from Request.Host, and the tenant from the Host's first label, so a request sent with
// "Host: lakeforest.attacker.example" got a link to the attacker's host (a one-time bearer credential) mailed to the
// real business owner, and the tenant was resolved from a name this deployment does not own.
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

public sealed class PublicUrlsTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static PublicUrls Make(string? template, string env = "Production")
    {
        var data = new Dictionary<string, string?>();
        if (template is not null) data["Public:BaseUrlTemplate"] = template;
        return PublicUrls.Create(new ConfigurationBuilder().AddInMemoryCollection(data).Build(), new Env(env));
    }

    [Theory]
    [InlineData("lakeforest.example.org", "lakeforest")]
    [InlineData("LakeForest.Example.ORG", "lakeforest")]
    [InlineData("a.example.org", "a")]
    [InlineData("city-2.example.org", "city-2")]
    public void A_host_under_the_base_domain_names_its_tenant(string host, string slug) =>
        Assert.Equal(slug, Make("https://{tenant}.example.org").TenantSlug(host));

    [Theory]
    [InlineData("lakeforest.attacker.example")]               // the attack: a real slug on a foreign domain
    [InlineData("lakeforest.example.org.attacker.example")]   // the base domain in the middle
    [InlineData("example.org")]                               // the base domain itself names no tenant
    [InlineData("evilexample.org")]                           // a suffix match without the dot
    [InlineData("lakeforest.evil-example.org")]
    [InlineData("a.b.example.org")]                           // one label only
    [InlineData(".example.org")]
    [InlineData("-bad.example.org")]
    [InlineData("bad-.example.org")]
    [InlineData("lake_forest.example.org")]
    [InlineData("localhost")]
    [InlineData("")]
    public void Any_other_host_names_no_tenant(string host) =>
        Assert.Null(Make("https://{tenant}.example.org").TenantSlug(host));

    [Fact]
    public void The_claim_link_is_the_template_with_the_slug_and_an_escaped_token()
    {
        Assert.Equal("https://lakeforest.example.org/account/claim?token=a%20b%2Fc%2Bd",
                     Make("https://{tenant}.example.org").ClaimLink("lakeforest", "a b/c+d"));
        Assert.Equal("http://lakeforest.localhost:5001/account/claim?token=t",
                     Make("http://{tenant}.localhost:5001", "Development").ClaimLink("lakeforest", "t"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Outside_development_and_testing_an_unset_template_refuses_to_start(string env)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Make(null, env));
        Assert.Contains("Public:BaseUrlTemplate", ex.Message);
        Assert.Throws<InvalidOperationException>(() => Make("  ", env));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void In_development_and_testing_an_unset_template_defaults_to_localhost(string env)
    {
        var urls = Make(null, env);
        Assert.Equal("lakeforest", urls.TenantSlug("lakeforest.localhost"));
        Assert.Null(urls.TenantSlug("lakeforest.attacker.example"));
    }

    [Theory]
    [InlineData("https://example.org")]                  // no {tenant}
    [InlineData("https://{tenant}{tenant}.example.org")]
    [InlineData("https://www.{tenant}.example.org")]     // the tenant is the first label
    [InlineData("https://{tenant}.example.org/{tenant}")]
    [InlineData("https://{tenant}.example.org/path")]    // origin only
    [InlineData("https://{tenant}.example.org?x=1")]
    [InlineData("https://{tenant}")]                     // no base domain at all
    [InlineData("ftp://{tenant}.example.org")]
    [InlineData("not a url")]
    [InlineData("http://{tenant}.example.org")]          // http only in development and testing
    public void A_malformed_or_insecure_template_refuses_to_start_in_production(string template)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Make(template));
        Assert.Contains("Public:BaseUrlTemplate", ex.Message);
    }

    [Fact]
    public void Http_is_allowed_in_development_for_a_local_port() =>
        Assert.Equal("lakeforest", Make("http://{tenant}.localhost:8080", "Development").TenantSlug("lakeforest.localhost"));
}
