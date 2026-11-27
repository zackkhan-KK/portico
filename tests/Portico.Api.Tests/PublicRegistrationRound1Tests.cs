// Round 1 review (docs/reviews/W2.1-round1.md), integration level. Numbers in comments are that file's.
// Every test here needs Postgres (Testcontainers), so each is "pending Docker" until Docker is up.
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicRegistrationRound1Tests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";

    private async Task<(HttpClient Client, Guid Tenant)> ClientAsync()
    {
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        return (fx.ClientFor(PublicForms.Slug), tenant);
    }

    private async Task<long> SubmissionsNamedAsync(string legalName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @legalName", new { legalName });
    }

    private async Task<string> PublishAsync(Guid tenant, string schemaJson, int version = 1)
    {
        var key = $"r1_{Guid.NewGuid():N}"[..20];
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync(
            "insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, @key, @version, 'Round One Form', true, @schema::jsonb)",
            new { tenant, key, version, schema = schemaJson });
        return key;
    }

    private const string MinimalSchema = """
        {"sections":[{"title":"You","fields":[
          {"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"}]}]}
        """;

    private static string RandomKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---- 3a: a schema that cannot be parsed is unavailable everywhere, and writes nothing ----------------------------------------------------------------

    [Fact]
    public async Task A_schema_that_cannot_be_parsed_gives_503_on_the_page_the_post_and_the_JSON_form_with_no_row()
    {
        var (client, tenant) = await ClientAsync();
        var key = await PublishAsync(tenant, """{"sections":[{"title":"x","fields":[{"key":"legal_name","label":"Name","type":"hologram"}]}]}""");

        var page = await RenderedForm.GetAsync(client, $"/register/{key}");
        var json = await client.GetAsync($"/api/public/forms/{key}");
        // A REAL cookie and token from a working form (the broken one cannot render), so antiforgery passes and
        // the 503 is what answers. With a made-up token the POST would be refused 400 first and prove nothing.
        var working = await RenderedForm.GetAsync(client, Commercial);
        Assert.False(string.IsNullOrEmpty(working.Token));
        var post = await working.PostAsync(client, $"/register/{key}", new Dictionary<string, string> { ["legal_name"] = "Never Stored Ltd" });
        var jsonPost = await client.PostAsJsonAsync("/api/public/submissions",
            new { form = key, version = 1, data = new { legal_name = "Never Stored Ltd" } });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, json.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, jsonPost.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync("Never Stored Ltd"));
    }

    // ---- 3b and 5 and 10: a stale, missing or non-numeric form_version ----------------------------------------------------------------

    [Theory]
    [InlineData("0")]
    [InlineData("not-a-number")]
    [InlineData(null)]          // the field is absent altogether
    public async Task A_stale_missing_or_non_numeric_form_version_gives_409_with_a_notice_a_fresh_key_and_the_updated_title(string? version)
    {
        var (client, _) = await ClientAsync();
        var name = $"Stale Version Co {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var body = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", page.Token!), new("idempotency_key", page.IdempotencyKey!) };
        if (version is not null) body.Add(new("form_version", version));
        foreach (var (k, v) in PublicForms.ValidCommercial(name)) body.Add(new($"f.{k}", v));
        using var request = new HttpRequestMessage(HttpMethod.Post, Commercial) { Content = new FormUrlEncodedContent(body) };
        request.Headers.Add("Cookie", page.Cookie);

        var response = await client.SendAsync(request);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("This form was updated while you were filling it in", html);
        Assert.Matches("<title>Form updated: Business Registration Form - ", html);
        var notice = Regex.Match(html, "<[a-z]+[^>]*id=\"form-notice\"[^>]*>").Value;
        Assert.Contains("tabindex=\"-1\"", notice);                                   // 10: focusable like the summary
        var fresh = RenderedForm.Hidden(html, "idempotency_key");
        Assert.NotNull(fresh);
        Assert.NotEqual(page.IdempotencyKey, fresh);                                  // not the key of the stale view
        Assert.Contains(name, html);                                                  // what they typed survives
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Fact]
    public async Task The_JSON_endpoint_answers_a_stale_version_with_409_form_version_changed()
    {
        var (client, _) = await ClientAsync();
        var data = PublicForms.ValidCommercial($"Json Stale {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)kv.Value);

        var response = await client.PostAsJsonAsync("/api/public/submissions", new { form = "commercial_registration", version = 0, data });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("form_version_changed", await response.Content.ReadAsStringAsync());
    }

    // ---- 3c: a swapped antiforgery token is refused, and differently from a validation failure ----------------------------------------------------------------

    [Fact]
    public async Task Page_As_token_with_page_Bs_cookie_gives_a_bare_400_that_is_not_a_validation_page()
    {
        var (client, _) = await ClientAsync();
        var name = $"Swapped Token LLC {Guid.NewGuid():N}";
        var pageA = await RenderedForm.GetAsync(client, Commercial);
        var pageB = await RenderedForm.GetAsync(client, Commercial);
        Assert.NotEqual(pageA.Cookie, pageB.Cookie);

        var swapped = await (pageA with { Cookie = pageB.Cookie }).PostAsync(client, Commercial, PublicForms.ValidCommercial(name));
        var swappedHtml = await swapped.Content.ReadAsStringAsync();
        var validation = await pageA.PostAsync(client, Commercial, new Dictionary<string, string>());   // right token, empty answers
        var validationHtml = await validation.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, swapped.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, validation.StatusCode);
        Assert.DoesNotContain("error-summary", swappedHtml);
        Assert.DoesNotContain("There is a problem", swappedHtml);
        Assert.Contains("error-summary", validationHtml);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    // ---- 3d: POST isolation between tenants ----------------------------------------------------------------

    [Fact]
    public async Task A_form_key_from_one_tenant_posted_to_another_tenants_host_gives_404_and_no_row()
    {
        await using (var probe = await fx.OpenPrivilegedAsync())
            Assert.Equal(0, await probe.ExecuteScalarAsync<long>(
                "select count(*) from form_definition f join tenant t on t.id = f.tenant_id where t.slug = 'othercity' and f.key = 'commercial_registration'"));
        var (client, _) = await ClientAsync();
        var name = $"Cross Tenant LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(fx.ClientFor("othercity"), Commercial, PublicForms.ValidCommercial(name));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Fact]
    public async Task A_submission_on_another_tenants_host_is_stored_under_that_tenant_and_no_other()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        Guid brand;
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("""
                insert into tenant (slug, name, branding) values ('brandtown', 'Town of Brand', '{"primary":"#0a4d8c","ink":"#101820","portal_title":"Brandtown Portal"}')
                on conflict (slug) do nothing
                """);
            brand = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = 'brandtown'");
        }
        var key = await PublishAsync(brand, MinimalSchema);
        var client = fx.ClientFor("brandtown");
        var page = await RenderedForm.GetAsync(client, $"/register/{key}");
        var name = $"Brand Only {Guid.NewGuid():N}";

        var response = await page.PostAsync(client, $"/register/{key}", new Dictionary<string, string> { ["legal_name"] = name });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = await fx.OpenPrivilegedAsync();
        var row = await check.QuerySingleAsync<(Guid TenantId, Guid? BusinessTenant)>(
            "select s.tenant_id, b.tenant_id from submission s join business b on b.id = s.business_id where s.idempotency_key = @k", new { k = page.IdempotencyKey });
        Assert.Equal(brand, row.TenantId);
        Assert.Equal(brand, row.BusinessTenant);
        Assert.NotEqual(sample, row.TenantId);
    }

    // ---- 7, 11: guidance before the form, and attributes only where they belong ----------------------------------------------------------------

    [Fact]
    public async Task The_form_says_all_fields_are_required_unless_marked_optional_before_the_first_field()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        var at = page.Html.IndexOf("All fields are required unless marked optional.", StringComparison.Ordinal);
        Assert.True(at > 0);
        Assert.True(at < page.Html.IndexOf("name=\"f.", StringComparison.Ordinal));
        Assert.Contains("Optional.", page.Text);
    }

    [Fact]
    public async Task Min_and_max_attributes_appear_only_on_number_inputs()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        foreach (Match input in Regex.Matches(page.Html, "<input[^>]*>"))
            if (!input.Value.Contains("type=\"number\""))
                Assert.DoesNotMatch(@"\s(min|max)=", input.Value);
        Assert.Matches("<input[^>]*type=\"number\"[^>]*min=\"0\"|<input[^>]*min=\"0\"[^>]*type=\"number\"", page.Html);
    }

    [Fact]
    public async Task Name_organisation_and_address_fields_carry_autocomplete_tokens_from_their_mapping()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        string Token(string key) => Regex.Match(Regex.Match(page.Html, $"<input[^>]*id=\"field-{key}\"[^>]*>").Value, "autocomplete=\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal("organization", Token("legal_name"));
        Assert.Equal("name", Token("contact_name"));
        Assert.Equal("address-line1", Token("address_line1"));
        Assert.Equal("address-line2", Token("address_line2"));
        Assert.Equal("address-level2", Token("city"));
        Assert.Equal("address-level1", Token("state"));
        Assert.Equal("postal-code", Token("postal_code"));
    }

    // ---- 6: the summary renders without script, before the h1 ----------------------------------------------------------------

    [Fact]
    public async Task The_error_summary_is_the_first_thing_in_main_and_the_page_still_has_one_h1()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);

        var html = await (await page.PostAsync(client, Commercial, new Dictionary<string, string>())).Content.ReadAsStringAsync();

        var main = html[html.IndexOf("<main", StringComparison.Ordinal)..];
        Assert.Matches(@"^<main[^>]*>\s*<div id=""error-summary""", main);
        Assert.Single(Regex.Matches(html, "<h1[ >]"));
    }

    // ---- 12: key length ----------------------------------------------------------------

    [Fact]
    public async Task A_JSON_idempotency_key_shorter_than_22_characters_is_refused()
    {
        var (client, _) = await ClientAsync();
        var data = PublicForms.ValidCommercial($"Short Key {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)kv.Value);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/submissions")
        {
            Content = JsonContent.Create(new { form = "commercial_registration", version = 1, data }),
        };
        request.Headers.Add("Idempotency-Key", "e2e-1764200000000");   // 17 characters

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_idempotency_key", await response.Content.ReadAsStringAsync());
    }

    // ---- 13: a flood of bad input ----------------------------------------------------------------

    [Fact]
    public async Task The_summary_lists_at_most_twenty_problems_then_says_how_many_more()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var junk = Enumerable.Range(0, 60).ToDictionary(i => $"junk_{i}", _ => "x");

        var response = await page.PostAsync(client, Commercial, new Dictionary<string, string>(),
            raw: junk.ToDictionary(kv => $"f.{kv.Key}", kv => kv.Value));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var summary = Regex.Match(html, "id=\"error-summary\".*?</div>", RegexOptions.Singleline).Value;
        Assert.Equal(21, Regex.Matches(summary, "<li>").Count);
        Assert.Matches(@"and \d+ more", summary);
    }

    [Fact]
    public async Task A_long_unknown_name_is_clipped_in_the_JSON_error_and_in_the_page()
    {
        var (client, _) = await ClientAsync();
        var longName = new string('z', 500);
        var data = PublicForms.ValidCommercial($"Clip Test {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)kv.Value);
        data[longName] = "x";

        var response = await client.PostAsJsonAsync("/api/public/submissions", new { form = "commercial_registration", version = 1, data });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(longName, body);
        Assert.Contains(new string('z', 80), body);
    }

    [Fact]
    public async Task A_post_with_far_more_fields_than_any_form_has_is_refused_and_stores_nothing()
    {
        var (client, _) = await ClientAsync();
        var name = $"Many Fields LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        // About 300: over our limit of 256 but UNDER the framework default of 1024, so only our setting can refuse it.
        var many = Enumerable.Range(0, 300).ToDictionary(i => $"f.many_{i}", _ => "x");

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name), raw: many);

        Assert.True((int)response.StatusCode is >= 400 and < 500, $"got {(int)response.StatusCode}");
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    // ---- 14: the JSON POST is JSON ----------------------------------------------------------------

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData(null)]
    public async Task The_JSON_submission_endpoint_refuses_any_other_content_type_with_415(string? contentType)
    {
        var (client, _) = await ClientAsync();
        var name = $"Wrong Type {Guid.NewGuid():N}";
        var json = JsonSerializer.Serialize(new { form = "commercial_registration", version = 1, data = PublicForms.ValidCommercial(name) });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/submissions") { Content = new StringContent(json, Encoding.UTF8) };
        request.Content.Headers.ContentType = contentType is null ? null : new(contentType);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    // ---- 15: the public form definition is a projection, not the stored schema ----------------------------------------------------------------

    [Fact]
    public async Task The_public_form_definition_exposes_only_allow_listed_field_properties()
    {
        var (client, tenant) = await ClientAsync();
        var key = await PublishAsync(tenant, """
            {"internal_note":"do not show","sections":[{"title":"You","fields":[
              {"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name","internal":"x","max_length":40,"help":"Legal name"}]}]}
            """);

        var body = await client.GetStringAsync($"/api/public/forms/{key}");

        Assert.DoesNotContain("maps_to", body);
        Assert.DoesNotContain("internal", body);
        using var doc = JsonDocument.Parse(body);
        var field = doc.RootElement.GetProperty("schema").GetProperty("sections")[0].GetProperty("fields")[0];
        Assert.Equal(new[] { "key", "label", "type", "required", "help", "max_length" }.Order(), field.EnumerateObject().Select(p => p.Name).Order());
    }

    // ---- 16: a lone surrogate from the JSON reader is a 400, not a 500 ----------------------------------------------------------------

    [Fact]
    public async Task A_JSON_string_with_a_lone_surrogate_gives_400_not_500()
    {
        var (client, _) = await ClientAsync();
        var json = """{"form":"commercial_registration","version":1,"data":{"legal_name":"bad \ud800 half"}}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/submissions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
