// Two staff pages whose controls front endpoints built elsewhere (W1.1c's claim invitation, W5.1's exports). Each control is OFFERED
// only when the app serves the endpoint behind it (the surface check), so a page never offers something that would answer 404; the
// pages are tested both ways, with the endpoint absent (as on this branch) and present (a stub that maps the same routes).
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffBusinessExportPagesTests(PorticoFixture fx)
{
    /// <summary>Maps the route W5.1 will map, answering nothing useful: only its EXISTENCE is under test. (W1.1c's claim invitation is the
    /// real endpoint on this tree: "served" leaves it in, "not served" takes its module out of the app.)</summary>
    private sealed class ServedStub : IEndpointModule
    {
        public void Map(IEndpointRouteBuilder app) => app.MapPost("/api/staff/exports", () => Results.StatusCode(202));
    }

    private HttpClient Client(bool served, out WebApplicationFactory<Program> factory)
    {
        factory = fx.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            if (served) s.AddSingleton<IEndpointModule, ServedStub>();
            else
                foreach (var d in s.Where(d => d.ServiceType == typeof(IEndpointModule) && d.ImplementationType == typeof(Portico.Api.Features.Staff.ClaimInvitationEndpoints)).ToList())
                    s.Remove(d);
        }));
        return factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
    }

    private async Task<StaffSeed> NewStaffAsync(string role)
    {
        var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = fx.Factory.Services.GetRequiredService<TotpService>();
        var secret = totp.GenerateSecret();
        var email = $"pg-{Guid.NewGuid():N}@lakeforest.test";
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@t, @email, @hash, @email, @role, @mfa, now()) returning id
            """, new { t = fx.LakeForestId, email, hash = hasher.Hash(PorticoFixture.StaffPassword), role, mfa = totp.ProtectSecret(secret) });
        return new StaffSeed(id, fx.LakeForestId, email, secret);
    }

    private async Task<Guid> BusinessAsync(string legalName, string? email, bool claimed = false)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        Guid? account = null;
        if (claimed) account = await db.ExecuteScalarAsync<Guid>("insert into business_account (tenant_id, email, status, email_verified_at) values (@t, @e, 'active', now()) returning id", new { t = fx.LakeForestId, e = BusinessLogin.NewEmail("own") });
        return await db.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, legal_name, contact_email, source, account_id) values (@t, @legalName, @email, 'migration', @account) returning id
            """, new { t = fx.LakeForestId, legalName, email, account });
    }

    private static async Task<(HttpStatusCode Status, string Html, string? Location)> Get(HttpClient c, string path, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        var r = await c.SendAsync(request);
        return (r.StatusCode, await r.Content.ReadAsStringAsync(), r.Headers.Location?.OriginalString);
    }

    // ---- /staff/businesses/{id} -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_business_page_shows_the_record_and_audits_the_read_but_offers_no_invitation_while_the_endpoint_is_not_served()
    {
        var id = await BusinessAsync("Invite Page Bakery", BusinessLogin.NewEmail("owner"));
        using var client = Client(false, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var page = await Get(client, $"/staff/businesses/{id}", admin);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Invite Page Bakery", page.Html);
        Assert.DoesNotContain("Send claim invitation", page.Html);                    // hidden behind the surface check, not shown and failing
        Assert.DoesNotContain("staff-business.js", page.Html);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @id and actor_type = 'staff'", new { id }));
    }

    [Fact]
    public async Task With_the_endpoint_served_a_reviewer_is_offered_the_button_a_viewer_or_a_claimed_or_emailless_record_is_told_why_not()
    {
        var open = await BusinessAsync("Open Invite LLC", BusinessLogin.NewEmail("o"));
        var claimed = await BusinessAsync("Claimed Invite LLC", BusinessLogin.NewEmail("c"), claimed: true);
        var emailless = await BusinessAsync("No Email LLC", null);
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var reviewer = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_reviewer"));
        var viewer = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_viewer"));

        var offered = await Get(client, $"/staff/businesses/{open}", reviewer);
        var viewerSees = await Get(client, $"/staff/businesses/{open}", viewer);
        var claimedSees = await Get(client, $"/staff/businesses/{claimed}", reviewer);
        var emaillessSees = await Get(client, $"/staff/businesses/{emailless}", reviewer);

        Assert.Matches(@"<button[^>]*id=""send-invitation""[^>]*>Send claim invitation</button>", offered.Html);
        Assert.Matches(@"<p[^>]*id=""invite-status""[^>]*role=""status""", offered.Html);     // a live region from the first paint
        Assert.Contains("staff-business.js", offered.Html);
        Assert.DoesNotContain("send-invitation", viewerSees.Html);
        Assert.Contains("Reviewers and administrators can send invitations", viewerSees.Html);
        Assert.DoesNotContain("send-invitation", claimedSees.Html);
        Assert.Contains("already claimed", claimedSees.Html);
        Assert.DoesNotContain("send-invitation", emaillessSees.Html);
        Assert.Contains("no contact email", emaillessSees.Html);
    }

    [Fact]
    public async Task The_business_page_sends_a_signed_out_visitor_to_sign_in_and_another_tenants_or_a_missing_record_is_the_same_404()
    {
        var other = await PrivateTenant.EnsureAsync(fx, "bizpagecity");
        Guid foreign;
        await using (var db = await fx.OpenPrivilegedAsync())
            foreign = await db.ExecuteScalarAsync<Guid>("insert into business (tenant_id, legal_name, source) values (@t, 'Foreign Page LLC', 'migration') returning id", new { t = other });
        using var client = Client(false, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_viewer"));

        var signedOut = await Get(client, $"/staff/businesses/{foreign}", null);
        var theirs = await Get(client, $"/staff/businesses/{foreign}", cookie);
        var absent = await Get(client, $"/staff/businesses/{Guid.NewGuid()}", cookie);

        Assert.Equal(HttpStatusCode.Redirect, signedOut.Status);
        Assert.StartsWith("/staff/sign-in?next=", signedOut.Location);
        Assert.Equal(HttpStatusCode.NotFound, theirs.Status);
        Assert.Equal(HttpStatusCode.NotFound, absent.Status);
        Assert.DoesNotContain("Foreign Page LLC", theirs.Html);
    }

    // ---- /staff/exports -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_exports_page_does_not_exist_until_the_export_endpoint_is_served_so_nothing_offers_what_would_fail()
    {
        using var client = Client(false, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var page = await Get(client, "/staff/exports", admin);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    [Fact]
    public async Task With_the_endpoint_served_an_admin_gets_the_request_form_and_a_viewer_or_reviewer_only_the_list()
    {
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));
        var reviewer = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_reviewer"));

        var adminPage = await Get(client, "/staff/exports", admin);
        var reviewerPage = await Get(client, "/staff/exports", reviewer);

        Assert.Equal(HttpStatusCode.OK, adminPage.Status);
        // W3.3a (W9 surface-export E2): the request is always the one full export, so nobody is asked a question with a single answer.
        Assert.DoesNotContain("<select", adminPage.Html);
        Assert.DoesNotContain("export-scope", adminPage.Html);
        Assert.DoesNotContain("export-format", adminPage.Html);
        Assert.DoesNotContain("What to export", adminPage.Html);
        Assert.DoesNotContain("one choice each", adminPage.Html);
        Assert.Matches(@"<button[^>]*type=""submit""[^>]*>Request export</button>", adminPage.Html);
        Assert.Matches(@"<p[^>]*id=""export-status""[^>]*role=""status""", adminPage.Html);
        Assert.Matches(@"id=""exports"" aria-busy=""true""", adminPage.Html);                // the loading state is on the page from the first paint
        Assert.Single(Regex.Matches(adminPage.Html, "<h1[ >]"));
        Assert.Equal(HttpStatusCode.OK, reviewerPage.Status);
        Assert.DoesNotContain("Request export", reviewerPage.Html);
        Assert.Contains("Only an administrator can request or download", reviewerPage.Html);
    }

    [Fact]
    public async Task The_page_lede_says_what_is_downloaded_spreadsheet_files_in_one_ZIP_and_promises_no_unlimited_requests()
    {
        // W3.3a (W9 surface-export 3.1, E1, E2): the download is ONE ZIP (decision 8), and the lede no longer promises "a spreadsheet file" or
        // that requesting is "always available" (three a day is the limit). What the ROW and the LINK say (Full export (ZIP of two CSV files),
        // Download export (ZIP), "N records" never "rows", the export.zip fallback name) is proven where it is drawn, in a real browser:
        // tests/e2e/staff-exports-script.spec.ts, "a download the API allows is saved as a file". W3.3b item 4 removed the assertions on the
        // script's source text that stood here: they passed for a string anywhere in the file, used or not, and failed on a harmless re-quote.
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var page = await Get(client, "/staff/exports", admin);

        Assert.Matches(@"A full copy of this organisation(?:'|&#x27;)s records, as spreadsheet files \(CSV\) in one ZIP download\. It is yours to keep\.", page.Html);
        Assert.DoesNotContain("always available", page.Html);
        Assert.DoesNotContain("a spreadsheet file", page.Html);
    }

    [Fact]
    public async Task Every_role_sees_the_What_you_will_get_card_in_the_server_rendered_page_so_it_is_there_with_script_off()
    {
        // W3.3b item 2 (W9 surface-export E2, E9, 9b-3): the card that says what the download holds is static text in the page as served, for
        // every role, outside the parts only the script reveals (the hidden form and list) and outside <noscript>. So with JavaScript off a
        // reader still learns what an export holds. The browser half (script on) is tests/e2e/flows/f5-full-export.spec.ts.
        using var client = Client(true, out var factory);
        await using var _ = factory;

        foreach (var role in new[] { "staff_admin", "staff_reviewer", "staff_viewer" })
        {
            var page = await Get(client, "/staff/exports", await StaffLogin.SignInAsync(client, await NewStaffAsync(role)));
            Assert.Equal(HttpStatusCode.OK, page.Status);

            var card = Regex.Match(page.Html, @"<section class=""card""[^>]*aria-labelledby=""export-contents-heading""[^>]*>([\s\S]*?)</section>");
            Assert.True(card.Success, $"{role}: no What you will get card in the served page");
            // Inline tags (strong, code, em) go without a trace, so "<strong>one ZIP file</strong>." reads "one ZIP file."; block tags become a space.
            var inlineGone = Regex.Replace(card.Groups[1].Value, @"</?(?:strong|code|em)>", "");
            var text = WebUtility.HtmlDecode(Regex.Replace(inlineGone, @"<[^>]+>", " "));
            text = Regex.Replace(text, @"\s+", " ");
            Assert.Matches(@"<h2 id=""export-contents-heading"">What you will get</h2>", card.Groups[1].Value);
            foreach (var words in new[]
            {
                "You download one ZIP file.", "three spreadsheet files (CSV)", "Dates and times in them are in UTC.",
                "businesses.csv.", "category code (NAICS)", "submissions.csv.", "all the answers given, together in one column",
                "manifest.csv.", "Not included.", "uploaded documents", "Keep it safe.", "one hour after it is ready",
            })
                Assert.Contains(words, text);
            Assert.DoesNotMatch(@"\b[35] (?:times|exports|a day)\b", text);   // the limits are configuration; the page never prints them

            // Outside everything script-dependent: not inside <noscript>, not inside an element that starts hidden.
            var before = page.Html[..card.Index];
            Assert.Equal(Regex.Matches(before, "<noscript").Count, Regex.Matches(before, "</noscript>").Count);
            Assert.DoesNotMatch(@"<section class=""card""[^>]*\shidden[\s>]", card.Value);
            Assert.True(page.Html.IndexOf("id=\"exports-section\"", StringComparison.Ordinal) > card.Index + card.Length,
                $"{role}: the card must not sit inside the list section the script reveals");
            var form = page.Html.IndexOf("id=\"export-form\"", StringComparison.Ordinal);
            Assert.True(form < 0 || form > card.Index + card.Length, $"{role}: the card comes before the request form, not inside it");
        }
    }

    [Fact]
    public async Task The_exports_page_sends_a_signed_out_visitor_to_sign_in()
    {
        using var client = Client(true, out var factory);
        await using var _ = factory;

        var page = await Get(client, "/staff/exports", null);

        Assert.Equal(HttpStatusCode.Redirect, page.Status);
        Assert.StartsWith("/staff/sign-in?next=", page.Location);
    }

    // ---- W3.2 round 1: item 6, every staff page signs out; item 7, a way to the new pages; item 13, no dead form with script off -------------

    [Fact]
    public async Task Every_staff_page_loads_the_shared_sign_out_script_and_the_queue_script_no_longer_carries_it()
    {
        var business = await BusinessAsync("Sign Out Page LLC", BusinessLogin.NewEmail("so"));
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        foreach (var path in new[] { "/staff/submissions", $"/staff/businesses/{business}", "/staff/exports" })
        {
            var page = await Get(client, path, admin);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains("id=\"sign-out\"", page.Html);
            var src = Regex.Match(page.Html, @"<script src=""(/assets/staff-signout\.js\?v=[0-9a-f]+)""").Groups[1].Value;
            Assert.True(src.Length > 0, $"{path} does not load the sign-out script");
        }
        var script = await client.GetStringAsync("/assets/staff-signout.js");
        Assert.Contains("/api/auth/staff/logout", script);
        Assert.Contains("aria-disabled", script);                                              // a busy button keeps focus
        Assert.DoesNotContain("/api/auth/staff/logout", await client.GetStringAsync("/assets/staff.js"));
    }

    [Fact]
    public async Task The_rail_offers_Data_export_only_where_the_export_page_exists()
    {
        using var served = Client(true, out var servedFactory);
        await using var _1 = servedFactory;
        using var unserved = Client(false, out var unservedFactory);
        await using var _2 = unservedFactory;
        var staff = await NewStaffAsync("staff_viewer");

        var withExport = await Get(served, "/staff/submissions", await StaffLogin.SignInAsync(served, staff));
        var without = await Get(unserved, "/staff/submissions", await StaffLogin.SignInAsync(unserved, staff));

        Assert.Matches(@"<a[^>]*href=""/staff/exports""[^>]*>\s*Data export\s*</a>", withExport.Html);
        Assert.DoesNotContain("/staff/exports", without.Html);                                 // a link to a page that would be a 404 is not offered
    }

    [Fact]
    public async Task With_script_off_the_exports_page_says_it_needs_script_and_shows_no_dead_form_and_no_endless_loading_line()
    {
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var page = await Get(client, "/staff/exports", admin);

        Assert.Matches(@"<noscript>[\s\S]*needs JavaScript", page.Html);
        Assert.Matches(@"<form id=""export-form""[^>]*\shidden[\s>]", page.Html);              // the script reveals it; without script it is not there to fail
        Assert.Matches(@"<section[^>]*id=""exports-section""[^>]*\shidden[\s>]", page.Html);   // nor a "Loading exports…" that never ends
    }

    // ---- W3.2 round 1: item 27, the staff business page GET writes an audit row, so it is origin-checked and counted ------------------------

    [Fact]
    public async Task The_staff_business_page_read_from_another_site_is_refused_before_it_audits_and_the_staff_limiter_counts_it()
    {
        var business = await BusinessAsync("Audited Read LLC", BusinessLogin.NewEmail("ar"));
        var limited = fx.Factory.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?> { ["Limits:StaffRequestsPerMinute"] = "2" })));
        using var client = limited.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_viewer"));
        async Task<int> Reads() { await using var db = await fx.OpenPrivilegedAsync(); return await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @business", new { business }); }

        using (var foreign = new HttpRequestMessage(HttpMethod.Get, $"/staff/businesses/{business}"))
        {
            foreign.Headers.Add("Cookie", cookie);
            foreign.Headers.Add("Sec-Fetch-Site", "cross-site");
            var refused = await client.SendAsync(foreign);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        Assert.Equal(0, await Reads());                                                        // refused before anything was read or audited

        var first = await Get(client, $"/staff/businesses/{business}", cookie);
        var second = await Get(client, $"/staff/businesses/{business}", cookie);
        var third = await Get(client, $"/staff/businesses/{business}", cookie);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.Status);                            // the ceiling the API routes have, on the page that writes the same row
        Assert.Equal(2, await Reads());
    }

    // ---- W3.2 round 2, before-merge item 4: the export page is reached by the rail, which marks where you are ------------------------------

    [Fact]
    public async Task The_rail_offers_Data_export_from_the_queue_and_marks_it_current_on_the_export_page()
    {
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var queue = await Get(client, "/staff/submissions", admin);
        var exports = await Get(client, "/staff/exports", admin);

        Assert.Matches(@"<a class=""rail-link"" href=""/staff/exports""\s*>Data export</a>", queue.Html);                        // offered, not current, on the queue
        Assert.Matches(@"<a class=""rail-link"" href=""/staff/exports"" aria-current=""page"">Data export</a>", exports.Html);   // current on its own page (what the f5 e2e asserts in a browser)
    }

    // ---- W3.2 round 2, before-merge item 3: a link from an email or chat is refused with words, not a blank page -------------------------------

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]                                           // a sibling tenant's page
    [InlineData("Origin", "https://othercity.portico.test")]
    public async Task A_staff_business_link_opened_from_another_site_says_so_and_points_to_the_console_with_no_record_read_and_no_audit_row(string header, string value)
    {
        var business = await BusinessAsync("Foreign Link LLC", BusinessLogin.NewEmail("fl"));
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_reviewer"));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/staff/businesses/{business}");
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add(header, value);
        var response = await client.SendAsync(request);
        var html = await response.Content.ReadAsStringAsync();
        var words = System.Web.HttpUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, @"<(script|style)\b.*?</\1>", "", RegexOptions.Singleline), "<[^>]+>", " "));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);                          // still a refusal ...
        Assert.Matches(@"<title>[^<]+</title>", html);                                        // ... that has a title,
        Assert.Matches(@"<h1[^>]*>[^<]+</h1>", html);                                         // a heading,
        Assert.Contains("This link was opened from another site, so it was not followed. Open the console and go to the record from the list.",
            Regex.Replace(words, @"\s+", " "));                                               // a plain sentence,
        Assert.Matches(@"<a [^>]*href=""/staff/submissions""", html);                         // and the way on
        Assert.DoesNotContain("Foreign Link LLC", html);                                      // nothing of the record
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @business", new { business }));
    }

    [Fact]
    public async Task The_foreign_link_page_is_the_same_for_a_visitor_who_is_not_signed_in_and_reveals_nothing()
    {
        var business = await BusinessAsync("Signed Out Link LLC", BusinessLogin.NewEmail("so"));
        using var client = Client(true, out var factory);
        await using var _ = factory;

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/staff/businesses/{business}");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var response = await client.SendAsync(request);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("This link was opened from another site", html);
        Assert.DoesNotContain("Signed Out Link LLC", html);
    }
}
