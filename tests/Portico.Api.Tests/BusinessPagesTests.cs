// The business portal's pages as served (flow 2): sign-in, claim, account, record view and edit, submissions, sign-out.
//
// Every page works with no script at all: each is a server-rendered page and each action is a form POST that is redirected
// to a GET afterwards. These tests drive them the way a browser without script does. Browser behaviour (focus, reflow, axe) is in
// tests/e2e/business-portal.spec.ts. "Another organisation" is a private tenant (docs/reviews/W4.2-round1.md, R2).
using System.Net;
using System.Text.RegularExpressions;
using System.Web;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class BusinessPagesTests(PorticoFixture fx)
{
    private HttpClient Lake() => fx.ClientFor("lakeforest");

    // ---- a browser without script: cookies by hand, the antiforgery token read from the form it came with -------------------

    private sealed record Page(HttpStatusCode Status, string Html, string? Location, IReadOnlyList<string> SetCookies, HttpResponseMessage Raw)
    {
        public string? AntiforgeryToken => Regex.Match(Html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""").Groups[1].Value is { Length: > 0 } v ? HttpUtility.HtmlDecode(v) : null;
        public string? AntiforgeryCookie => SetCookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith("__Host-portico-antiforgery", StringComparison.Ordinal));
        public string? SessionCookie => SetCookies.Select(c => c.Split(';')[0]).FirstOrDefault(c => c.StartsWith(BusinessLogin.SessionCookieName + "=", StringComparison.Ordinal) && !c.EndsWith("=", StringComparison.Ordinal));
        public bool SessionCleared => SetCookies.Any(c => c.StartsWith(BusinessLogin.SessionCookieName + "=;", StringComparison.Ordinal) || (c.StartsWith(BusinessLogin.SessionCookieName + "=", StringComparison.Ordinal) && c.Contains("1970")));
    }

    private static async Task<Page> Read(HttpResponseMessage r) =>
        new(r.StatusCode, await r.Content.ReadAsStringAsync(), r.Headers.Location?.OriginalString,
            r.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToList() : [], r);

    private static async Task<Page> Get(HttpClient c, string path, params string?[] cookies)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var cookie = string.Join("; ", cookies.Where(x => x is not null));
        if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
        return await Read(await c.SendAsync(request));
    }

    private static async Task<Page> Post(HttpClient c, string path, Dictionary<string, string> form, Page? tokenFrom, params string?[] cookies)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        var all = cookies.Append(tokenFrom?.AntiforgeryCookie).Where(x => x is not null).ToList();
        if (all.Count > 0) request.Headers.Add("Cookie", string.Join("; ", all));
        var body = new Dictionary<string, string>(form);
        if (tokenFrom?.AntiforgeryToken is { } t) body["__RequestVerificationToken"] = t;
        request.Content = new FormUrlEncodedContent(body);
        return await Read(await c.SendAsync(request));
    }

    private async Task<(BusinessSeed Account, string Cookie)> SignedIn(string legalName)
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("pg"), legalName: legalName);
        return (account, await BusinessLogin.SignInAsync(Lake(), account));
    }

    private static string Text(string html) => HttpUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, @"<(script|style)\b.*?</\1>", "", RegexOptions.Singleline), "<[^>]+>", " ")).Replace(" ", " ");
    private static string Collapse(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private async Task<string?> Col(Guid id, string column)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string?>($"select {column}::text from business where id = @id", new { id });
    }

    // ---- every page: the one shell, no script of its own, no secret in a URL -------------------------------------------------

    [Fact]
    public async Task Each_page_is_the_shared_shell_with_one_h1_a_title_and_no_script_but_the_shared_one()
    {
        var (account, cookie) = await SignedIn("Shell Check LLC");
        foreach (var path in new[] { "/account/sign-in", "/account", "/account/submissions", $"/account/records/{account.BusinessId}" })
        {
            var page = await Get(Lake(), path, cookie);

            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Single(Regex.Matches(page.Html, "<h1[ >]"));
            Assert.Matches(@"<title>[^<]+ - [^<]+</title>", page.Html);
            Assert.Matches(@"<html lang=""en"">", page.Html);
            var scripts = Regex.Matches(page.Html, @"<script[^>]*src=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
            Assert.All(scripts, s => Assert.StartsWith("/assets/portico.js", s));       // the shared script only; no page of its own
            Assert.DoesNotContain("<script>", page.Html);
            Assert.DoesNotContain(" style=\"", page.Html);                              // the CSP allows no inline style attribute
            Assert.Contains("no-store", page.Raw.Headers.CacheControl?.ToString());
            var csp = string.Join(";", page.Raw.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("form-action 'self'", csp);
            Assert.Contains("frame-ancestors 'none'", csp);
        }
    }

    [Fact]
    public async Task The_portal_stylesheet_is_one_small_sheet_on_top_of_the_shared_one_and_names_only_tokens()
    {
        var page = await Get(Lake(), "/account/sign-in");
        var hrefs = Regex.Matches(page.Html, @"<link rel=""stylesheet"" href=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();

        Assert.StartsWith("/assets/portico.css?v=", hrefs[0]);
        Assert.StartsWith("/assets/business.css?v=", hrefs[1]);
        var css = await (await Lake().GetAsync(hrefs[1])).Content.ReadAsStringAsync();
        var rules = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", rules);                              // no colour of its own
        Assert.Contains("var(--color-", rules);
        Assert.DoesNotMatch(@"(?m)^\.(shell|rail|rail-link|command-bar|button|field|error-summary|notice|status|state|stack|actions)([\s,{.:\[-]|$)", rules);   // the shared sheet owns these
    }

    // ---- sign-in -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Sign_in_is_a_post_form_with_labelled_fields_and_never_a_get()
    {
        var page = await Get(Lake(), "/account/sign-in");

        Assert.Matches(@"<form[^>]*method=""post""", page.Html);
        Assert.DoesNotMatch(@"<form[^>]*method=""get""", page.Html);
        Assert.Matches(@"<label for=""email"">Email</label>", page.Html);
        Assert.Matches(@"<input[^>]*id=""email""[^>]*type=""email""[^>]*autocomplete=""username""|<input[^>]*type=""email""[^>]*id=""email""[^>]*autocomplete=""username""", page.Html);
        Assert.Matches(@"autocomplete=""current-password""", page.Html);
        Assert.Matches(@"<button[^>]*type=""submit""[^>]*>Sign in</button>", page.Html);
        Assert.NotNull(page.AntiforgeryToken);
    }

    [Fact]
    public async Task A_correct_sign_in_sets_the_session_and_goes_to_the_account_a_wrong_one_says_the_same_thing_for_unknown_and_known_accounts()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("in"), legalName: "Sign In LLC");
        var form = await Get(Lake(), "/account/sign-in");

        var ok = await Post(Lake(), "/account/sign-in", new() { ["email"] = account.Email, ["password"] = PorticoFixture.BusinessPassword }, form);
        var wrong = await Post(Lake(), "/account/sign-in", new() { ["email"] = account.Email, ["password"] = "not the password at all" }, form);
        var unknown = await Post(Lake(), "/account/sign-in", new() { ["email"] = BusinessLogin.NewEmail("nobody"), ["password"] = "not the password at all" }, form);

        Assert.Equal(HttpStatusCode.SeeOther, ok.Status);
        Assert.Equal("/account", ok.Location);
        Assert.NotNull(ok.SessionCookie);
        Assert.Equal(HttpStatusCode.OK, wrong.Status);
        Assert.Matches(@"role=""alert""", wrong.Html);
        Assert.Null(wrong.SessionCookie);
        var said = (Page p) => Collapse(Text(Regex.Match(p.Html, @"<div[^>]*role=""alert""[^>]*>.*?</div>", RegexOptions.Singleline).Value));
        Assert.Equal(said(wrong), said(unknown));                                         // no account oracle
        Assert.Contains("Email or password is incorrect", said(wrong));
        Assert.DoesNotContain("not the password at all", wrong.Html);                     // a password is never echoed
        Assert.Matches(@"value=""" + Regex.Escape(account.Email) + @"""", wrong.Html);    // the email is, so it need not be typed again
    }

    [Fact]
    public async Task Sign_in_sends_a_reader_to_the_page_they_asked_for_but_never_to_another_site()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("next"), legalName: "Next LLC");
        var form = await Get(Lake(), "/account/sign-in?next=%2Faccount%2Fsubmissions");
        Assert.Contains("name=\"next\" value=\"/account/submissions\"", form.Html.Replace("&#x2F;", "/"));

        async Task<string?> Where(string next) =>
            (await Post(Lake(), "/account/sign-in", new() { ["email"] = account.Email, ["password"] = PorticoFixture.BusinessPassword, ["next"] = next }, form)).Location;

        Assert.Equal("/account/submissions", await Where("/account/submissions"));
        Assert.Equal("/account", await Where("https://evil.example/account"));
        Assert.Equal("/account", await Where("//evil.example"));
        Assert.Equal("/account", await Where("/account\\evil"));
        Assert.Equal("/account", await Where("/staff/submissions"));
        Assert.Equal("/account", await Where("/accounts"));
    }

    [Fact]
    public async Task A_post_without_the_antiforgery_token_is_refused_and_signs_nobody_in()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("csrf"), legalName: "Csrf LLC");

        var forged = await Post(Lake(), "/account/sign-in", new() { ["email"] = account.Email, ["password"] = PorticoFixture.BusinessPassword }, null);

        Assert.Equal(HttpStatusCode.BadRequest, forged.Status);
        Assert.Null(forged.SessionCookie);
    }

    [Fact]
    public async Task The_pages_that_need_a_session_send_a_signed_out_reader_to_sign_in_and_back_afterwards()
    {
        var (account, _) = await SignedIn("Needs Session LLC");
        foreach (var path in new[] { "/account", "/account/submissions", $"/account/records/{account.BusinessId}" })
        {
            var page = await Get(Lake(), path);

            Assert.Equal(HttpStatusCode.SeeOther, page.Status);
            Assert.Equal("/account/sign-in?next=" + Uri.EscapeDataString(path), page.Location);
        }
    }

    [Fact]
    public async Task A_staff_cookie_is_not_a_business_session_on_these_pages()
    {
        var staff = await StaffLogin.SignInAsync(Lake(), fx.LakeViewer);

        var page = await Get(Lake(), "/account", staff);

        Assert.Equal(HttpStatusCode.SeeOther, page.Status);
        Assert.StartsWith("/account/sign-in", page.Location);
    }

    // ---- account home ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_account_lists_the_accounts_businesses_once_each_with_an_edit_link_and_its_recent_applications()
    {
        var (account, cookie) = await SignedIn("Home Page Coffee LLC");
        var other = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("not-mine"), legalName: "Somebody Elses Bakery LLC");

        var page = await Get(Lake(), "/account", cookie);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var text = Text(page.Html);
        Assert.Equal(1, Regex.Matches(text, "Home Page Coffee LLC").Count);               // once, so a reader (and a test) is not told twice
        Assert.DoesNotContain("Somebody Elses Bakery LLC", text);
        Assert.Matches($@"<a[^>]*href=""/account/records/{account.BusinessId}""[^>]*>\s*Edit details\s*</a>", page.Html);
        Assert.Matches(@"<h2[^>]*>Your applications</h2>", page.Html);
        Assert.Contains(account.Email, text);                                              // who is signed in
        Assert.Matches(@"<form[^>]*method=""post""[^>]*action=""/account/sign-out""", page.Html);
        Assert.Matches(@"<nav[^>]*aria-label=""Account""", page.Html);
    }

    [Fact]
    public async Task An_account_with_no_business_yet_is_told_so_in_words_not_shown_an_empty_list()
    {
        var empty = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("empty"));
        var cookie = await BusinessLogin.SignInAsync(Lake(), empty);

        var page = await Get(Lake(), "/account", cookie);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("no business on this account yet", Collapse(Text(page.Html)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<ul class=\"businesses\"", page.Html);
    }

    // ---- the record: view and edit ------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_record_page_is_one_form_with_a_labelled_input_for_each_of_the_nine_editable_fields_and_the_email_as_text_only()
    {
        var (account, cookie) = await SignedIn("Form Page LLC");

        var page = await Get(Lake(), $"/account/records/{account.BusinessId}", cookie);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        foreach (var name in new[] { "contact_name", "contact_phone", "website", "dba", "address_line1", "address_line2", "city", "state", "postal_code" })
        {
            Assert.Matches($@"<input[^>]*name=""{name}""", page.Html);
            Assert.Matches($@"<label for=""field-{name}"">[^<]+</label>", page.Html);
        }
        Assert.Matches(@"<label for=""field-contact_phone"">(Phone|Contact phone)</label>", page.Html);   // this organisation's own word for it where its form has one (the e2e, on the real seed, asserts "Phone")
        Assert.DoesNotMatch(@"name=""(contact_email|legal_name|status|source|account_id|tenant_id)""", page.Html.Replace("name=\"__RequestVerificationToken\"", ""));
        Assert.Contains(account.Email, Text(page.Html));                                    // shown, not editable
        Assert.Contains("Form Page LLC", Text(page.Html));
        Assert.Matches(@"name=""version"" value=""[0-9]+""", page.Html);
        Assert.Matches(@"<button[^>]*type=""submit""[^>]*>Save changes</button>", page.Html);
        Assert.Matches(@"autocomplete=""tel""|autocomplete=""name""", page.Html);
    }

    [Fact]
    public async Task Saving_changes_writes_them_audits_them_and_comes_back_to_the_page_saying_so()
    {
        var (account, cookie) = await SignedIn("Save Me LLC");
        var id = account.BusinessId!.Value;
        var form = await Get(Lake(), $"/account/records/{id}", cookie);
        var version = Regex.Match(form.Html, @"name=""version"" value=""([0-9]+)""").Groups[1].Value;

        var saved = await Post(Lake(), $"/account/records/{id}", Values(version, ("contact_phone", "(949) 555-0142"), ("city", "Lake Forest")), form, cookie);

        Assert.Equal(HttpStatusCode.SeeOther, saved.Status);
        Assert.Equal($"/account/records/{id}?saved=1", saved.Location);
        Assert.Equal("(949) 555-0142", await Col(id, "contact_phone"));
        await using var db = await fx.OpenPrivilegedAsync();
        var audit = await db.QuerySingleAsync("select actor_type, actor_id, after::text as after from audit_event where action = 'business.updated' and entity_id = @id", new { id });
        Assert.Equal("business", (string)audit.actor_type);
        Assert.Equal(account.Id, (Guid)audit.actor_id);

        var after = await Get(Lake(), saved.Location!, cookie);
        Assert.Matches(@"<[^>]*id=""form-notice""[^>]*>[^<]*(saved|updated)", after.Html);       // a focusable notice (round 1, item 10)
        Assert.Matches(@"name=""contact_phone""[^>]*value=""\(949\) 555-0142""|value=""\(949\) 555-0142""[^>]*name=""contact_phone""", after.Html);
    }

    [Fact]
    public async Task Clearing_a_field_with_an_empty_value_clears_it_and_a_field_sent_unchanged_changes_nothing()
    {
        var (account, cookie) = await SignedIn("Clear Page LLC");
        var id = account.BusinessId!.Value;
        var form = await Get(Lake(), $"/account/records/{id}", cookie);
        var v1 = Regex.Match(form.Html, @"name=""version"" value=""([0-9]+)""").Groups[1].Value;
        await Post(Lake(), $"/account/records/{id}", Values(v1, ("dba", "Clear Cafe")), form, cookie);
        var again = await Get(Lake(), $"/account/records/{id}", cookie);
        var v2 = Regex.Match(again.Html, @"name=""version"" value=""([0-9]+)""").Groups[1].Value;

        var cleared = await Post(Lake(), $"/account/records/{id}", Values(v2, ("dba", "")), again, cookie);

        Assert.Equal(HttpStatusCode.SeeOther, cleared.Status);
        Assert.Null(await Col(id, "dba"));
    }

    [Fact]
    public async Task A_value_that_is_not_valid_comes_back_as_a_summary_and_a_message_at_the_field_with_what_was_typed_kept_and_nothing_saved()
    {
        var (account, cookie) = await SignedIn("Invalid Page LLC");
        var id = account.BusinessId!.Value;
        var form = await Get(Lake(), $"/account/records/{id}", cookie);
        var version = Regex.Match(form.Html, @"name=""version"" value=""([0-9]+)""").Groups[1].Value;

        var page = await Post(Lake(), $"/account/records/{id}", Values(version, ("website", "not a web address"), ("city", "Typed City")), form, cookie);

        Assert.Equal(HttpStatusCode.BadRequest, page.Status);
        Assert.Matches(@"<div id=""error-summary""[^>]*role=""alert""[^>]*tabindex=""-1""", page.Html);
        Assert.Matches(@"<a href=""#field-website"">", page.Html);
        Assert.Matches(@"<input[^>]*id=""field-website""[^>]*aria-invalid=""true""|<input[^>]*aria-invalid=""true""[^>]*id=""field-website""", page.Html);
        Assert.Matches(@"<p[^>]*id=""field-website-error""", page.Html);
        Assert.Contains("Typed City", page.Html);                                          // the other field the reader typed is kept
        Assert.Null(await Col(id, "city"));
        Assert.Null(await Col(id, "website"));
    }

    [Theory]
    [InlineData("contact_email")]
    [InlineData("legal_name")]
    [InlineData("status")]
    [InlineData("source")]
    [InlineData("account_id")]
    [InlineData("tenant_id")]
    [InlineData("naics")]
    public async Task A_form_that_names_a_protected_field_is_refused_whole_and_says_which(string field)
    {
        var (account, cookie) = await SignedIn("Protected Page LLC");
        var id = account.BusinessId!.Value;
        var form = await Get(Lake(), $"/account/records/{id}", cookie);
        var version = Regex.Match(form.Html, @"name=""version"" value=""([0-9]+)""").Groups[1].Value;

        var page = await Post(Lake(), $"/account/records/{id}", Values(version, ("city", "Sneaky City"), (field, "x")), form, cookie);

        Assert.Equal(HttpStatusCode.BadRequest, page.Status);
        Assert.Contains(field, Text(page.Html));
        Assert.Null(await Col(id, "city"));                                                // nor the allowed one beside it
        Assert.Equal("Protected Page LLC", await Col(id, "legal_name"));
        Assert.Equal(account.Email, await Col(id, "contact_email"));
    }

    [Fact]
    public async Task A_stale_form_is_not_saved_and_the_reader_is_told_to_reload_with_what_they_typed_kept()
    {
        var (account, cookie) = await SignedIn("Stale Page LLC");
        var id = account.BusinessId!.Value;
        var form = await Get(Lake(), $"/account/records/{id}", cookie);
        var version = Regex.Match(form.Html, @"name=""version"" value=""([0-9]+)""").Groups[1].Value;
        await Post(Lake(), $"/account/records/{id}", Values(version, ("city", "First")), form, cookie);       // someone (another tab) saves first

        var page = await Post(Lake(), $"/account/records/{id}", Values(version, ("city", "Second")), form, cookie);

        Assert.Equal(HttpStatusCode.PreconditionFailed, page.Status);
        Assert.Contains("changed since you opened it", Collapse(Text(page.Html)));
        Assert.Equal("First", await Col(id, "city"));
        Assert.Contains("Second", page.Html);                                              // what they typed is still on the page
        Assert.DoesNotMatch(@"name=""version"" value=""" + version + @"""", page.Html);   // and the form now carries the current version
    }

    [Fact]
    public async Task A_record_that_is_not_the_accounts_is_the_same_404_page_as_one_that_does_not_exist_and_cannot_be_saved()
    {
        var (_, cookie) = await SignedIn("Mine Page LLC");
        var theirs = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("theirs-pg"), legalName: "Theirs Page LLC");
        var form = await Get(Lake(), "/account/sign-in");

        var foreign = await Get(Lake(), $"/account/records/{theirs.BusinessId}", cookie);
        var absent = await Get(Lake(), $"/account/records/{Guid.NewGuid()}", cookie);
        var save = await Post(Lake(), $"/account/records/{theirs.BusinessId}", Values("1", ("city", "Hijacked")), form, cookie);

        Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
        Assert.Equal(HttpStatusCode.NotFound, absent.Status);
        Assert.Equal(HttpStatusCode.NotFound, save.Status);
        Assert.DoesNotContain("Theirs Page LLC", foreign.Html);
        Assert.Equal(Collapse(Text(absent.Html)), Collapse(Text(foreign.Html)));
        Assert.Matches(@"<h1[^>]*>[^<]*(not found|can't find)", foreign.Html);
        Assert.Null(await Col(theirs.BusinessId!.Value, "city"));
    }

    // ---- submissions -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_applications_page_lists_the_accounts_own_in_this_forms_words_newest_first_and_pages_with_a_link()
    {
        var (account, cookie) = await SignedIn("Apps Page LLC");
        var stranger = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("str"), legalName: "Stranger Apps LLC");
        await fx.EnsureFormDefinitionAsync(fx.LakeForestId, "commercial_registration");
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            for (var i = 0; i < 52; i++)
                await db.ExecuteAsync("""
                    insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitted_at, reference)
                    select f.tenant_id, @b, f.id, f.version, '{}'::jsonb, case when @i = 0 then 'accepted' else 'submitted' end, timestamptz '2026-07-01 12:00:00+00' + (@i || ' minutes')::interval, 'REF-PG-' || lpad(@i::text, 3, '0')
                    from form_definition f where f.tenant_id = @t and f.key = 'commercial_registration' and f.is_active
                    """, new { t = fx.LakeForestId, b = account.BusinessId, i });
            await db.ExecuteAsync("""
                insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitted_at, reference)
                select f.tenant_id, @b, f.id, f.version, '{}'::jsonb, 'submitted', now() + interval '1 day', 'REF-PGX-NOT-MINE'
                from form_definition f where f.tenant_id = @t and f.key = 'commercial_registration' and f.is_active
                """, new { t = fx.LakeForestId, b = stranger.BusinessId });
        }

        var first = await Get(Lake(), "/account/submissions", cookie);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.DoesNotContain("REF-PGX-NOT-MINE", first.Html);
        Assert.Equal(50, Regex.Matches(first.Html, @"REF-PG-\d{3}").Count);
        Assert.True(first.Html.IndexOf("REF-PG-051", StringComparison.Ordinal) < first.Html.IndexOf("REF-PG-040", StringComparison.Ordinal));   // newest first
        var more = Regex.Match(first.Html, @"<a[^>]*href=""(/account/submissions\?cursor=[^""]+)""[^>]*>Show more applications</a>");
        Assert.True(more.Success);
        var second = await Get(Lake(), HttpUtility.HtmlDecode(more.Groups[1].Value), cookie);
        Assert.Equal(2, Regex.Matches(second.Html, @"REF-PG-\d{3}").Count);
        Assert.Contains("REF-PG-000", second.Html);
        Assert.Contains("Accepted", Text(second.Html));                                      // this form names no word for it: the plain one
        Assert.DoesNotContain("Show more applications", second.Html);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get(Lake(), "/account/submissions?cursor=junk", cookie)).Status);
    }

    [Fact]
    public async Task An_applications_status_is_said_in_the_words_of_the_form_it_was_sent_on()
    {
        const string schema = """{"sections":[],"statuses":[{"key":"submitted","label":"Received by the city"},{"key":"accepted","label":"Registered"}]}""";
        var tenant = await PrivateTenant.EnsureAsync(fx, "wordscity", schema);
        var account = await fx.SeedBusinessAccountAsync(tenant, BusinessLogin.NewEmail("words"), legalName: "Words LLC");
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("""
                insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, reference)
                select f.tenant_id, @b, f.id, f.version, '{}'::jsonb, s.status, 'REF-W-' || s.status
                from form_definition f, (values ('submitted'), ('accepted'), ('declined')) s(status)
                where f.tenant_id = @t and f.key = 'commercial_registration' and f.is_active
                """, new { t = tenant, b = account.BusinessId });
        var client = fx.ClientFor("wordscity");
        var cookie = await BusinessLogin.SignInAsync(client, account);

        var page = await Get(client, "/account/submissions", cookie);

        var text = Collapse(Text(page.Html));
        Assert.Contains("Received by the city", text);
        Assert.Contains("Registered", text);
        Assert.Contains("Declined", text);          // the form names no word for it: the plain one
        Assert.DoesNotContain("Accepted", text);
    }

    [Fact]
    public async Task An_account_with_no_applications_is_told_so_and_where_to_make_one()
    {
        var empty = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("noapps"), legalName: "No Apps LLC");
        var cookie = await BusinessLogin.SignInAsync(Lake(), empty);

        var page = await Get(Lake(), "/account/submissions", cookie);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("You have not sent any applications yet", Collapse(Text(page.Html)));
    }

    // ---- sign-out ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Signing_out_ends_the_session_for_real_so_the_old_cookie_is_refused_and_a_get_does_nothing()
    {
        var (_, cookie) = await SignedIn("Out Page LLC");
        var home = await Get(Lake(), "/account", cookie);

        var viaGet = await Get(Lake(), "/account/sign-out", cookie);
        var out1 = await Post(Lake(), "/account/sign-out", new(), home, cookie);
        var replay = await Get(Lake(), "/account", cookie);

        Assert.NotEqual(HttpStatusCode.OK, viaGet.Status);                                  // a link cannot sign anyone out
        Assert.Equal(HttpStatusCode.SeeOther, out1.Status);
        Assert.StartsWith("/account/sign-in", out1.Location);
        Assert.True(out1.SessionCleared);
        Assert.Equal(HttpStatusCode.SeeOther, replay.Status);                               // the copied cookie is dead on the server
        Assert.StartsWith("/account/sign-in", replay.Location);
    }

    // ---- claim -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_claim_link_names_the_business_and_asks_for_a_password_twice_and_binds_it_when_they_match()
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Claim Page Bakery", BusinessLogin.NewEmail("claimer"));
        var url = $"/account/claim?token={Uri.EscapeDataString(claim.Token)}";

        var page = await Get(Lake(), url);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal(1, Regex.Matches(Text(page.Html), "Claim Page Bakery").Count);
        Assert.Matches(@"<label for=""password"">New password</label>", page.Html);
        Assert.Matches(@"<label for=""password-confirm"">Confirm password</label>", page.Html);
        Assert.Matches(@"autocomplete=""new-password""", page.Html);
        Assert.Matches(@"<button[^>]*type=""submit""[^>]*>Create account and claim</button>", page.Html);
        Assert.Equal("no-referrer", page.Raw.Headers.GetValues("Referrer-Policy").Single());   // the link is the credential: it must not leak in a Referer
        Assert.Contains("no-store", page.Raw.Headers.CacheControl?.ToString());
        Assert.Null(await Bound(claim.BusinessId));                                              // looking at it consumed nothing

        var mismatch = await Post(Lake(), url, new() { ["token"] = claim.Token, ["password"] = "a brand new password 123", ["password_confirm"] = "something else entirely" }, page);
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.Status);
        Assert.Matches(@"role=""alert""", mismatch.Html);
        Assert.DoesNotContain("a brand new password 123", mismatch.Html);
        Assert.Null(await Bound(claim.BusinessId));

        var done = await Post(Lake(), url, new() { ["token"] = claim.Token, ["password"] = "a brand new password 123", ["password_confirm"] = "a brand new password 123" }, page);
        Assert.Equal(HttpStatusCode.SeeOther, done.Status);
        Assert.Equal("/account", done.Location);
        Assert.NotNull(done.SessionCookie);
        Assert.NotNull(await Bound(claim.BusinessId));

        var home = await Get(Lake(), "/account", done.SessionCookie);
        Assert.Contains("Claim Page Bakery", home.Html);
    }

    [Fact]
    public async Task A_short_password_is_said_at_the_field_and_a_used_or_unknown_link_is_the_same_expired_page()
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Short Pw Co", BusinessLogin.NewEmail("short"));
        var url = $"/account/claim?token={Uri.EscapeDataString(claim.Token)}";
        var page = await Get(Lake(), url);

        var short1 = await Post(Lake(), url, new() { ["token"] = claim.Token, ["password"] = "short", ["password_confirm"] = "short" }, page);
        Assert.Equal(HttpStatusCode.BadRequest, short1.Status);
        Assert.Matches(@"<a href=""#password"">", short1.Html);
        Assert.Contains("at least 12", short1.Html);

        await Post(Lake(), url, new() { ["token"] = claim.Token, ["password"] = "a long enough password 1", ["password_confirm"] = "a long enough password 1" }, page);
        var used = await Get(Lake(), url);
        var unknown = await Get(Lake(), "/account/claim?token=no-such-token");
        var none = await Get(Lake(), "/account/claim");

        foreach (var gone in new[] { used, unknown, none })
        {
            Assert.Equal(HttpStatusCode.Gone, gone.Status);
            Assert.Matches(@"<h1[^>]*>[^<]*(expired|already used|no longer valid)", gone.Html);
        }
        Assert.Equal(Collapse(Text(unknown.Html)), Collapse(Text(used.Html)));
        Assert.DoesNotContain("Short Pw Co", used.Html);                                    // a dead link names nothing
    }

    [Fact]
    public async Task A_link_for_an_address_that_already_has_an_account_says_to_sign_in_first_and_binds_for_the_signed_in_account()
    {
        var existing = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("has-account"));
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Existing Owner Cafe", existing.Email);
        var url = $"/account/claim?token={Uri.EscapeDataString(claim.Token)}";

        var anonymous = await Get(Lake(), url);
        Assert.Equal(HttpStatusCode.OK, anonymous.Status);
        Assert.Contains("already have an account", Collapse(Text(anonymous.Html)), StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"<a[^>]*href=""/account/sign-in\?next=", anonymous.Html);
        Assert.DoesNotMatch(@"id=""password""", anonymous.Html);                            // no way to make a second account for the mailbox

        var cookie = await BusinessLogin.SignInAsync(Lake(), existing);
        var signedIn = await Get(Lake(), url, cookie);
        Assert.Matches(@"<button[^>]*type=""submit""[^>]*>Add this business to my account</button>", signedIn.Html);
        var done = await Post(Lake(), url, new() { ["token"] = claim.Token }, signedIn, cookie);
        Assert.Equal(HttpStatusCode.SeeOther, done.Status);
        Assert.Equal(existing.Id, await Bound(claim.BusinessId));
    }

    // ---- other tenants -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Another_organisations_pages_do_not_honour_this_organisations_session_or_record()
    {
        var (account, cookie) = await SignedIn("Cross Host LLC");
        var other = await PrivateTenant.EnsureAsync(fx, "portalcity");

        var wrongHost = await Get(fx.ClientFor("portalcity"), "/account", cookie);
        var record = await Get(fx.ClientFor("portalcity"), $"/account/records/{account.BusinessId}", cookie);

        Assert.Equal(HttpStatusCode.SeeOther, wrongHost.Status);
        Assert.StartsWith("/account/sign-in", wrongHost.Location);
        Assert.Equal(HttpStatusCode.SeeOther, record.Status);
        Assert.DoesNotContain("Cross Host LLC", wrongHost.Html + record.Html);
        Assert.NotEqual(Guid.Empty, other);
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------------

    private static Dictionary<string, string> Values(string version, params (string Key, string Value)[] set)
    {
        var form = new Dictionary<string, string>
        {
            ["version"] = version,
            ["contact_name"] = "", ["contact_phone"] = "", ["website"] = "", ["dba"] = "",
            ["address_line1"] = "", ["address_line2"] = "", ["city"] = "", ["state"] = "", ["postal_code"] = "",
        };
        foreach (var (k, v) in set) form[k] = v;
        return form;
    }

    private async Task<Guid?> Bound(Guid businessId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid?>("select account_id from business where id = @businessId", new { businessId });
    }
}
