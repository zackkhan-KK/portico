// The shared shell (R1): one _Layout that renders the public chrome AND the staff console chrome, chosen by a ShellModel in ViewData.
// Public pages carry no model, so their markup does not change (PublicShellGoldenTests holds that byte for byte). A page that carries
// one gets the rail before <main> and the command bar in the header. The command bar is NOT a search landmark as a whole: it holds an
// optional form[role=search] and the account and sign-out controls beside it.
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ShellPromotionTests(PorticoFixture fx)
{
    /// <summary>What a console page (W4's) sets in ViewData["Shell"]. Here a test filter sets it, chosen by a request header.</summary>
    private sealed class InjectShell : IAsyncPageFilter
    {
        public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

        public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
        {
            if (context.HttpContext.Request.Headers.TryGetValue("X-Test-Shell", out var kind) && context.HandlerInstance is PageModel page)
                page.ViewData["Shell"] = kind == "console" ? Console : kind == "rail-only" ? new ShellModel(Rail: Rail, LandmarkLabel: "Staff") : null;
            await next();
        }
    }

    private static readonly IReadOnlyList<RailItem> Rail = [new("Applications", "/register"), new("Reports", "/staff/reports")];

    private static readonly ShellModel Console = new(
        Rail: Rail,
        CommandBar: new CommandBarModel(
            Search: new CommandSearch(Action: "/staff/search", Label: "Search applications"),
            Account: "Pat Reviewer",
            Controls: [new CommandControl("Sign out", Id: "sign-out", AlertId: "signout-alert")]),
        LandmarkLabel: "Staff",
        HeaderTitle: "Staff review");

    private HttpClient Client() => fx.Factory
        .WithWebHostBuilder(b => b.ConfigureServices(s => s.Configure<MvcOptions>(o => o.Filters.Add(new InjectShell()))))
        .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"https://{PublicForms.Slug}.portico.test"), HandleCookies = false, AllowAutoRedirect = false });

    private async Task<string> PageAsync(string? shell, string path = "/register/commercial_registration")
    {
        await PublicForms.EnsureSeededAsync(fx);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (shell is not null) request.Headers.Add("X-Test-Shell", shell);
        using var response = await Client().SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static int Count(string html, string pattern) => Regex.Matches(html, pattern).Count;

    // ---- the console variant ----------------------------------------------------------------

    [Fact]
    public async Task A_console_page_gets_a_labelled_rail_before_main_with_the_current_destination_from_the_route()
    {
        var html = await PageAsync("console");

        Assert.Equal(1, Count(html, "<nav\\b"));
        var nav = Regex.Match(html, "<nav class=\"rail\" aria-label=\"Staff\">(.*?)</nav>", RegexOptions.Singleline);
        Assert.True(nav.Success, "nav.rail[aria-label=Staff] missing");
        Assert.Contains("<ul>", nav.Groups[1].Value);
        Assert.Matches("<a class=\"rail-link\" href=\"/register\" aria-current=\"page\">Applications</a>", nav.Groups[1].Value);   // the route is /register/...
        Assert.DoesNotMatch("href=\"/staff/reports\"[^>]*aria-current", nav.Groups[1].Value);
        Assert.True(html.IndexOf("<nav", StringComparison.Ordinal) < html.IndexOf("<main", StringComparison.Ordinal), "the rail comes before main");
        Assert.Equal(1, Count(html, "<main\\b"));
        Assert.Contains("id=\"main\"", Regex.Match(html, "<main[^>]*>").Value);
    }

    [Fact]
    public async Task The_command_bar_holds_an_optional_search_form_and_the_account_and_sign_out_controls_and_is_not_itself_a_search_landmark()
    {
        var html = await PageAsync("console");

        var bar = Regex.Match(html, "<div class=\"command-bar\"[^>]*>(.*?)</header>", RegexOptions.Singleline);
        Assert.True(bar.Success, "div.command-bar missing");
        Assert.DoesNotMatch("<div class=\"command-bar\"[^>]*role=", html);                            // not role=search as a whole
        var form = Regex.Match(bar.Groups[1].Value, "<form[^>]*role=\"search\"[^>]*>(.*?)</form>", RegexOptions.Singleline);
        Assert.True(form.Success, "form[role=search] missing");
        Assert.Contains("action=\"/staff/search\"", form.Value);
        Assert.Matches("<label[^>]*for=\"command-search\"[^>]*>Search applications</label>", form.Value);
        Assert.Matches("<input[^>]*type=\"search\"[^>]*id=\"command-search\"", form.Value);
        // the account and sign-out controls sit beside the form, not inside it
        Assert.Contains("Pat Reviewer", bar.Groups[1].Value);
        Assert.Matches("<button type=\"button\" class=\"button\" id=\"sign-out\">Sign out</button>", bar.Groups[1].Value);
        Assert.DoesNotContain("sign-out", form.Value);
        Assert.Contains("id=\"signout-alert\"", bar.Groups[1].Value);                                  // where a failed sign-out is told
        Assert.Equal(1, Count(html, "role=\"search\""));
    }

    [Fact]
    public async Task The_console_header_names_the_console_and_the_console_has_no_public_footer()
    {
        var html = await PageAsync("console");

        Assert.Contains("<p class=\"site-title\">Staff review</p>", html);
        Assert.DoesNotContain("<footer", html);
        Assert.Matches("<div class=\"shell shell--with-rail\">", html);
    }

    [Fact]
    public async Task A_rail_with_no_command_bar_renders_no_command_bar_and_no_search()
    {
        var html = await PageAsync("rail-only");

        Assert.Contains("class=\"rail\"", html);
        Assert.DoesNotContain("command-bar", html);
        Assert.DoesNotContain("role=\"search\"", html);
    }

    // ---- the public variant ----------------------------------------------------------------

    [Fact]
    public async Task A_public_page_has_no_rail_no_command_bar_and_no_shell_wrapper()
    {
        var html = await PageAsync(null);

        Assert.Equal(0, Count(html, "<nav\\b"));
        Assert.DoesNotContain("command-bar", html);
        Assert.DoesNotContain("class=\"shell", html);
        Assert.Matches("<main id=\"main\" class=\"wrap\" tabindex=\"-1\">", html);
        Assert.Contains("<footer class=\"site-footer\">", html);
    }

    // ---- the console markup is pinned too, and the axe spec runs on exactly this HTML ----------------------------------------------------------------

    [Fact]
    public async Task The_console_page_is_byte_identical_to_the_golden_snapshot_that_the_axe_spec_audits()
    {
        var actual = Regex.Replace(await PageAsync("console"), "\\?v=[0-9a-zA-Z_-]+", "?v=VERSION");
        actual = Regex.Replace(actual, "nonce=\"[^\"]*\"", "nonce=\"NONCE\"");
        actual = Regex.Replace(actual, "(name=\"__RequestVerificationToken\"[^>]*value=\")[^\"]*(\")", "$1TOKEN$2");
        actual = Regex.Replace(actual, "(name=\"idempotency_key\"[^>]*value=\")[^\"]*(\")", "$1KEY$2").Replace("\r\n", "\n");
        var file = Path.Combine(PublicForms.RepoRoot(), "tests", "e2e", "fixtures", "console-shell.html");
        if (Environment.GetEnvironmentVariable("PORTICO_WRITE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, actual);
        }
        Assert.True(File.Exists(file), "tests/e2e/fixtures/console-shell.html is missing; run once with PORTICO_WRITE_GOLDEN=1");
        Assert.Equal(await File.ReadAllTextAsync(file), actual);
    }

    // ---- the primitives W4 owned, now shared ----------------------------------------------------------------

    [Theory]
    [InlineData(@"\.button--secondary\s*\{")]
    [InlineData(@"\.button--quiet\s*\{")]
    [InlineData(@"\.button\[disabled\][^{}]*\.button\[aria-disabled=""true""\]|\.button\[aria-disabled=""true""\][^{}]*\.button\[disabled\]")]
    [InlineData(@"\.status\s*\{")]
    [InlineData(@"\.state\s*\{")]
    [InlineData(@"\.state--error\s*\{")]
    [InlineData(@"\.state\[aria-busy=""true""\]|\.state--loading\s*\{")]
    [InlineData(@"\.stack\s*>\s*\*\s*\+\s*\*\s*\{")]
    [InlineData(@"\.actions\s*\{")]
    [InlineData(@"\.toolbar\s*\{")]
    [InlineData(@"\.rail\s*\{")]
    [InlineData(@"\.rail-link\b")]
    [InlineData(@"\.command-bar\s*\{")]
    [InlineData(@"\.shell--with-rail")]
    [InlineData(@"\.shell-wrap\s*\{")]
    public async Task The_shared_stylesheet_carries_the_console_primitives(string pattern)
    {
        await PublicForms.EnsureSeededAsync(fx);
        var client = fx.ClientFor(PublicForms.Slug);
        var page = await client.GetStringAsync("/register/commercial_registration");
        var href = Regex.Match(page, "<link[^>]*rel=\"stylesheet\"[^>]*href=\"([^\"]+)\"").Groups[1].Value;

        var css = await client.GetStringAsync(href);

        Assert.True(Regex.IsMatch(css, pattern), $"portico.css has no rule matching {pattern}");
    }
}
