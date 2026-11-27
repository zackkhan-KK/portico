// The staff console's pages as served: one shell, forms that cannot leak a secret, a CSP that fits, safe redirects.
// (W4.2 round 1: ruling R1 and security item 1.) The browser behaviour is in tests/e2e/staff-queue.spec.ts.
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffPagesTests(PorticoFixture fx)
{
    private static async Task<string> Text(HttpResponseMessage r) => await r.Content.ReadAsStringAsync();

    [Fact]
    public async Task The_console_loads_the_shared_stylesheet_first_and_only_adds_its_own_layout_on_top()
    {
        var client = fx.ClientFor("lakeforest");
        var html = await Text(await client.GetAsync("/staff/sign-in"));

        var hrefs = Regex.Matches(html, @"<link rel=""stylesheet"" href=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, hrefs.Count);
        Assert.StartsWith("/assets/portico.css?v=", hrefs[0]);   // the one shell, first
        Assert.StartsWith("/assets/staff.css?v=", hrefs[1]);

        // And staff.css carries none of the shell's own rules (R1): no reset, skip link, focus ring, base button,
        // alert, or colour of its own.
        var raw = await Text(await client.GetAsync(hrefs[1]));
        var css = Regex.Replace(raw, @"/\*.*?\*/", "", RegexOptions.Singleline);   // rules, not comments

        // The shared sheet styles password inputs now (it was the one gap, and staff.css carried a TEMPORARY copy).
        // This guard has flipped: the shared sheet must cover password, and staff.css must carry no copy of it.
        var shared = await Text(await client.GetAsync(hrefs[0]));
        Assert.Contains(@"input[type=""password""]", shared);
        Assert.DoesNotContain("TEMPORARY", raw);
        Assert.DoesNotContain(@"input[type=""password""]", css);
        Assert.DoesNotContain("aria-invalid", css);                 // invalid fields use the shared .field--error
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", css);
        foreach (var shellRule in new[] { ".skip-link", ".visually-hidden", ":focus-visible", "*::before", "box-sizing", ".alert", ".btn", ".staff-wrap", ".command-bar" })
            Assert.DoesNotContain(shellRule, css);
        // No rule that DEFINES a shell or primitive class (the shared sheet owns them): none starts a rule here.
        Assert.DoesNotMatch(@"(?m)^\.(shell|shell-wrap|shell-header|rail|rail-link|command-bar|command-search|account|stack|actions|status|state|toolbar|button)([\s,{.:\[-]|$)", css);
        Assert.DoesNotMatch(@"(?m)^\.button\s*\{", css);
        Assert.Contains("var(--color-", css);
    }

    [Fact]
    public async Task Both_sign_in_forms_post_to_the_sign_in_page_and_neither_can_be_a_GET()
    {
        var html = await Text(await fx.ClientFor("lakeforest").GetAsync("/staff/sign-in"));

        var forms = Regex.Matches(html, @"<form\b[^>]*>").Select(m => m.Value).ToList();
        Assert.Equal(2, forms.Count);
        Assert.All(forms, f =>
        {
            Assert.Contains("method=\"post\"", f);
            Assert.Contains("action=\"/staff/sign-in\"", f);
        });
    }

    [Fact]
    public async Task A_sign_in_posted_without_the_script_says_so_and_echoes_nothing()
    {
        var client = fx.ClientFor("lakeforest");
        var body = new StringContent("email=staff%40example.test&password=hunter2-hunter2&code=123456", Encoding.UTF8, "application/x-www-form-urlencoded");

        var response = await client.PostAsync("/staff/sign-in", body);
        var html = await Text(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("needs JavaScript", html);
        Assert.Contains("Nothing you typed was sent", html);
        Assert.DoesNotContain("hunter2", html);
        Assert.DoesNotContain("staff@example.test", html);
        Assert.DoesNotContain("123456", html);
        Assert.Equal("no-store", string.Join(",", response.Headers.GetValues("Cache-Control")));
        Assert.Null(response.Headers.Location);   // never a redirect that could carry the values in a URL
    }

    [Fact]
    public async Task Staff_pages_have_no_inline_script_or_style_attribute_and_a_policy_that_lets_the_page_call_its_own_API()
    {
        var response = await fx.ClientFor("lakeforest").GetAsync("/staff/sign-in");
        var html = await Text(response);
        var csp = string.Join(";", response.Headers.GetValues("Content-Security-Policy"));

        Assert.DoesNotMatch(@"<script(?![^>]*\bsrc=)[^>]*>", html);   // every script is a file
        Assert.DoesNotMatch(@"\sstyle=""", html);
        Assert.DoesNotMatch(@"\son\w+=""", html);                      // no inline handlers
        Assert.Contains("script-src 'self'", csp);
        Assert.DoesNotContain("'unsafe-inline'", csp);
        Assert.Contains("connect-src 'self'", csp);
        Assert.Matches(@"style-src 'self' 'nonce-[A-Za-z0-9+/=]+'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Equal("no-store", string.Join(",", response.Headers.GetValues("Cache-Control")));
    }

    [Fact]
    public async Task The_queue_without_a_session_redirects_to_sign_in_and_comes_back_to_the_same_application()
    {
        var client = fx.ClientFor("lakeforest");

        var list = await client.GetAsync("/staff/submissions");
        var one = await client.GetAsync("/staff/submissions/00000000-0000-4000-8000-000000000000");

        Assert.Equal(HttpStatusCode.Redirect, list.StatusCode);
        Assert.Equal("/staff/sign-in?next=%2Fstaff%2Fsubmissions", list.Headers.Location!.OriginalString);
        Assert.Equal("/staff/sign-in?next=%2Fstaff%2Fsubmissions%2F00000000-0000-4000-8000-000000000000", one.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("//evil.example/x", "/staff/submissions")]
    [InlineData("https://evil.example", "/staff/submissions")]
    [InlineData("/staff//evil", "/staff/submissions")]
    [InlineData("/staff/\\evil", "/staff/submissions")]
    [InlineData("/account", "/staff/submissions")]
    [InlineData("/staff/sign-in", "/staff/submissions")]
    [InlineData("/staff/submissions/abc", "/staff/submissions/abc")]
    public async Task Where_to_go_after_sign_in_is_only_ever_a_staff_path(string next, string expected)
    {
        var html = await Text(await fx.ClientFor("lakeforest").GetAsync($"/staff/sign-in?next={Uri.EscapeDataString(next)}"));

        Assert.Contains($"data-next=\"{expected}\"", html);
    }

    [Fact]
    public async Task The_console_shows_Sign_out_and_the_rail_only_to_a_signed_in_member()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var signedIn = await Text(await StaffLogin.GetAsync(client, "/staff/submissions", cookie));
        var signedOut = await Text(await client.GetAsync("/staff/sign-in"));

        Assert.Contains("id=\"sign-out\"", signedIn);
        Assert.Contains("aria-label=\"Staff\"", signedIn);
        Assert.Matches(@"<a class=""rail-link"" href=""/staff/submissions"" aria-current=""page"">Applications</a>", signedIn);   // computed from the route by the shared layout
        Assert.DoesNotContain("id=\"sign-out\"", signedOut);
        Assert.DoesNotContain("aria-label=\"Staff\"", signedOut);
    }

    [Fact]
    public async Task A_session_cookie_from_another_tenant_is_sent_to_sign_in_not_shown_the_console()
    {
        var cookie = await StaffLogin.SignInAsync(fx.ClientFor("othercity"), fx.OtherViewer);

        var response = await StaffLogin.GetAsync(fx.ClientFor("lakeforest"), "/staff/submissions", cookie);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/staff/sign-in", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_host_with_no_tenant_gets_404_not_a_page()
    {
        var response = await fx.ClientFor("nowhere-at-all").GetAsync("/staff/sign-in");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
