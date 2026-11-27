// W4.3 (docs/design/surface-business-followups.md), the pages' behaviour items, each written red first:
//   ux 3   an application waiting on the owner (status key needs_info) says so on /account and /account/submissions, with the reference and
//          how to reach the organisation; the test keys on the status, never on the form's label for it
//   ux 10  one word for the submitted date: "Submitted", never "Sent"
//   ux 7   the staff command bar says who is signed in and in which role, on every staff page
// Browser behaviour (focus, reflow, axe) is in tests/e2e; these drive the pages as a browser without script does.
using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class FollowUpListAndBarTests(PorticoFixture fx)
{
    private HttpClient Lake() => fx.ClientFor("lakeforest");

    private static async Task<string> GetHtml(HttpClient c, string path, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        var response = await c.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} answered {(int)response.StatusCode}");
        return await response.Content.ReadAsStringAsync();
    }

    private static string Text(string html) => Collapse(HttpUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, @"<(script|style)\b.*?</\1>", "", RegexOptions.Singleline), "<[^>]+>", " ")));
    private static string Collapse(string s) => Regex.Replace(s.Replace(" ", " "), @"\s+", " ").Trim();

    /// <summary>The notices of the page's main content that carry the needs-more-information sentence, as raw HTML.</summary>
    private static IReadOnlyList<string> NeedsInfoNotices(string html) =>
        Regex.Matches(html, @"<div class=""notice""[^>]*>.*?</div>", RegexOptions.Singleline).Select(m => m.Value)
            .Where(n => n.Contains("We need more information from you.", StringComparison.Ordinal)).ToList();

    private async Task<Guid> AddApplicationAsync(Guid tenantId, Guid businessId, string status, string? reference, string formKey = "commercial_registration")
    {
        await fx.EnsureFormDefinitionAsync(tenantId, formKey);
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitted_at, reference)
            select f.tenant_id, @businessId, f.id, f.version, '{}'::jsonb, @status, timestamptz '2026-03-14 12:00:00+00', @reference
            from form_definition f where f.tenant_id = @tenantId and f.key = @formKey and f.is_active
            returning id
            """, new { tenantId, businessId, status, reference, formKey });
    }

    // ---- ux 3: more information needed ---------------------------------------------------------------------------------------

    [Fact]
    public async Task An_application_waiting_on_the_owner_says_so_with_its_reference_and_how_to_reach_the_organisation_on_both_pages()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("ni"), legalName: "Needs Info LLC");
        var cookie = await BusinessLogin.SignInAsync(Lake(), account);
        await AddApplicationAsync(fx.LakeForestId, account.BusinessId!.Value, "needs_info", "REF-NI-001");
        await AddApplicationAsync(fx.LakeForestId, account.BusinessId!.Value, "submitted", "REF-NI-002");

        foreach (var path in new[] { "/account", "/account/submissions" })
        {
            var html = await GetHtml(Lake(), path, cookie);

            var notice = Assert.Single(NeedsInfoNotices(html));                                // once: for the one row that needs it, inside .notice
            var words = Text(notice);
            Assert.Contains("We cannot finish reviewing this application until we have it.", words);
            Assert.Contains("Contact City of Lake Forest and give your reference, REF-NI-001.", words);
            Assert.Contains("href=\"mailto:economicdevelopment@lakeforestca.gov\"", notice);  // the tenant's own contact, from its branding
            Assert.Contains("href=\"tel:", notice);
            Assert.DoesNotContain("role=\"status\"", notice);                                  // static text: nothing changes while the owner watches
            Assert.DoesNotContain("REF-NI-002", notice);
        }
    }

    [Fact]
    public async Task The_notice_follows_the_status_key_so_a_form_that_renames_the_label_still_gets_it_and_no_other_status_does()
    {
        const string schema = """{"sections":[],"statuses":[{"key":"needs_info","label":"Waiting on you"}]}""";
        var tenant = await PrivateTenant.EnsureAsync(fx, "followcity", schema);
        var account = await fx.SeedBusinessAccountAsync(tenant, BusinessLogin.NewEmail("fc"), legalName: "Follow LLC");
        foreach (var status in new[] { "submitted", "in_review", "accepted", "declined" })
            await AddApplicationAsync(tenant, account.BusinessId!.Value, status, "REF-FC-" + status);
        await AddApplicationAsync(tenant, account.BusinessId!.Value, "needs_info", "REF-FC-needs");
        var client = fx.ClientFor("followcity");
        var cookie = await BusinessLogin.SignInAsync(client, account);

        var html = await GetHtml(client, "/account/submissions", cookie);

        Assert.Contains("Waiting on you", Text(html));                                         // the pill keeps the form's word
        var notice = Assert.Single(NeedsInfoNotices(html));
        Assert.Contains("REF-FC-needs", notice);
        Assert.Equal(1, Regex.Matches(html, "We need more information from you.").Count);     // no other status gets one
    }

    [Fact]
    public async Task A_tenant_with_no_contact_details_gets_a_true_sentence_and_no_invented_link()
    {
        var tenant = await PrivateTenant.EnsureAsync(fx, "nocontactcity");
        var account = await fx.SeedBusinessAccountAsync(tenant, BusinessLogin.NewEmail("nc"), legalName: "No Contact LLC");
        await AddApplicationAsync(tenant, account.BusinessId!.Value, "needs_info", "REF-NC-001");
        var client = fx.ClientFor("nocontactcity");
        var cookie = await BusinessLogin.SignInAsync(client, account);

        var html = await GetHtml(client, "/account", cookie);

        var notice = Assert.Single(NeedsInfoNotices(html));
        Assert.Contains("Contact City of nocontactcity directly.", Text(notice));
        Assert.DoesNotContain("mailto:", notice);
        Assert.DoesNotContain("tel:", notice);
    }

    [Fact]
    public async Task An_older_application_with_no_reference_is_asked_for_by_what_it_is_not_by_a_reference_that_is_not_there()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("nr"), legalName: "No Reference LLC");
        var cookie = await BusinessLogin.SignInAsync(Lake(), account);
        await AddApplicationAsync(fx.LakeForestId, account.BusinessId!.Value, "needs_info", null);

        var html = await GetHtml(Lake(), "/account", cookie);

        var words = Text(Assert.Single(NeedsInfoNotices(html)));
        Assert.Contains("Contact City of Lake Forest and say which application this is.", words);
        Assert.DoesNotContain("your reference", words);
    }

    // ---- ux 10: one word for the submitted date ------------------------------------------------------------------------------

    [Fact]
    public async Task The_date_an_application_was_submitted_is_said_Submitted_never_Sent()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("sd"), legalName: "Submitted Word LLC");
        var cookie = await BusinessLogin.SignInAsync(Lake(), account);
        await AddApplicationAsync(fx.LakeForestId, account.BusinessId!.Value, "submitted", "REF-SD-001");

        foreach (var path in new[] { "/account", "/account/submissions" })
        {
            var html = await GetHtml(Lake(), path, cookie);

            Assert.Contains("Submitted <time datetime=\"2026-03-14\">March 14, 2026</time>", html);
            Assert.DoesNotMatch(@"Sent\s*<time", html);
            Assert.DoesNotContain(">Sent", html);
        }
    }

    [Fact]
    public async Task An_account_with_no_applications_is_told_it_has_not_submitted_any()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("em"), legalName: "Empty Word LLC");
        var cookie = await BusinessLogin.SignInAsync(Lake(), account);

        foreach (var path in new[] { "/account", "/account/submissions" })
        {
            var words = Text(await GetHtml(Lake(), path, cookie));

            Assert.Contains("You have not submitted any applications yet.", words);
            Assert.DoesNotContain("not sent any", words);
        }
    }

    // ---- ux 7: who is signed in, in the staff command bar --------------------------------------------------------------------

    private async Task<(StaffSeed Staff, string Cookie)> StaffAs(string role, string? displayName)
    {
        var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = fx.Factory.Services.GetRequiredService<TotpService>();
        var secret = totp.GenerateSecret();
        var email = $"bar-{Guid.NewGuid():N}@lakeforest.test"[..40];
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@tenantId, @email, @hash, @displayName, @role, @mfa, now()) returning id
            """, new { tenantId = fx.LakeForestId, email, hash = hasher.Hash(PorticoFixture.StaffPassword), displayName = displayName ?? "", role, mfa = totp.ProtectSecret(secret) });
        var staff = new StaffSeed(id, fx.LakeForestId, email, secret);
        return (staff, await StaffLogin.SignInAsync(Lake(), staff));
    }

    /// <summary>The text of the command bar's account line, hidden words included, collapsed.</summary>
    private static string AccountLine(string html)
    {
        var m = Regex.Match(html, @"<p class=""account-name"">(.*?)</p>", RegexOptions.Singleline);
        Assert.True(m.Success, "the command bar has no account line");
        return Text(m.Groups[1].Value);
    }

    [Theory]
    [InlineData("staff_admin", "Ada Admin", "Ada Admin, Administrator")]
    [InlineData("staff_reviewer", "Rae Reviewer", "Rae Reviewer, Reviewer")]
    [InlineData("staff_viewer", "Vic Viewer", "Vic Viewer, Viewer")]
    public async Task Every_staff_page_names_who_is_signed_in_and_their_role_in_words_and_says_the_same_on_all(string role, string name, string expected)
    {
        var (_, cookie) = await StaffAs(role, name);
        var businessId = await fx.SeedBusinessAsync(fx.LakeForestId, "Bar Page LLC", "bar@example.test");

        var seen = new List<string>();
        foreach (var path in new[] { "/staff/submissions", $"/staff/businesses/{businessId}", "/staff/exports" })
            seen.Add(AccountLine(await GetHtml(Lake(), path, cookie)));

        Assert.All(seen, line => Assert.EndsWith(expected, line));
        Assert.Single(seen.Distinct());                                                        // the same string on every page of one session
    }

    [Fact]
    public async Task A_staff_member_with_no_display_name_is_shown_by_email_address()
    {
        var (staff, cookie) = await StaffAs("staff_reviewer", null);

        var line = AccountLine(await GetHtml(Lake(), "/staff/submissions", cookie));

        Assert.EndsWith($"{staff.Email}, Reviewer", line);
    }

    [Fact]
    public async Task A_name_with_markup_in_it_is_shown_as_text()
    {
        var (_, cookie) = await StaffAs("staff_viewer", "<b>Eve</b> & \"Co\"");

        var html = await GetHtml(Lake(), "/staff/submissions", cookie);

        Assert.DoesNotContain("<b>Eve</b>", html);
        Assert.EndsWith("<b>Eve</b> & \"Co\", Viewer", AccountLine(html));
    }
}
