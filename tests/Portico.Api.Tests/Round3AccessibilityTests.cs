// W2.2 round 3, accessibility (item 10) and W4's request for shared console primitives (docs from the coordinator, 27 Nov).
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round3AccessibilityTests(PorticoFixture fx)
{
    private async Task<string> CssAsync()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var client = fx.ClientFor(PublicForms.Slug);
        var page = await client.GetStringAsync("/register/commercial_registration");
        var href = Regex.Match(page, "<link[^>]*rel=\"stylesheet\"[^>]*href=\"([^\"]+)\"").Groups[1].Value;
        return await client.GetStringAsync(href);
    }

    // ---- the 429 page ----------------------------------------------------------------

    [Fact]
    public async Task The_429_page_has_an_Error_title_says_when_to_try_again_asks_for_the_files_again_and_sends_Retry_After()
    {
        var slug = $"quota-{Guid.NewGuid():N}"[..20];
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Quota Page Town') returning id", new { slug });
            await db.ExecuteAsync(
                "insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'docs', 1, 'Docs', true, @schema::jsonb)",
                new { tenant, schema = """{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":2,"max_bytes":1048576}]}]}""" });
            await db.ExecuteAsync(
                "insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at) select @tenant, 'q-' || g || '-' || @slug, 'application/pdf', 10, 'src-' || g, now() + interval '24 hours' from generate_series(1, 2000) g",
                new { tenant, slug });
        }
        var client = fx.ClientFor(slug);
        var page = await RenderedForm.GetAsync(client, "/register/docs");

        var response = await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = "Quota Visitor" },
            [new UploadPart("f.proof", "a.pdf", AttachmentUnitTests.PdfBytes())]);

        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Retry-After", out var retry) && int.Parse(retry.Single()) >= 60, "Retry-After tells a client when to come back");
        Assert.Matches("<title>Error: [^<]*Try again later", html);
        Assert.Contains("about an hour", html);                           // when, in words a person can act on (a tenant COUNT cap: an hour, not five minutes)
        Assert.Contains("choose your files again", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nothing was saved", html);
    }

    // ---- "Back to the form" says what it does ----------------------------------------------------------------

    [Fact]
    public async Task The_way_back_on_a_413_is_the_browsers_Back_button_first_and_a_link_that_says_it_starts_a_blank_form()
    {
        var client = fx.ClientFor(PublicForms.Slug);
        await PublicForms.EnsureSeededAsync(fx);
        var page = await RenderedForm.GetAsync(client, "/register/commercial_registration");
        var body = new string('x', 300 * 1024);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/register/commercial_registration")
        {
            Content = new StringContent("f.legal_name=" + body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        if (page.Cookie.Length > 0) request.Headers.Add("Cookie", page.Cookie);
        var response = await client.SendAsync(request);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Matches("<a href=\"/register/commercial_registration\">Or start a new blank form</a>", html);
        Assert.Contains("browser's Back button", html);
    }

    // ---- the stylesheet ----------------------------------------------------------------

    [Fact]
    public async Task A_disabled_button_keeps_its_muted_look_when_the_pointer_is_over_it()
    {
        var css = await CssAsync();

        Assert.Matches(@"\.button\[disabled\]:hover[^{}]*\.button\[aria-disabled=""true""\]:hover[^{}]*\{[^}]*background:\s*var\(--color-base\)", css);
    }

    [Theory]
    [InlineData(@"\.error-summary\s*>\s*p:last-child\s*\{[^}]*margin-bottom:\s*0")]
    [InlineData(@"\.error-summary \.actions\s*\{[^}]*margin-top:\s*0\.75rem")]
    [InlineData(@"#announce\.notice\s*\{")]
    [InlineData(@"#announce\.notice:empty\s*\{[^}]*display:\s*none")]
    [InlineData(@"dl\.facts\s*\{[^}]*fit-content\(12rem\)")]
    [InlineData(@"dl\.facts dt\s*\{[^}]*overflow-wrap:\s*anywhere")]
    [InlineData(@"dl\.facts dd\s*\{[^}]*overflow-wrap:\s*anywhere")]
    [InlineData(@"\.docs\s*\{")]
    [InlineData(@"\.docs li\s*\{[^}]*border-top")]
    [InlineData(@"\.history\s*\{")]
    [InlineData(@"\.history \.note\s*\{[^}]*border-left")]
    [InlineData(@"\.signin\s*\{[^}]*max-width:\s*26rem")]
    [InlineData(@"h2\[tabindex=""-1""\]:focus")]
    [InlineData(@"\.account \.error-summary\s*\{")]
    public async Task The_shared_stylesheet_carries_what_the_staff_console_asked_to_share(string pattern)
    {
        var css = await CssAsync();

        Assert.True(Regex.IsMatch(css, pattern), $"portico.css has no rule matching {pattern}");
    }

    [Fact]
    public void The_layout_lets_a_page_add_its_own_tags_to_the_head_without_changing_the_public_markup()
    {
        var layout = File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "src", "Portico.Api", "Pages", "Shared", "_Layout.cshtml"));

        Assert.Contains("@RenderSection(\"Head\", required: false)", layout);
        var head = layout[layout.IndexOf("<head>", StringComparison.Ordinal)..layout.IndexOf("</head>", StringComparison.Ordinal)];
        Assert.Contains("@RenderSection(\"Head\"", head);                      // inside <head>, not the body
    }
}
