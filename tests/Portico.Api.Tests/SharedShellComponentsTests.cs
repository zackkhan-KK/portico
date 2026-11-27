// The shared shell's small components, pinned (W9 shell-1: R-F1 _ContactLine, R-F2 "Signed in as", R-F3 footer lead-in).
// Specified in docs/design/surface-business-followups.md and surface-claim-invite.md.
//
// No feature page supplies a ShellModel.CommandBar.Account yet, or renders _ContactLine, so these tests drive the REAL pages
// through a test-only global page filter (the same seam the app uses) that changes only what the page hands the layout:
// an account name, a footer lead-in, or the partial in place of the page. Nothing here edits a page.
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class SharedShellComponentsTests(PorticoFixture fx)
{
    private const string AccountHeader = "X-Test-Account";
    private const string LeadInHeader = "X-Test-LeadIn";
    private const string PublicChromeHeader = "X-Test-PublicChrome";
    private const string ConsoleFixtureHeader = "X-Test-ConsoleFixture";
    private const string PartialHeader = "X-Test-Partial";

    /// <summary>The console chrome tests/e2e/fixtures/console-shell.html is a snapshot of: every part of the shell at once.</summary>
    private static readonly ShellModel ConsoleFixtureShell = new(
        Rail: [new RailItem("Applications", "/register"), new RailItem("Reports", "/staff/reports")],
        CommandBar: new CommandBarModel(
            Search: new CommandSearch("/staff/search", "Search applications"),
            Account: "Pat Reviewer",
            Controls: [new CommandControl("Sign out", Id: "sign-out", AlertId: "signout-alert")]),
        LandmarkLabel: "Staff",
        HeaderTitle: "Staff review");
    private const string PartialModelHeader = "X-Test-PartialModel";

    /// <summary>Changes only what a page hands the layout (see the header comment). Runs after the page's own handler.</summary>
    private sealed class ShellProbeFilter : IAsyncPageFilter
    {
        public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

        public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
        {
            var executed = await next();
            var headers = context.HttpContext.Request.Headers;

            if (headers.ContainsKey(PublicChromeHeader) && context.HandlerInstance is StaffPageModel plain)
                // The staff sign-in body in the PUBLIC chrome (no ShellModel), so the footer renders on a page that is not the form.
                plain.GetType().GetProperty("Shell")!.GetSetMethod(nonPublic: true)!.Invoke(plain, [null]);

            if (headers.TryGetValue(AccountHeader, out var account) && context.HandlerInstance is StaffPageModel staff)
            {
                // The staff sign-in page's console shell, with an account name in its command bar. "<blank>" stands for a
                // whitespace-only name, which an HTTP header cannot carry.
                var name = account.ToString() == "<blank>" ? "   " : account.ToString();
                var shellProperty = staff.GetType().GetProperty("Shell")!;
                var shell = (ShellModel)shellProperty.GetValue(staff)!;
                shellProperty.GetSetMethod(nonPublic: true)!.Invoke(staff, [shell with { CommandBar = new CommandBarModel(Account: name) }]);
            }

            if (headers.ContainsKey(ConsoleFixtureHeader) && executed.Result is PageResult fixturePage)
                fixturePage.ViewData["Shell"] = ConsoleFixtureShell;

            if (headers.TryGetValue(LeadInHeader, out var leadIn) && executed.Result is PageResult page)
                page.ViewData["FooterLeadIn"] = leadIn.ToString();

            if (headers.TryGetValue(PartialHeader, out var partial))
            {
                var model = headers.TryGetValue(PartialModelHeader, out var m) ? m.ToString() : null;
                executed.Result = new PartialViewResult
                {
                    ViewName = partial.ToString(),
                    ViewData = new ViewDataDictionary<string?>(new EmptyModelMetadataProvider(), new()) { Model = model },
                };
            }
        }
    }

    private HttpClient Client(string slug) =>
        fx.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o => o.Filters.Add(new ShellProbeFilter()))))
            .CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri($"https://{slug}.portico.test"),
                HandleCookies = false,
                AllowAutoRedirect = false,
            });

    private static async Task<string> GetAsync(HttpClient client, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static string Text(string html) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", "")), @"\s+", " ").Trim();

    private static string Footer(string html) => Regex.Match(html, "<footer.*?</footer>", RegexOptions.Singleline).Value;

    // ---- R-F2 ----

    [Fact]
    public async Task A_command_bar_account_name_is_preceded_by_hidden_text_saying_who_is_signed_in()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var html = await GetAsync(Client(PublicForms.Slug), "/staff/sign-in", (AccountHeader, "Rae Reviewer, Reviewer"));

        Assert.Matches(@"<p class=""account-name"">\s*<span class=""visually-hidden"">Signed in as </span>Rae Reviewer, Reviewer</p>", html);
    }

    [Fact]
    public async Task Without_an_account_name_there_is_no_signed_in_text()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var html = await GetAsync(Client(PublicForms.Slug), "/staff/sign-in");

        Assert.DoesNotContain("Signed in as", html);
        Assert.DoesNotContain("account-name", html);
    }

    [Fact]
    public async Task A_blank_account_name_says_nothing_either_and_leaves_no_empty_account_block()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var html = await GetAsync(Client(PublicForms.Slug), "/staff/sign-in", (AccountHeader, "<blank>"));

        Assert.DoesNotContain("Signed in as", html);   // "Signed in as " followed by nothing would be announced as a lie
        Assert.DoesNotContain("account-name", html);
        Assert.Contains("command-bar", html);           // the page's own controls are unaffected
    }

    // ---- the console fixture: generated from the layout, not hand-kept ----
    //
    // tests/e2e/fixtures/console-shell.html is what shell.spec.ts audits with axe. It must be what _Layout really emits for the console
    // chrome, so it is a render of the real registration page given a ShellModel that uses every part of the shell. A change to the
    // layout that is not reflected in the fixture fails here, naming the first line that differs.
    //
    //   PORTICO_REGENERATE_FIXTURE=1 dotnet test tests/Portico.Api.Tests --filter ConsoleFixture
    //
    // rewrites the file; review the diff and commit it. Per-request values (asset version, CSP nonce, antiforgery token, idempotency key)
    // are replaced by VERSION, NONCE, TOKEN and KEY so the file is stable.

    private static string Normalised(string html) =>
        Regex.Replace(
            Regex.Replace(
                Regex.Replace(
                    Regex.Replace(html.Replace("\r\n", "\n"), @"\?v=[^""]+", "?v=VERSION"),
                    @"nonce=""[^""]+""", @"nonce=""NONCE"""),
                @"(name=""__RequestVerificationToken"" type=""hidden"" value="")[^""]*", "$1TOKEN"),
            @"(name=""idempotency_key"" value="")[^""]*", "$1KEY");

    [Fact]
    public async Task The_console_fixture_is_exactly_what_the_layout_renders()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var rendered = Normalised(await GetAsync(Client(PublicForms.Slug), "/register/commercial_registration", (ConsoleFixtureHeader, "1")));
        var path = Path.Combine(PublicForms.RepoRoot(), "tests", "e2e", "fixtures", "console-shell.html");

        if (Environment.GetEnvironmentVariable("PORTICO_REGENERATE_FIXTURE") == "1")
        {
            await File.WriteAllTextAsync(path, rendered);
            return;
        }

        var committed = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
        if (committed == rendered) return;
        var a = committed.Split('\n');
        var b = rendered.Split('\n');
        var line = Enumerable.Range(0, Math.Min(a.Length, b.Length)).FirstOrDefault(i => a[i] != b[i], Math.Min(a.Length, b.Length));
        Assert.Fail($"console-shell.html is not what _Layout renders. First difference at line {line + 1}:\n  fixture: {(line < a.Length ? a[line] : "<end>")}\n  layout:  {(line < b.Length ? b[line] : "<end>")}\n" +
                    "Regenerate with PORTICO_REGENERATE_FIXTURE=1 (see the comment above this test), review the diff and commit it.");
    }

    // ---- R-F3 ----

    [Fact]
    public async Task The_public_form_keeps_its_footer_lead_in_word_for_word()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var html = await GetAsync(fx.ClientFor(PublicForms.Slug), "/register/commercial_registration");

        Assert.StartsWith("Questions about this form? Email", Text(Footer(html)));
    }

    [Fact]
    public async Task A_page_that_is_not_the_form_gets_the_neutral_lead_in()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var html = await GetAsync(Client(PublicForms.Slug), "/staff/sign-in", (PublicChromeHeader, "1"));

        Assert.StartsWith("Questions? Email", Text(Footer(html)));
        Assert.DoesNotContain("about this form", html);
    }

    [Fact]
    public async Task A_page_can_set_its_own_lead_in_through_ViewData()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var html = await GetAsync(Client(PublicForms.Slug), "/staff/sign-in", (PublicChromeHeader, "1"), (LeadInHeader, "Need help signing in?"));

        Assert.StartsWith("Need help signing in? Email", Text(Footer(html)));
    }

    // ---- R-F1 ----

    private async Task<string> TenantWithBrandingAsync(string slug, string? email, string? phone)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var branding = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?> { ["support_email"] = email, ["support_phone"] = phone }
            .Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value));
        await db.ExecuteAsync("""
            insert into tenant (slug, name, branding) values (@slug, 'Town of Contact', @branding::jsonb)
            on conflict (slug) do update set branding = excluded.branding
            """, new { slug, branding });
        return slug;
    }

    private async Task<string> ContactLineAsync(string slug, string? leadIn = null)
    {
        var headers = leadIn is null
            ? new[] { (PartialHeader, "_ContactLine") }
            : new[] { (PartialHeader, "_ContactLine"), (PartialModelHeader, leadIn) };
        return Text(await GetAsync(Client(slug), "/staff/sign-in", headers));
    }

    [Fact]
    public async Task ContactLine_with_email_and_phone_says_both_in_the_specified_words()
    {
        var slug = await TenantWithBrandingAsync("contactboth", "help@town.example", "(555) 010-2000");
        var html = await GetAsync(Client(slug), "/staff/sign-in", (PartialHeader, "_ContactLine"));

        Assert.Contains("""Email <a href="mailto:help@town.example">help@town.example</a> or call <a href="tel:5550102000">(555) 010-2000</a>.""", Regex.Replace(html, @"\s+", " ").Trim());
    }

    [Fact]
    public async Task ContactLine_with_only_an_email_or_only_a_phone_says_only_that()
    {
        var emailOnly = await ContactLineAsync(await TenantWithBrandingAsync("contactemail", "help@town.example", null));
        Assert.Equal("Email help@town.example.", emailOnly);

        var phoneOnly = await ContactLineAsync(await TenantWithBrandingAsync("contactphone", null, "(555) 010-2000"));
        Assert.Equal("Call (555) 010-2000.", phoneOnly);
    }

    [Fact]
    public async Task ContactLine_shows_an_unusable_phone_number_as_plain_text_not_a_link()
    {
        var slug = await TenantWithBrandingAsync("contactbadtel", null, "ext. 12");
        var html = await GetAsync(Client(slug), "/staff/sign-in", (PartialHeader, "_ContactLine"));

        Assert.Equal("Call ext. 12.", Text(html));
        Assert.DoesNotContain("tel:", html);
    }

    [Fact]
    public async Task ContactLine_with_nothing_configured_says_to_contact_the_tenant_and_invents_no_details()
    {
        var slug = await TenantWithBrandingAsync("contactnone", null, null);
        var html = await GetAsync(Client(slug), "/staff/sign-in", (PartialHeader, "_ContactLine"));

        Assert.Equal("Contact Town of Contact directly.", Text(html));
        Assert.DoesNotContain("<a ", html);
    }

    [Fact]
    public async Task ContactLine_puts_an_optional_lead_in_first()
    {
        var slug = await TenantWithBrandingAsync("contactlead", "help@town.example", null);

        Assert.Equal("Need a hand? Email help@town.example.", await ContactLineAsync(slug, "Need a hand?"));
    }

    [Fact]
    public async Task The_footer_shows_its_contact_line_from_the_same_partial_and_stays_absent_when_nothing_is_configured()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var seeded = Text(Footer(await GetAsync(fx.ClientFor(PublicForms.Slug), "/register/commercial_registration")));
        Assert.Contains("economicdevelopment@lakeforestca.gov", seeded);

        var slug = await TenantWithBrandingAsync("contactnofooter", null, null);
        var bare = Text(Footer(await GetAsync(Client(slug), "/staff/sign-in", (PublicChromeHeader, "1"))));
        Assert.Equal("Town of Contact", bare);   // today's behaviour: no question line for a tenant with no contact details
    }
}
