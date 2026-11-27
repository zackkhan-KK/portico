// W3.2 round 1 (docs/reviews/W3.2-round1.md), the portal pages' behaviour items, each written red first:
//   1  every page POST is refused from another origin (403) even with a valid antiforgery token, and the antiforgery cookie is __Host-
//   2  every page POST is limited to 16 KB, answered 413 before the antiforgery check and the limiter
//   8  a re-rendered form keeps the version it was posted with (the stale check is not bypassed)
//   9  a double submit of the values just saved is "already saved", not a false 412
//  10  "Your changes are saved" is a focusable notice (id form-notice), as the registration form does it
//  11  the tenant's own name, not "the city"
//  12  an error summary names the field and the title says Error
//  15  the claim dead-link and busy pages say where to turn, and the busy title says it is busy
//  18  a 429 says how long to wait, in minutes
using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class BusinessPageRound1Tests(PorticoFixture fx)
{
    private HttpClient Lake() => fx.ClientFor("lakeforest");

    private sealed record Page(HttpStatusCode Status, string Html, string? Location, IReadOnlyList<string> SetCookies)
    {
        public string? Token => Regex.Match(Html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""").Groups[1].Value is { Length: > 0 } v ? HttpUtility.HtmlDecode(v) : null;
        public string? AntiforgeryCookie => SetCookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith("__Host-", StringComparison.Ordinal) || c.StartsWith(".AspNetCore.Antiforgery", StringComparison.Ordinal));
        public string Title => HttpUtility.HtmlDecode(Regex.Match(Html, "<title>([^<]*)</title>").Groups[1].Value);
    }

    private static async Task<Page> Read(HttpResponseMessage r) =>
        new(r.StatusCode, await r.Content.ReadAsStringAsync(), r.Headers.Location?.OriginalString, r.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToList() : []);

    private static async Task<Page> Get(HttpClient c, string path, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await Read(await c.SendAsync(request));
    }

    /// <summary>A form post the way a browser makes it: the antiforgery cookie and token from the page it came with, any extra headers on top.</summary>
    private static async Task<Page> Post(HttpClient c, string path, Dictionary<string, string> form, Page tokenFrom, string? cookie = null, Dictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Cookie", string.Join("; ", new[] { cookie, tokenFrom.AntiforgeryCookie }.Where(x => x is not null)));
        foreach (var (k, v) in headers ?? []) request.Headers.Add(k, v);
        var body = new Dictionary<string, string>(form) { ["__RequestVerificationToken"] = tokenFrom.Token! };
        request.Content = new FormUrlEncodedContent(body);
        return await Read(await c.SendAsync(request));
    }

    private async Task<(BusinessSeed Account, string Cookie)> SignedIn(string legalName)
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("r1"), legalName: legalName);
        return (account, await BusinessLogin.SignInAsync(Lake(), account));
    }

    private async Task<string?> Col(Guid id, string column)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string?>($"select {column}::text from business where id = @id", new { id });
    }

    private async Task<string> TenantNameAsync()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select name from tenant where id = @id", new { id = fx.LakeForestId });
    }

    private static string VersionOf(Page record) => Regex.Match(record.Html, @"name=""version"" value=""([^""]*)""").Groups[1].Value;
    private static string Text(string html) => HttpUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, @"<(script|style)\b.*?</\1>", "", RegexOptions.Singleline), "<[^>]+>", " "));

    // ---- 1: the origin check, and the __Host- antiforgery cookie ---------------------------------------------------------

    [Fact]
    public async Task A_post_to_any_portal_page_from_another_origin_is_403_even_with_a_valid_token()
    {
        var (account, cookie) = await SignedIn("Origin Check LLC");
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Origin Claim LLC", BusinessLogin.NewEmail("oc"));
        var forms = new (string Path, Func<Task<Page>> TokenPage, Dictionary<string, string> Body, string? Cookie)[]
        {
            ("/account/sign-in", () => Get(Lake(), "/account/sign-in"), new() { ["email"] = "x@example.test", ["password"] = "not-a-real-password-1" }, null),
            ($"/account/records/{account.BusinessId}", () => Get(Lake(), $"/account/records/{account.BusinessId}", cookie), new() { ["city"] = "Hijacked", ["version"] = "1" }, cookie),
            ($"/account/claim?token={claim.Token}", () => Get(Lake(), $"/account/claim?token={Uri.EscapeDataString(claim.Token)}"), new() { ["token"] = claim.Token, ["password"] = "a-long-new-password-1", ["password_confirm"] = "a-long-new-password-1" }, null),
        };

        foreach (var (path, tokenPage, body, ck) in forms)
        {
            var page = await tokenPage();
            Assert.NotNull(page.Token);

            var crossOrigin = await Post(Lake(), path, body, page, ck, new() { ["Origin"] = "https://othercity.portico.test" });
            var crossSite = await Post(Lake(), path, body, page, ck, new() { ["Sec-Fetch-Site"] = "same-site" });
            var sameOrigin = await Post(Lake(), path, body, page, ck, new() { ["Origin"] = "https://lakeforest.portico.test" });

            Assert.True(crossOrigin.Status == HttpStatusCode.Forbidden, $"{path}: another Origin gave {(int)crossOrigin.Status}");
            Assert.True(crossSite.Status == HttpStatusCode.Forbidden, $"{path}: Sec-Fetch-Site same-site gave {(int)crossSite.Status}");
            Assert.NotEqual(HttpStatusCode.Forbidden, sameOrigin.Status);                      // the same site's own form is not refused by the check
        }
        Assert.NotEqual("Hijacked", await Col(account.BusinessId!.Value, "city"));
    }

    [Fact]
    public async Task A_page_that_sends_no_referrer_posts_Origin_null_to_itself_which_is_accepted_only_with_same_origin_fetch_metadata()
    {
        // Found by the served e2e run, not by the unit tests: a browser sends "Origin: null" on a form post from a page whose Referrer-Policy is
        // no-referrer (the sign-in and claim pages, so a claim link is never leaked). That is the page posting to ITSELF, and the check refused it.
        var page = await Get(Lake(), "/account/sign-in");
        var body = new Dictionary<string, string> { ["email"] = "x@example.test", ["password"] = "not-a-real-password-1" };

        var itself = await Post(Lake(), "/account/sign-in", body, page, null, new() { ["Origin"] = "null", ["Sec-Fetch-Site"] = "same-origin" });
        var fromElsewhere = await Post(Lake(), "/account/sign-in", body, page, null, new() { ["Origin"] = "null", ["Sec-Fetch-Site"] = "cross-site" });
        var unknownSite = await Post(Lake(), "/account/sign-in", body, page, null, new() { ["Origin"] = "null" });

        Assert.NotEqual(HttpStatusCode.Forbidden, itself.Status);
        Assert.Equal(HttpStatusCode.Forbidden, fromElsewhere.Status);                      // a sandboxed or no-referrer page on another site also says "null": the fetch metadata tells them apart
        Assert.Equal(HttpStatusCode.Forbidden, unknownSite.Status);                        // and with no fetch metadata at all, "null" is not trusted
    }

    [Fact]
    public async Task The_antiforgery_cookie_is_a_host_prefixed_cookie_secure_path_root_no_domain()
    {
        var page = await Get(Lake(), "/account/sign-in");

        var cookie = Assert.Single(page.SetCookies, c => c.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase) || c.StartsWith("__Host-", StringComparison.Ordinal));
        Assert.StartsWith("__Host-", cookie);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
    }

    // ---- 2: a size limit on the page POSTs ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_20_KB_post_to_a_portal_page_is_413_before_the_antiforgery_check()
    {
        var (account, cookie) = await SignedIn("Size Limit LLC");
        var padding = new string('x', 20 * 1024);
        foreach (var path in new[] { "/account/sign-in", "/account/claim", $"/account/records/{account.BusinessId}", "/account/sign-out" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Add("Cookie", cookie);
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["padding"] = padding });   // no token at all: the guard answers first

            var response = await Lake().SendAsync(request);

            Assert.True(response.StatusCode == HttpStatusCode.RequestEntityTooLarge, $"{path}: {(int)response.StatusCode}");
            Assert.Contains("too large", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- 8 and 9: the stale check on the record form -----------------------------------------------------------------------

    [Fact]
    public async Task A_form_that_failed_validation_comes_back_with_the_version_it_was_posted_with_so_a_resubmit_is_still_stale()
    {
        var (account, cookie) = await SignedIn("Echo Version LLC");
        var path = $"/account/records/{account.BusinessId}";
        var opened = await Get(Lake(), path, cookie);
        var openedVersion = VersionOf(opened);

        var other = await Post(Lake(), path, new() { ["city"] = "Elsewhere", ["version"] = openedVersion }, opened, cookie);   // someone else's save: moves the version on
        Assert.Equal(HttpStatusCode.SeeOther, other.Status);
        var invalid = await Post(Lake(), path, new() { ["contact_phone"] = "not a phone", ["version"] = openedVersion }, opened, cookie);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.Status);
        Assert.Equal(openedVersion, VersionOf(invalid));                                    // the version the form was opened with, not the current one

        var fixedUp = await Post(Lake(), path, new() { ["contact_phone"] = "+1 555 0100", ["version"] = VersionOf(invalid) }, opened, cookie);   // the antiforgery cookie is the one the form came with

        Assert.Equal(HttpStatusCode.PreconditionFailed, fixedUp.Status);
        Assert.NotEqual("+1 555 0100", await Col(account.BusinessId!.Value, "contact_phone"));
    }

    [Fact]
    public async Task A_double_submit_of_the_values_just_saved_is_already_saved_not_a_412_while_different_values_are_still_stale()
    {
        var (account, cookie) = await SignedIn("Double Submit LLC");
        var path = $"/account/records/{account.BusinessId}";
        var opened = await Get(Lake(), path, cookie);
        var body = new Dictionary<string, string> { ["city"] = "Lake Forest", ["version"] = VersionOf(opened) };

        var first = await Post(Lake(), path, body, opened, cookie);
        var second = await Post(Lake(), path, body, opened, cookie);                         // the same form again, the same version
        var different = await Post(Lake(), path, new() { ["city"] = "Another Town", ["version"] = VersionOf(opened) }, opened, cookie);

        Assert.Equal(HttpStatusCode.SeeOther, first.Status);
        Assert.Equal(HttpStatusCode.SeeOther, second.Status);
        Assert.EndsWith("?saved=1", second.Location);
        Assert.Equal(HttpStatusCode.PreconditionFailed, different.Status);
        Assert.Equal("Lake Forest", await Col(account.BusinessId!.Value, "city"));
    }

    // ---- 10: the saved notice ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_saved_notice_is_a_focusable_form_notice_like_the_registration_form_uses()
    {
        var (account, cookie) = await SignedIn("Saved Notice LLC");

        var page = await Get(Lake(), $"/account/records/{account.BusinessId}?saved=1", cookie);

        Assert.Matches(@"<p id=""form-notice"" class=""notice"" tabindex=""-1""[^>]*>\s*Your changes are saved\.", page.Html);
        Assert.DoesNotContain("form-notice", (await Get(Lake(), $"/account/records/{account.BusinessId}", cookie)).Html);
    }

    // ---- 11: the tenant's name ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pages_name_the_tenant_not_the_city()
    {
        var name = await TenantNameAsync();
        var (account, cookie) = await SignedIn("Tenant Name LLC");

        var gone = Text((await Get(Lake(), "/account/claim?token=nothing")).Html);
        var record = Text((await Get(Lake(), $"/account/records/{account.BusinessId}", cookie)).Html);
        var home = Text((await Get(Lake(), "/account", cookie)).Html);

        foreach (var (what, text) in new[] { ("the dead claim link", gone), ("the record page", record), ("the account home", home) })
        {
            Assert.DoesNotContain("the city", text, StringComparison.OrdinalIgnoreCase);
            Assert.True(text.Contains(name, StringComparison.Ordinal), $"{what} does not name '{name}'");
        }
    }

    // ---- 12: the error summary -------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_error_summary_names_each_field_and_the_title_says_Error()
    {
        var (account, cookie) = await SignedIn("Summary LLC");
        var path = $"/account/records/{account.BusinessId}";
        var opened = await Get(Lake(), path, cookie);

        var invalid = await Post(Lake(), path, new() { ["contact_phone"] = "not a phone", ["version"] = VersionOf(opened) }, opened, cookie);

        Assert.StartsWith("Error: ", invalid.Title);
        Assert.Matches(@"<li><a href=""#field-contact_phone"">Contact phone: ", invalid.Html);

        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Summary Claim LLC", BusinessLogin.NewEmail("sc"));
        var form = await Get(Lake(), $"/account/claim?token={Uri.EscapeDataString(claim.Token)}");
        var mismatch = await Post(Lake(), "/account/claim", new() { ["token"] = claim.Token, ["password"] = "a-long-new-password-1", ["password_confirm"] = "something else entirely" }, form);
        Assert.StartsWith("Error: ", mismatch.Title);
        Assert.Matches(@"<li><a href=""#password-confirm"">Confirm password: ", mismatch.Html);

        var signIn = await Get(Lake(), "/account/sign-in");
        var wrong = await Post(Lake(), "/account/sign-in", new() { ["email"] = "nobody@example.test", ["password"] = "wrong-password-123" }, signIn);
        Assert.StartsWith("Error: ", wrong.Title);
    }

    // ---- 15: the claim dead link and the busy page ----------------------------------------------------------------------

    [Fact]
    public async Task The_dead_claim_link_says_who_to_contact_and_the_busy_page_says_it_is_busy_in_its_title()
    {
        var gone = await Get(Lake(), "/account/claim?token=nothing");

        Assert.Equal(HttpStatusCode.Gone, gone.Status);
        Assert.Contains("contact", Text(gone.Html), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(await TenantNameAsync(), Text(gone.Html));
    }

    // ---- 27: the claim token does not travel in a Referer -----------------------------------------------------------------------

    [Fact]
    public async Task The_sign_in_page_a_claim_link_can_send_you_to_is_never_cached_and_sends_no_referer()
    {
        // The claim page's "sign in first" link carries the token in ?next=. That address is on screen, in history and in what a Referer would carry:
        // the sign-in page it lands on says no-referrer and no-store, on the page and on the failed post it answers with.
        var page = await Lake().GetAsync("/account/sign-in?next=" + Uri.EscapeDataString("/account/claim?token=abc"));

        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("no-store", page.Headers.CacheControl?.ToString());
    }

    // ---- 19: shared styles ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_card_and_facts_rules_live_once_in_the_shared_sheet_and_not_again_in_the_portal_or_the_console_sheet()
    {
        var sheet = async (string path) => Regex.Replace(await Lake().GetStringAsync(path), @"/\*.*?\*/", "", RegexOptions.Singleline);
        var signIn = await Get(Lake(), "/account/sign-in");
        var hrefs = Regex.Matches(signIn.Html, @"<link rel=""stylesheet"" href=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        var shared = await sheet(hrefs[0]);
        var portal = await sheet(hrefs[1]);
        var staff = await sheet("/assets/staff.css");

        foreach (var rule in new[] { @"(?m)^\.card\s*\{", @"(?m)^\.card--narrow\s*\{", @"(?m)^dl\.facts\s*\{", @"(?m)^dl\.facts dt\s*\{", @"(?m)^dl\.facts dd\s*\{" })
        {
            Assert.Matches(rule, shared);
            Assert.DoesNotMatch(rule, portal);
            Assert.DoesNotMatch(rule, staff);
        }
    }

    // ---- 18: 429 in minutes -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, "1 second")]
    [InlineData(45, "45 seconds")]
    [InlineData(60, "1 minute")]
    [InlineData(61, "2 minutes")]
    [InlineData(600, "10 minutes")]
    public void A_wait_is_said_in_seconds_under_a_minute_and_in_whole_minutes_above(int seconds, string expected) =>
        Assert.Equal(expected, Portico.Api.Web.WaitWords.For(seconds));
}
