// W2.2 round 2, accessibility (item 12), the server-side parts: the 413 page is a page a person can act on, and the stylesheet gives an
// errored file input a visible focus ring. The script's own behaviour is in tests/e2e/public-attachments.spec.ts (real Chromium).
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round2AccessibilityTests(PorticoFixture fx)
{
    private static async Task<string> TooLargePageAsync(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        var services = new ServiceCollection();
        services.AddSingleton(DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        services.AddLogging();
        context.RequestServices = services.BuildServiceProvider();

        await PublicIntakePipeline.AnswerTooLargeAsync(context, () => throw new BadHttpRequestException("too large", StatusCodes.Status413PayloadTooLarge));

        context.Response.Body.Position = 0;
        return await new StreamReader(context.Response.Body).ReadToEndAsync();
    }

    [Fact]
    public async Task The_413_page_says_Error_in_its_title_names_the_cap_not_per_file_numbers_that_may_be_false_and_offers_Back_then_a_blank_form()
    {
        var html = await TooLargePageAsync("/register/commercial_registration");

        Assert.Matches("<title>Error: [^<]*</title>", html);
        Assert.Contains("browser's Back button", html);                   // the way that keeps the answers, first (W2.10, W9's spec P5)
        Assert.Matches("<a href=\"/register/commercial_registration\">Or start a new blank form</a>", html);
        Assert.DoesNotContain("10 MB", html);                             // a form may allow less than the default per file: the page says only what it knows
        Assert.DoesNotContain("5 files", html);
        Assert.Contains("Nothing was saved", html);
        Assert.Single(Regex.Matches(html, "<h1>"));
    }

    [Fact]
    public async Task The_back_link_is_only_ever_a_form_path_of_this_site_never_a_path_the_sender_chose_freely()
    {
        var elsewhere = await TooLargePageAsync("/api/anything/else");
        var odd = await TooLargePageAsync("/register/x\"><script>alert(1)</script>");

        Assert.DoesNotContain("Or start a new blank form", elsewhere);      // not a form: nowhere honest to send them
        Assert.DoesNotContain("<script>", odd);
    }

    [Theory]
    [InlineData(@"\.field--error input\[type=""file""\]:focus-visible\s*\{[^}]*outline:\s*3px")]
    [InlineData(@"\.field--error \.check\s*>\s*input:focus-visible\s*\{[^}]*outline:\s*3px")]
    public async Task An_errored_input_keeps_a_focus_ring_that_is_not_the_same_as_its_error_outline(string pattern)
    {
        await PublicForms.EnsureSeededAsync(fx);
        var client = fx.ClientFor(PublicForms.Slug);
        var page = await client.GetStringAsync("/register/commercial_registration");
        var href = Regex.Match(page, "<link[^>]*rel=\"stylesheet\"[^>]*href=\"([^\"]+)\"").Groups[1].Value;

        var css = await client.GetStringAsync(href);

        Assert.True(Regex.IsMatch(css, pattern), $"portico.css has no rule matching {pattern}");
    }
}
