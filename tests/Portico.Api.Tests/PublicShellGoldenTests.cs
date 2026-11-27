// Promoting the shared _Shell (rail and command bar) must not change a byte of what a PUBLIC page's chrome looks like: the public
// pages render with no rail and no command bar, and their markup is exactly what it was. The golden files are the pages as they
// were rendered by the layout BEFORE the shell was promoted, with the per-request values (antiforgery token, idempotency key, asset
// versions, nonces) replaced. To regenerate after a deliberate change to public markup: PORTICO_WRITE_GOLDEN=1 dotnet test --filter PublicShellGolden
using System.Text.RegularExpressions;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicShellGoldenTests(PorticoFixture fx)
{
    private static string Normalize(string html)
    {
        html = Regex.Replace(html, "(name=\"__RequestVerificationToken\"[^>]*value=\")[^\"]*(\")", "$1TOKEN$2");
        html = Regex.Replace(html, "(name=\"idempotency_key\"[^>]*value=\")[^\"]*(\")", "$1KEY$2");
        html = Regex.Replace(html, "\\?v=[0-9a-zA-Z_-]+", "?v=VERSION");
        html = Regex.Replace(html, "nonce=\"[^\"]*\"", "nonce=\"NONCE\"");
        return html.Replace("\r\n", "\n");
    }

    private static string GoldenPath(string name) => Path.Combine(PublicForms.RepoRoot(), "tests", "Portico.Api.Tests", "golden", name);

    private async Task AssertGoldenAsync(HttpClient client, string path, string golden)
    {
        using var response = await client.GetAsync(path);        // a 404 page is a page too
        var actual = Normalize(await response.Content.ReadAsStringAsync());
        var file = GoldenPath(golden);
        if (Environment.GetEnvironmentVariable("PORTICO_WRITE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, actual);
        }
        Assert.True(File.Exists(file), $"golden file {golden} is missing; run once with PORTICO_WRITE_GOLDEN=1 on the code you trust");
        Assert.Equal(await File.ReadAllTextAsync(file), actual);
    }

    [Fact]
    public async Task The_public_registration_form_page_is_byte_identical_to_the_golden_page()
    {
        await PublicForms.EnsureSeededAsync(fx);
        await AssertGoldenAsync(fx.ClientFor(PublicForms.Slug), "/register/commercial_registration", "public-form.html");
    }

    [Fact]
    public async Task The_public_not_found_page_is_byte_identical_to_the_golden_page()
    {
        await PublicForms.EnsureSeededAsync(fx);
        await AssertGoldenAsync(fx.ClientFor(PublicForms.Slug), "/register/no_such_form", "public-not-found.html");
    }
}
