// Public registration, through the HTTP layer: GET and POST /register/{formKey}.
//
// Everything renders and validates from form_definition.schema. These tests never name a
// field that the page itself must know: the only field keys here are in the VALUES a test
// posts, which is what a visitor types. The third-form test proves it by publishing a form
// no code has ever seen.
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicRegistrationTests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";
    private const string Home = "/register/home_occupancy";

    private async Task<(HttpClient Client, Guid Tenant)> ClientAsync()
    {
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        return (fx.ClientFor(PublicForms.Slug), tenant);
    }

    private async Task<long> SubmissionsWithKeyAsync(string key)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission where idempotency_key = @key", new { key });
    }

    private async Task<long> SubmissionsNamedAsync(string legalName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from submission where data->>'legal_name' = @legalName", new { legalName });
    }

    // ---- rendering ----------------------------------------------------------------

    [Fact]
    public async Task Form_renders_every_field_of_the_stored_schema_with_real_labels()
    {
        var (client, tenant) = await ClientAsync();
        await using var db = await fx.OpenPrivilegedAsync();
        using var schema = JsonDocument.Parse(await PublicForms.SchemaJsonAsync(db, tenant, "commercial_registration"));

        var page = await RenderedForm.GetAsync(client, Commercial);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var fields = schema.RootElement.GetProperty("sections").EnumerateArray()
            .SelectMany(s => s.GetProperty("fields").EnumerateArray())
            .Where(f => f.GetProperty("type").GetString() != "file_multi")   // attachments arrive with W2.2
            .ToList();
        Assert.NotEmpty(fields);
        foreach (var f in fields)
        {
            var key = f.GetProperty("key").GetString()!;
            var label = f.GetProperty("label").GetString()!;
            Assert.Matches($"""<label[^>]*for="field-{key}"[^>]*>\s*{Regex.Escape(WebUtility.HtmlEncode(label))}\s*</label>""", page.Html);
            Assert.Matches($""""<(input|select)[^>]*id="field-{key}"[^>]*name="f\.{key}"|<(input|select)[^>]*name="f\.{key}"[^>]*id="field-{key}"""", page.Html);
        }
        // The seed's section titles and description are data too.
        Assert.Contains("Business information", page.Text);
        Assert.Contains("Registration is voluntary and free", page.Text);
    }

    [Fact]
    public async Task Page_has_the_landmark_structure_a_skip_link_and_exactly_one_h1()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        Assert.Matches("""<html[^>]*\blang="[a-zA-Z-]{2,}"[^>]*>""", page.Html);
        Assert.Matches(""""<a[^>]*class="skip-link"[^>]*href="#main"|<a[^>]*href="#main"[^>]*class="skip-link"""", page.Html);
        Assert.Contains("<header", page.Html);
        Assert.Matches(""""<main[^>]*id="main"""", page.Html);
        Assert.Contains("<footer", page.Html);
        Assert.Single(Regex.Matches(page.Html, "<h1[ >]"));
        Assert.Contains("Business Registration Form", Regex.Match(page.Html, "<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline).Value);
        Assert.DoesNotContain("<script>", page.Html);   // no inline script
    }

    [Fact]
    public async Task Layout_takes_the_tenant_name_and_branding_from_the_database()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        Assert.Contains("City of Lake Forest", page.Text);                       // tenant.name
        Assert.Contains("Lake Forest Business Registration", page.Text);          // branding.portal_title
        Assert.Contains("economicdevelopment@lakeforestca.gov", page.Text);       // branding.support_email
        Assert.Contains("--color-accent:#115c47", page.Html.Replace(" ", ""));    // branding.primary
    }

    [Fact]
    public async Task A_tenant_with_a_different_brand_gets_its_own_name_and_colours_with_no_code_change()
    {
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("""
                insert into tenant (slug, name, branding) values
                ('brandtown', 'Town of Brand', '{"primary":"#0a4d8c","ink":"#101820","portal_title":"Brandtown Portal","support_email":"help@brandtown.example"}')
                on conflict (slug) do nothing
                """);

        var page = await RenderedForm.GetAsync(fx.ClientFor("brandtown"), "/register/no_such_form");

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.Contains("Town of Brand", page.Text);
        Assert.Contains("Brandtown Portal", page.Text);
        Assert.Contains("--color-accent:#0a4d8c", page.Html.Replace(" ", ""));
        Assert.Contains("--color-ink:#101820", page.Html.Replace(" ", ""));
        Assert.DoesNotContain("Lake Forest", page.Text);
    }

    [Fact]
    public async Task A_brand_colour_below_AA_contrast_is_ignored_in_favour_of_the_default()
    {
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("""
                insert into tenant (slug, name, branding) values
                ('palecity', 'City of Pale', '{"primary":"#aaccee","ink":"#ffff00"}')
                on conflict (slug) do nothing
                """);

        var page = await RenderedForm.GetAsync(fx.ClientFor("palecity"), "/register/none");

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.DoesNotContain("#aaccee", page.Html);
        Assert.DoesNotContain("#ffff00", page.Html);
        Assert.DoesNotContain("<style", page.Html);
    }

    [Fact]
    public async Task A_form_key_that_belongs_to_another_tenant_is_not_found()
    {
        await PublicForms.EnsureSeededAsync(fx);
        var slug = await PublicForms.EnsureEmptyTenantAsync(fx);

        var page = await RenderedForm.GetAsync(fx.ClientFor(slug), Commercial);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
        Assert.DoesNotContain("Business Registration Form", page.Text);
    }

    [Fact]
    public async Task A_host_with_no_tenant_gets_404()
    {
        var response = await fx.ClientFor("nowhere-at-all").GetAsync(Commercial);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task An_odd_form_key_is_not_found_not_an_error()
    {
        var (client, _) = await ClientAsync();

        foreach (var key in new[] { "UPPER", "has%20space", "a'b", "..%2f..%2fetc", new string('a', 200) })
        {
            var response = await client.GetAsync($"/register/{key}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Form_carries_an_antiforgery_token_a_form_version_and_a_128_bit_idempotency_key()
    {
        var (client, _) = await ClientAsync();

        var a = await RenderedForm.GetAsync(client, Commercial);
        var b = await RenderedForm.GetAsync(client, Commercial);

        Assert.False(string.IsNullOrEmpty(a.Token));
        Assert.Equal("1", a.Version);
        Assert.NotNull(a.IdempotencyKey);
        Assert.Matches("^[A-Za-z0-9_-]{22,}$", a.IdempotencyKey!);    // >= 22 base64url chars = >= 128 bits
        Assert.NotEqual(a.IdempotencyKey, b.IdempotencyKey);          // per page view, never constant
    }

    // ---- a valid post ----------------------------------------------------------------

    [Fact]
    public async Task A_valid_post_creates_a_submission_and_shows_its_reference()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Valid Roasters {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name));
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync<(string Reference, string Data, string Status, int Version, Guid TenantId, string? Email)>(
            """
            select s.reference, s.data::text, s.status, s.form_version, s.tenant_id, s.submitter_email::text
            from submission s where s.idempotency_key = @key
            """, new { key = page.IdempotencyKey });
        Assert.Equal(tenant, row.TenantId);
        Assert.Equal("submitted", row.Status);
        Assert.Equal(1, row.Version);
        using var data = JsonDocument.Parse(row.Data);
        Assert.Equal(name, data.RootElement.GetProperty("legal_name").GetString());
        Assert.Equal(4, data.RootElement.GetProperty("employees").GetInt64());      // typed, not "4"
        Assert.True(data.RootElement.GetProperty("newsletter").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from business where tenant_id = @tenant and legal_name = @name and source = 'portal'", new { tenant, name }));

        Assert.Contains(row.Reference, WebUtility.HtmlDecode(html));
        Assert.Matches("[0-9]{4}-[0-9]{6}", row.Reference);
        Assert.Contains("<h1", html);
        var shown = Regex.Match(html, "<strong class=\"reference\">(.*?)</strong>", RegexOptions.Singleline);
        Assert.True(shown.Success, "the confirmation shows the reference in <strong class=\"reference\">");
        Assert.Equal(row.Reference, WebUtility.HtmlDecode(shown.Groups[1].Value));
        Assert.True(await db.ExecuteScalarAsync<bool>(
            "select exists (select 1 from audit_event where action = 'submission.created' and entity_id = (select id from submission where idempotency_key = @key))",
            new { key = page.IdempotencyKey }));
    }

    [Fact]
    public async Task A_double_submit_with_the_same_key_creates_one_row_and_the_same_reference()
    {
        var (client, _) = await ClientAsync();
        var name = $"Double Click Deli {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        var first = await page.PostAsync(client, Commercial, fields);
        var second = await page.PostAsync(client, Commercial, fields);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, await SubmissionsWithKeyAsync(page.IdempotencyKey!));
        await using var db = await fx.OpenPrivilegedAsync();
        var reference = await db.ExecuteScalarAsync<string>("select reference from submission where idempotency_key = @k", new { k = page.IdempotencyKey });
        Assert.Contains(reference!, WebUtility.HtmlDecode(await second.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Two_concurrent_posts_with_the_same_key_still_create_one_row()
    {
        var (client, _) = await ClientAsync();
        var name = $"Race Condition Cafe {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => page.PostAsync(client, Commercial, fields)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, await SubmissionsWithKeyAsync(page.IdempotencyKey!));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from business where legal_name = @name", new { name }));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            """
            select count(*) from audit_event
            where action = 'submission.created'
              and entity_id = (select id from submission where idempotency_key = @key)
            """, new { key = page.IdempotencyKey }));
    }

    // ---- server-side validation ----------------------------------------------------------------

    [Fact]
    public async Task A_missing_required_field_re_renders_with_an_error_summary_and_creates_no_row()
    {
        var (client, _) = await ClientAsync();
        var name = $"Missing Fields Inc {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);
        fields.Remove("contact_name");
        fields["postal_code"] = "   ";   // blank is missing

        var response = await page.PostAsync(client, Commercial, fields);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await SubmissionsWithKeyAsync(page.IdempotencyKey!));
        Assert.Equal(0, await SubmissionsNamedAsync(name));

        // The summary is the first thing a screen reader should reach: an alert, focusable, with a link per field.
        Assert.Matches("""<div[^>]*id="error-summary"[^>]*>""", html);
        var summary = Regex.Match(html, """<div[^>]*id="error-summary".*?</div>""", RegexOptions.Singleline).Value;
        Assert.Contains("role=\"group\"", summary);
        Assert.DoesNotContain("role=\"alert\"", summary);
        Assert.Contains("tabindex=\"-1\"", summary);
        Assert.Contains(""""href="#field-contact_name"""", summary);
        Assert.Contains(""""href="#field-postal_code"""", summary);
        Assert.DoesNotContain("href=\"#field-legal_name\"", summary);
        Assert.True(html.IndexOf("id=\"error-summary\"", StringComparison.Ordinal) < html.IndexOf("<h1", StringComparison.Ordinal),
            "the summary comes BEFORE the h1, first in <main>, so it works with no script");
        Assert.True(html.IndexOf("<main", StringComparison.Ordinal) < html.IndexOf("id=\"error-summary\"", StringComparison.Ordinal));
        Assert.Matches("<title>Error: Business Registration Form - ", html);

        // Each bad field says what is wrong, in text, tied to its control.
        var tag = Regex.Match(html, """<input[^>]*id="field-contact_name"[^>]*>""").Value;
        Assert.Contains("aria-invalid=\"true\"", tag);
        // Whole-token match, closing quote included: field-contact_name-error, not field-contact_name-error-2.
        Assert.Matches(""""aria-describedby="(?:[^"]* )?field-contact_name-error(?: [^"]*)?"""", tag);
        Assert.Matches("""<[a-z]+[^>]*id="field-contact_name-error"[^>]*>""", html);

        // What the visitor typed survives, and the key is unchanged so a retry is still one submission.
        Assert.Contains(name, WebUtility.HtmlDecode(html));
        Assert.Equal(page.IdempotencyKey, RenderedForm.Hidden(html, "idempotency_key"));
    }

    [Fact]
    public async Task An_unknown_field_is_rejected_not_stripped()
    {
        var (client, _) = await ClientAsync();
        var name = $"Unknown Field Ltd {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name),
            raw: new Dictionary<string, string> { ["f.favourite_colour"] = "teal" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("favourite_colour", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Theory]
    [InlineData("favourite_colour")]    // unprefixed
    [InlineData("tenant_id")]
    [InlineData("legal_name")]          // a real field's key WITHOUT the f. prefix is not that field
    [InlineData("f.__proto__")]
    public async Task Any_posted_name_the_form_does_not_define_is_rejected(string name)
    {
        var (client, _) = await ClientAsync();
        var legal = $"Smuggler Co {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(legal),
            raw: new Dictionary<string, string> { [name] = "x" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(legal));
    }

    [Fact]
    public async Task A_value_outside_the_select_options_a_bad_email_a_negative_count_and_a_bad_date_are_all_rejected()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var bad = new (string Field, string Value)[]
        {
            ("business_type", "Pirate radio"),
            ("contact_email", "not-an-email"),
            ("employees", "-3"),
            ("employees", "lots"),
            ("start_date", "2024-02-31"),
            ("website", "javascript:alert(1)"),
            ("legal_name", new string('x', 5001)),
        };

        foreach (var (field, value) in bad)
        {
            var name = $"Bad {field} {Guid.NewGuid():N}";
            var fields = PublicForms.ValidCommercial(name);
            fields[field] = value;
            if (field == "legal_name") name = value;

            var response = await page.PostAsync(client, Commercial, fields, idempotencyKey: RandomKey());
            var html = await response.Content.ReadAsStringAsync();

            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{field}={value[..Math.Min(20, value.Length)]} should be 400");
            Assert.Contains($""""href="#field-{field}"""", html);
        }
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' like 'Bad %'"));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from submission where length(data->>'legal_name') > 5000"));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from business where length(legal_name) > 5000"));
    }

    [Fact]
    public async Task A_post_with_no_antiforgery_token_is_refused_and_creates_no_row()
    {
        var (client, _) = await ClientAsync();
        var name = $"Forged Request LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var noToken = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name), withToken: false);
        var noCookie = await (page with { Cookie = "" }).PostAsync(client, Commercial, PublicForms.ValidCommercial(name));

        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noCookie.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has spaces and is long enough to pass a length check")]
    public async Task An_idempotency_key_the_server_did_not_issue_in_shape_is_refused(string key)
    {
        var (client, _) = await ClientAsync();
        var name = $"Weak Key LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name), idempotencyKey: key);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Fact]
    public async Task A_post_made_against_an_older_form_version_is_sent_back_not_validated_against_the_wrong_schema()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Stale Version Co {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        var response = await (page with { Version = "0" }).PostAsync(client, Commercial, fields);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
        _ = tenant;
    }

    [Fact]
    public async Task A_posted_attachment_field_is_refused_until_attachments_exist()
    {
        var (client, _) = await ClientAsync();
        var name = $"Early Attachment LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name),
            raw: new Dictionary<string, string> { ["f.documents"] = "00000000-0000-4000-8000-000000000000/11111111-1111-4111-8111-111111111111" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    // ---- the second form type, with no code change ----------------------------------------------------------------

    [Fact]
    public async Task The_second_form_type_renders_and_submits_with_no_form_specific_code()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Home Bakery {Guid.NewGuid():N}";

        var page = await RenderedForm.GetAsync(client, Home);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Home Occupancy Self-Certification", page.Text);
        Assert.Contains("Self-certification", page.Text);
        Assert.Contains("There is no exterior signage or display", page.Text);

        var response = await page.PostAsync(client, Home, PublicForms.ValidHomeOccupancy(name));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        var form = await db.QuerySingleAsync<(string Key, string Data)>(
            """
            select f.key, s.data::text from submission s join form_definition f on f.id = s.form_definition_id
            where s.idempotency_key = @key and s.tenant_id = @tenant
            """, new { key = page.IdempotencyKey, tenant });
        Assert.Equal("home_occupancy", form.Key);
        using var data = JsonDocument.Parse(form.Data);
        Assert.True(data.RootElement.GetProperty("cert_ordinance").GetBoolean());
    }

    [Fact]
    public async Task Every_self_certification_is_required_and_an_unticked_box_is_a_named_error()
    {
        var (client, _) = await ClientAsync();
        var name = $"Unticked Home {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Home);
        var fields = PublicForms.ValidHomeOccupancy(name);
        fields.Remove("cert_no_signage");   // an unticked checkbox is not posted at all

        var response = await page.PostAsync(client, Home, fields);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(""""href="#field-cert_no_signage"""", html);
        Assert.Matches(""""<input[^>]*id="field-cert_no_signage"[^>]*aria-invalid="true\"|<input[^>]*aria-invalid="true"[^>]*id="field-cert_no_signage"""", html);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Fact]
    public async Task A_form_published_tomorrow_renders_validates_and_submits_with_no_code_change()
    {
        var (client, tenant) = await ClientAsync();
        var key = $"workshop_{Guid.NewGuid():N}"[..20];
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("""
                insert into form_definition (tenant_id, key, version, title, is_active, schema)
                values (@tenant, @key, 7, 'Workshop Sign-up', true, @schema::jsonb)
                """, new
            {
                tenant,
                key,
                schema = """
                {"description":"Free seminars.","sections":[{"title":"You","fields":[
                  {"key":"legal_name","label":"Your name","type":"text","required":true,"max_length":12,"maps_to":"business.legal_name"},
                  {"key":"seats","label":"Seats needed","type":"number","required":true,"min":1,"max":4,"help":"Between one and four."},
                  {"key":"track","label":"Track","type":"select","required":true,"options":["Starting out","Growing"]},
                  {"key":"contact_email","label":"Email address","type":"email","required":false,"maps_to":"business.contact_email"},
                  {"key":"agree","label":"I agree to the code of conduct","type":"checkbox","required":true}
                ]}]}
                """,
            });

        var page = await RenderedForm.GetAsync(client, $"/register/{key}");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Workshop Sign-up", page.Text);
        Assert.Contains("Between one and four.", page.Text);
        Assert.Equal("7", page.Version);

        var tooLong = await page.PostAsync(client, $"/register/{key}",
            new Dictionary<string, string> { ["legal_name"] = "Thirteen chars", ["seats"] = "9", ["track"] = "Growing", ["agree"] = "on" },
            idempotencyKey: RandomKey());
        var html = await tooLong.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains(""""href="#field-legal_name"""", html);   // max_length from the schema
        Assert.Contains(""""href="#field-seats"""", html);        // max from the schema

        var ok = await page.PostAsync(client, $"/register/{key}",
            new Dictionary<string, string> { ["legal_name"] = "Ada", ["seats"] = "2", ["track"] = "Growing", ["agree"] = "on" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(1, await SubmissionsWithKeyAsync(page.IdempotencyKey!));
    }

    // ---- the JSON surface in api/openapi.yaml, same validator, same function ----------------------------------------------------------------

    [Fact]
    public async Task The_form_definition_is_served_for_clients_that_render_it_themselves()
    {
        var (client, _) = await ClientAsync();

        var ok = await client.GetAsync("/api/public/forms/commercial_registration");
        var missing = await client.GetAsync("/api/public/forms/nope");

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var body = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        Assert.Equal("Business Registration Form", body.RootElement.GetProperty("title").GetString());
        Assert.Equal(1, body.RootElement.GetProperty("version").GetInt32());
        Assert.True(body.RootElement.GetProperty("schema").GetProperty("sections").GetArrayLength() > 0);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task The_JSON_submission_endpoint_is_idempotent_and_rejects_unknown_fields_with_400()
    {
        var (client, _) = await ClientAsync();
        var name = $"Json Path LLC {Guid.NewGuid():N}";
        var key = RandomKey();
        object Body(IDictionary<string, object> data) => new { form = "commercial_registration", version = 1, data };
        var data = PublicForms.ValidCommercial(name).ToDictionary(kv => kv.Key, kv => (object)kv.Value);

        HttpRequestMessage Post(object body, string? idem)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/api/public/submissions") { Content = System.Net.Http.Json.JsonContent.Create(body) };
            if (idem is not null) r.Headers.Add("Idempotency-Key", idem);
            return r;
        }

        var first = await client.SendAsync(Post(Body(data), key));
        var second = await client.SendAsync(Post(Body(data), key));
        data["favourite_colour"] = "teal";
        var unknown = await client.SendAsync(Post(Body(data), RandomKey()));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, await SubmissionsWithKeyAsync(key));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var error = await unknown.Content.ReadAsStringAsync();
        Assert.Contains("favourite_colour", error);
        Assert.Contains("validation_failed", error);
    }

    // ---- shell assets ----------------------------------------------------------------

    [Fact]
    public async Task The_stylesheet_is_built_from_the_published_design_tokens()
    {
        var (client, _) = await ClientAsync();
        var tokens = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(PublicForms.RepoRoot(), "design", "portico-tokens.json")));

        var page = await RenderedForm.GetAsync(client, Commercial);
        var href = Regex.Match(page.Html, """"<link[^>]*rel="stylesheet"[^>]*href="([^"]+)"""").Groups[1].Value;
        var css = await client.GetAsync(href);
        var text = await css.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        foreach (var token in tokens.RootElement.GetProperty("color").EnumerateObject())
            Assert.Matches($@"--color-{Regex.Escape(token.Name)}:\s*{Regex.Escape(token.Value.GetString()!)}\s*;", text);
        Assert.DoesNotContain("gradient", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("prefers-reduced-motion", text);
    }

    private static string RandomKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
