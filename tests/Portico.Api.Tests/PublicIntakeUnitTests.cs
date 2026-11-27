// Unit tests for the parts of public intake that need no database: the schema parser, the
// server-side validator, the brand-colour gate and the idempotency-key shapes. They run against the
// REAL seed (db/seed/001_lakeforest.sql), so a change to either form is exercised here too.
//
// The integration tests (PublicRegistrationTests) prove the same rules through HTTP and Postgres.
using System.Text.Json;
using System.Text.RegularExpressions;
using Portico.Api.Features.Public;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class PublicIntakeUnitTests
{
    private static string SeededSchema(string key)
    {
        var sql = File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "db", "seed", "001_lakeforest.sql"));
        var m = Regex.Match(sql, $@"'{key}',\s*\d+,[^$]*?\$json\$(.*?)\$json\$", RegexOptions.Singleline);
        Assert.True(m.Success, $"seed has no form {key}");
        return m.Groups[1].Value;
    }

    private static FormSchema Commercial() => FormSchema.Parse(SeededSchema("commercial_registration"));
    private static FormSchema Home() => FormSchema.Parse(SeededSchema("home_occupancy"));

    private static List<KeyValuePair<string, string?>> Pairs(params (string, string?)[] p) =>
        p.Select(x => new KeyValuePair<string, string?>(x.Item1, x.Item2)).ToList();

    private static List<KeyValuePair<string, string?>> ValidCommercial() => Pairs(
        ("legal_name", "Acme"), ("business_type", "Retail"), ("address_line1", "1 Main"), ("city", "X"),
        ("state", "CA"), ("postal_code", "92630"), ("contact_name", "Pat"), ("contact_email", "pat@example.test"));

    private static string[] Fields(ValidationOutcome o) => o.Errors.Select(e => e.FieldKey ?? "(form)").Order().ToArray();

    // ---- parsing ----------------------------------------------------------------

    [Fact]
    public void Both_seeded_forms_parse_with_no_form_specific_code()
    {
        Assert.Contains(Commercial().Fields, f => f.Key == "business_type" && f.Options.Count == 9);
        Assert.Contains(Home().Fields, f => f.Key == "cert_ordinance" && f is { Type: "checkbox", Required: true });
        Assert.Contains(Commercial().Fields, f => f is { Key: "documents", IsCollected: false });
    }

    [Theory]
    [InlineData("""{"sections":[{"title":"x","fields":[{"key":"a","label":"A","type":"hologram"}]}]}""")]
    [InlineData("""{"sections":[{"title":"x","fields":[{"key":"A B","label":"A","type":"text"}]}]}""")]
    [InlineData("""{"sections":[{"title":"x","fields":[{"key":"a","label":"","type":"text"}]}]}""")]
    [InlineData("""{"sections":[{"title":"x","fields":[{"key":"a","label":"A","type":"select"}]}]}""")]
    [InlineData("""{"sections":[{"title":"x","fields":[{"key":"a","label":"A","type":"text"},{"key":"a","label":"B","type":"text"}]}]}""")]
    [InlineData("""{"sections":[{"title":"x","fields":[{"key":"a","label":"A","type":"text"}]}]}""")]   // nothing maps to the business name
    [InlineData("[]")]
    [InlineData("not json")]
    public void A_schema_the_parser_does_not_fully_understand_is_refused_whole(string json) =>
        Assert.Throws<FormSchemaException>(() => FormSchema.Parse(json));

    // ---- required, types, enums, lengths ----------------------------------------------------------------

    [Fact]
    public void A_complete_commercial_submission_is_valid_and_typed()
    {
        var fields = ValidCommercial();
        fields.Add(new("employees", "12"));
        fields.Add(new("start_date", "2024-02-29"));

        var outcome = FormValidator.Validate(Commercial(), fields);

        Assert.True(outcome.IsValid, string.Join("; ", outcome.Errors.Select(e => e.Message)));
        Assert.Equal(12L, outcome.Data["employees"]);
        Assert.Equal("2024-02-29", outcome.Data["start_date"]);
        Assert.Equal(false, outcome.Data["newsletter"]);          // an unposted checkbox is an explicit no
        Assert.False(outcome.Data.ContainsKey("dba"));            // an optional blank is omitted, not stored as ""
    }

    [Fact]
    public void Every_missing_required_field_is_reported_once_each()
    {
        var outcome = FormValidator.Validate(Commercial(), Pairs(("postal_code", "  ")));

        Assert.Equal(
            new[] { "address_line1", "business_type", "city", "contact_email", "contact_name", "legal_name", "postal_code", "state" },
            Fields(outcome));
    }

    [Fact]
    public void An_unknown_field_is_rejected_not_stripped_and_named()
    {
        var fields = ValidCommercial();
        fields.Add(new("favourite_colour", "teal"));

        var outcome = FormValidator.Validate(Commercial(), fields);

        Assert.False(outcome.IsValid);
        Assert.Contains(outcome.Errors, e => e.FieldKey is null && e.Message.Contains("favourite_colour"));
        Assert.DoesNotContain("favourite_colour", outcome.Data.Keys);
    }

    [Theory]
    [InlineData("tenant_id")]
    [InlineData("status")]
    [InlineData("__proto__")]
    [InlineData("F.legal_name")]
    [InlineData("legal_name ")]          // a near miss is still not the field
    [InlineData("documents")]            // the attachment field is not collected by this slice
    public void Names_that_are_not_exactly_a_collected_field_are_rejected(string name)
    {
        var fields = ValidCommercial();
        fields.Add(new(name, "x"));

        Assert.Contains(Fields(FormValidator.Validate(Commercial(), fields)), f => f == "(form)");
    }

    [Fact]
    public void A_field_sent_twice_is_an_error_not_last_one_wins()
    {
        var fields = ValidCommercial();
        fields.Add(new("legal_name", "Second"));

        var outcome = FormValidator.Validate(Commercial(), fields);

        Assert.Contains(outcome.Errors, e => e.FieldKey == "legal_name");
    }

    [Theory]
    [InlineData("business_type", "Pirate radio")]
    [InlineData("business_type", "retail")]                  // enum match is exact
    [InlineData("contact_email", "no-at-sign")]
    [InlineData("contact_email", "a@b")]
    [InlineData("employees", "-1")]
    [InlineData("employees", "many")]
    [InlineData("employees", "1e3")]
    [InlineData("start_date", "2024-02-30")]
    [InlineData("start_date", "03/01/2024")]
    [InlineData("website", "ftp://example.test")]
    [InlineData("website", "javascript:alert(1)")]
    [InlineData("website", "//example.test")]
    [InlineData("contact_phone", "call me")]
    [InlineData("contact_phone", "12")]
    [InlineData("newsletter", "maybe")]
    [InlineData("legal_name", "has\u0000nul")]
    [InlineData("legal_name", "has\nnewline")]
    public void A_value_the_schema_does_not_allow_is_an_error_on_that_field(string field, string value)
    {
        var fields = ValidCommercial().Where(p => p.Key != field).ToList();
        fields.Add(new(field, value));

        Assert.Contains(FormValidator.Validate(Commercial(), fields).Errors, e => e.FieldKey == field);
    }

    [Fact]
    public void Text_longer_than_the_default_limit_is_refused_and_a_schema_limit_wins_when_lower()
    {
        var long1 = ValidCommercial().Where(p => p.Key != "legal_name").Append(new("legal_name", new string('x', FormValidator.DefaultTextLength + 1))).ToList();
        Assert.Contains(FormValidator.Validate(Commercial(), long1).Errors, e => e.FieldKey == "legal_name");

        const string schema = """
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"max_length":5,"maps_to":"business.legal_name"},
            {"key":"seats","label":"Seats","type":"number","min":1,"max":4}]}]}
            """;
        var s = FormSchema.Parse(schema);
        Assert.Contains(FormValidator.Validate(s, Pairs(("legal_name", "Sixsix"))).Errors, e => e.FieldKey == "legal_name");
        Assert.True(FormValidator.Validate(s, Pairs(("legal_name", "Five5"), ("seats", "4"))).IsValid);
        Assert.Contains(FormValidator.Validate(s, Pairs(("legal_name", "ok"), ("seats", "5"))).Errors, e => e.FieldKey == "seats");
        Assert.Contains(FormValidator.Validate(s, Pairs(("legal_name", "ok"), ("seats", "0"))).Errors, e => e.FieldKey == "seats");
    }

    [Fact]
    public void A_schema_cannot_raise_a_length_limit_past_the_hard_cap()
    {
        const string schema = """
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"max_length":100000,"maps_to":"business.legal_name"}]}]}
            """;

        var outcome = FormValidator.Validate(FormSchema.Parse(schema), Pairs(("legal_name", new string('x', FormValidator.HardMaxLength + 1))));

        Assert.Contains(outcome.Errors, e => e.FieldKey == "legal_name");
    }

    [Fact]
    public void Every_self_certification_must_be_ticked()
    {
        var all = Pairs(("legal_name", "A"), ("business_type", "B"), ("address_line1", "C"), ("city", "D"), ("postal_code", "92630"),
            ("contact_name", "E"), ("contact_email", "e@example.test"),
            ("cert_no_employees", "on"), ("cert_no_signage", "on"), ("cert_no_customers", "on"), ("cert_ordinance", "on"));
        Assert.True(FormValidator.Validate(Home(), all).IsValid);

        foreach (var cert in new[] { "cert_no_employees", "cert_no_signage", "cert_no_customers", "cert_ordinance" })
        {
            Assert.Contains(FormValidator.Validate(Home(), all.Where(p => p.Key != cert).ToList()).Errors, e => e.FieldKey == cert);
            Assert.Contains(FormValidator.Validate(Home(), all.Where(p => p.Key != cert).Append(new(cert, "false")).ToList()).Errors, e => e.FieldKey == cert);
        }
    }

    // ---- idempotency keys ----------------------------------------------------------------

    [Fact]
    public void Issued_keys_carry_at_least_128_bits_and_never_repeat()
    {
        var keys = Enumerable.Range(0, 200).Select(_ => PublicFormService.NewIdempotencyKey()).ToList();

        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(keys, k =>
        {
            Assert.True(PublicFormService.IsIssuedKeyShape(k));
            Assert.True(Convert.FromBase64String(k.Replace('-', '+').Replace('_', '/') + "=").Length * 8 >= 128);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("0123456789012345678901 ")]
    [InlineData("0123456789012345678901'")]
    public void Keys_the_page_would_not_issue_are_not_accepted_from_a_page(string? key) =>
        Assert.False(PublicFormService.IsIssuedKeyShape(key));

    [Theory]
    [InlineData("e2e-1764200000000-0123456789", true)]
    [InlineData("a:b.c_d-e1a:b.c_d-e1a", true)]        // exactly 22
    [InlineData("a:b.c_d-e1a:b.c_d-e1", false)]        // 21: under the floor (review item 12)
    [InlineData("e2e-1764200000000", false)]
    [InlineData("short", false)]
    [InlineData("has space in it", false)]
    public void API_clients_may_choose_their_own_key_within_a_safe_alphabet(string key, bool ok) =>
        Assert.Equal(ok, PublicFormService.IsClientKeyShape(key));

    // ---- brand colours and tokens ----------------------------------------------------------------

    private static DesignTokens Tokens() => DesignTokens.LoadEmbedded();

    private static BrandPalette Brand(string json) =>
        BrandPalette.From(JsonDocument.Parse(json).RootElement.Clone(), Tokens());

    [Fact]
    public void A_brand_that_clears_the_contrast_pairs_is_used()
    {
        var brand = Brand("""{"primary":"#115c47","ink":"#0b1f3a"}""");

        Assert.Equal("#115c47", brand.Accent);
        Assert.Equal("#0b1f3a", brand.Ink);
        Assert.Equal(":root{--color-accent:#115c47;--color-ink:#0b1f3a}", brand.Css);
    }

    [Theory]
    [InlineData("""{"primary":"#aaccee"}""")]                       // pale: white text on it fails
    [InlineData("""{"ink":"#ffff00"}""")]                           // yellow text on white fails
    [InlineData("""{"primary":"#115c47;}body{display:none"}""")]    // not a hex colour at all
    [InlineData("""{"primary":"url(javascript:x)"}""")]
    [InlineData("""{"primary":"#115c4"}""")]
    [InlineData("""{"primary":12}""")]
    public void A_brand_colour_that_would_hurt_readability_or_is_not_a_hex_colour_is_dropped(string json)
    {
        var brand = Brand(json);

        Assert.Null(brand.Accent);
        Assert.Null(brand.Ink);
        Assert.Null(brand.Css);
    }

    [Fact]
    public void The_embedded_tokens_are_the_published_file_and_every_declared_pair_meets_its_minimum()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "design", "portico-tokens.json")));
        var tokens = Tokens();

        foreach (var c in file.RootElement.GetProperty("color").EnumerateObject())
            Assert.Equal(c.Value.GetString(), tokens.Colors[c.Name]);

        foreach (var p in file.RootElement.GetProperty("contrastPairs").EnumerateArray())
        {
            var min = p.GetProperty("use").GetString() == "non-text" ? 3.0 : 4.5;
            var ratio = Wcag.Contrast(tokens.Colors[p.GetProperty("fg").GetString()!], tokens.Colors[p.GetProperty("bg").GetString()!]);
            Assert.True(ratio >= min, $"{p} is {ratio:0.00}:1");
        }
    }

    [Fact]
    public void Generated_css_declares_every_token_and_the_stylesheet_has_no_literal_colours_or_gradients()
    {
        var assets = new SiteAssets(Tokens());

        foreach (var (name, hex) in Tokens().Colors)
            Assert.Contains($"--color-{name}:{hex};", assets.Css);
        var body = assets.Css[(assets.Css.IndexOf('\n', assets.Css.IndexOf(":root{")) + 1)..];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", body);
        Assert.DoesNotContain("gradient", assets.Css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("box-shadow", assets.Css, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("prefers-reduced-motion", assets.Css);
        Assert.Matches(@"^/assets/portico\.css\?v=[0-9a-f]{12}$", assets.CssUrl);
    }
}
