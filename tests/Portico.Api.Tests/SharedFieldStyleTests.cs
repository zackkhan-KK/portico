// The shared shell stylesheet styles every input type a schema field can render. The staff sign-in page (W4) renders a password
// input through the same .field classes and asked for it to be covered here, not in its own stylesheet.
using System.Text.RegularExpressions;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class SharedFieldStyleTests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";

    private async Task<(HttpClient Client, Guid Tenant)> ClientAsync()
    {
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        return (fx.ClientFor(PublicForms.Slug), tenant);
    }

    [Theory]
    [InlineData(@"\.field input\[type=""password""\][^{}]*\{[^}]*min-height", "the base field style")]
    [InlineData(@"\.field--error input\[type=""password""\][^{}]*\{[^}]*border-color", "the error style")]
    public async Task The_shared_field_stylesheet_styles_a_password_input_like_every_other_text_input(string pattern, string what)
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var href = Regex.Match(page.Html, "<link[^>]*rel=\"stylesheet\"[^>]*href=\"([^\"]+)\"").Groups[1].Value;

        var css = await client.GetStringAsync(href);

        Assert.True(Regex.IsMatch(css, pattern), $"{what} does not name input[type=password]");
    }
}
