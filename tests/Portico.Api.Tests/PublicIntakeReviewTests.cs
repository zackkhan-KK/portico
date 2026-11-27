// Review round 1 (sme-accessibility, sme-qa, sme-security), unit level. No database.
// Each test here was run red against the round-0 code (artifacts/w2/w2.1/red-review/) before the fix.
using System.Text.Json;
using System.Text.RegularExpressions;
using Portico.Api.Features.Public;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class PublicIntakeReviewTests
{
    private static FormSchema Commercial()
    {
        var sql = File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "db", "seed", "001_lakeforest.sql"));
        var m = Regex.Match(sql, @"'commercial_registration',\s*\d+,[^$]*?\$json\$(.*?)\$json\$", RegexOptions.Singleline);
        return FormSchema.Parse(m.Groups[1].Value);
    }

    private static List<KeyValuePair<string, string?>> Valid() =>
    [
        new("legal_name", "Acme"), new("business_type", "Retail"), new("address_line1", "1 Main"), new("city", "X"),
        new("state", "CA"), new("postal_code", "92630"), new("contact_name", "Pat"), new("contact_email", "pat@example.test"),
    ];

    private static string MessageFor(string field, string value)
    {
        var pairs = Valid().Where(p => p.Key != field).Append(new(field, value)).ToList();
        return FormValidator.Validate(Commercial(), pairs).Errors.Single(e => e.FieldKey == field).Message;
    }

    // ---- B8: messages say what to do ----------------------------------------------------------------

    [Fact]
    public void An_invalid_email_says_what_to_enter() =>
        Assert.Contains("name@example.com", MessageFor("contact_email", "nope"));

    [Fact]
    public void An_invalid_date_says_what_to_enter() =>
        Assert.Contains("2026-03-14", MessageFor("start_date", "03/01/2024"));

    [Fact]
    public void An_invalid_select_value_says_to_select_one_of_the_options() =>
        Assert.Contains("Select one of the options", MessageFor("business_type", "Pirate radio"));

    [Fact]
    public void A_missing_required_text_field_starts_with_an_instruction_not_a_verdict()
    {
        var pairs = Valid().Where(p => p.Key != "contact_name").ToList();
        var message = FormValidator.Validate(Commercial(), pairs).Errors.Single(e => e.FieldKey == "contact_name").Message;

        Assert.StartsWith("Enter ", message);
        Assert.Contains("contact name", message);
    }

    [Fact]
    public void A_missing_required_select_says_to_select()
    {
        var pairs = Valid().Where(p => p.Key != "business_type").ToList();

        Assert.StartsWith("Select ", FormValidator.Validate(Commercial(), pairs).Errors.Single(e => e.FieldKey == "business_type").Message);
    }

    // ---- C13: a flood of bad input is capped ----------------------------------------------------------------

    [Fact]
    public void More_than_twenty_problems_are_cut_to_twenty_and_a_count()
    {
        var pairs = Enumerable.Range(0, 45).Select(i => new KeyValuePair<string, string?>($"junk_{i}", "x")).ToList();

        var errors = FormValidator.Validate(Commercial(), pairs).Errors;

        Assert.Equal(21, errors.Count);
        Assert.Matches(@"and \d+ more", errors[^1].Message);
        Assert.Null(errors[^1].FieldKey);
    }

    [Fact]
    public void Twenty_problems_or_fewer_are_all_shown()
    {
        var pairs = Enumerable.Range(0, 5).Select(i => new KeyValuePair<string, string?>($"junk_{i}", "x")).ToList();

        var errors = FormValidator.Validate(Commercial(), pairs).Errors;

        Assert.DoesNotContain(errors, e => e.Message.Contains(" more"));
    }

    // ---- C16: invisible and misleading characters ----------------------------------------------------------------

    [Theory]
    [InlineData("pay\u202Epal")]            // right-to-left override (Cf): reorders text in a staff queue
    [InlineData("a\u2066b")]                // isolate (Cf)
    [InlineData("a\u200Bb")]                // zero-width space (Cf)
    [InlineData("a\u2028b")]                // line separator (Zl)
    [InlineData("a\u2029b")]                // paragraph separator (Zp)
    [InlineData("a\ud800b")]                // lone high surrogate (Cs)
    [InlineData("a\udc00b")]                // lone low surrogate (Cs)
    public void Invisible_or_misleading_characters_in_a_text_field_are_rejected(string value) =>
        Assert.Contains("not allowed", MessageFor("legal_name", value));

    [Theory]
    [InlineData("Caf\u00e9 \u5317\u4eac")]      // accents and CJK
    [InlineData("Shop \ud83d\ude00")]            // a surrogate PAIR is a valid emoji
    public void Ordinary_international_text_is_accepted(string value)
    {
        var pairs = Valid().Where(p => p.Key != "legal_name").Append(new("legal_name", value)).ToList();

        Assert.DoesNotContain(FormValidator.Validate(Commercial(), pairs).Errors, e => e.FieldKey == "legal_name");
    }

    [Fact]
    public void A_textarea_may_hold_newlines()
    {
        const string schema = """
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
            {"key":"notes","label":"Notes","type":"textarea"}]}]}
            """;
        var s = FormSchema.Parse(schema);

        Assert.True(FormValidator.Validate(s, [new("legal_name", "A"), new("notes", "line one\nline two")]).IsValid);
    }

    // ---- C15: what a public client is told about a form ----------------------------------------------------------------

    private static readonly string[] PublicFieldKeys = ["key", "label", "type", "required", "help", "options", "default", "min", "max", "max_length"];

    [Fact]
    public void The_public_projection_keeps_only_allow_listed_field_properties_and_never_maps_to()
    {
        var json = PublicFormProjection.Build(Commercial()).GetRawText();

        Assert.DoesNotContain("maps_to", json);
        using var doc = JsonDocument.Parse(json);
        foreach (var section in doc.RootElement.GetProperty("sections").EnumerateArray())
            foreach (var field in section.GetProperty("fields").EnumerateArray())
                foreach (var prop in field.EnumerateObject())
                    Assert.Contains(prop.Name, PublicFieldKeys);
    }

    [Fact]
    public void The_public_projection_still_describes_every_field_and_the_status_labels()
    {
        using var doc = JsonDocument.Parse(PublicFormProjection.Build(Commercial()).GetRawText());
        var keys = doc.RootElement.GetProperty("sections").EnumerateArray()
            .SelectMany(s => s.GetProperty("fields").EnumerateArray()).Select(f => f.GetProperty("key").GetString()).ToList();

        Assert.Equal(Commercial().Fields.Select(f => f.Key), keys);
        Assert.Contains(doc.RootElement.GetProperty("statuses").EnumerateArray(), s => s.GetProperty("key").GetString() == "accepted");
        Assert.Equal(9, doc.RootElement.GetProperty("sections").EnumerateArray().First().GetProperty("fields").EnumerateArray()
            .First(f => f.GetProperty("key").GetString() == "business_type").GetProperty("options").GetArrayLength());
    }

    // ---- B9: autocomplete tokens come from maps_to ----------------------------------------------------------------

    [Theory]
    [InlineData("legal_name", "organization")]
    [InlineData("contact_name", "name")]
    [InlineData("address_line1", "address-line1")]
    [InlineData("address_line2", "address-line2")]
    [InlineData("city", "address-level2")]
    [InlineData("state", "address-level1")]
    [InlineData("postal_code", "postal-code")]
    [InlineData("contact_email", "email")]
    [InlineData("contact_phone", "tel")]
    [InlineData("website", "url")]
    public void Autocomplete_is_derived_from_the_field_mapping(string key, string token) =>
        Assert.Equal(token, Commercial().Find(key)!.Autocomplete);

    [Fact]
    public void A_field_with_no_matching_mapping_has_no_autocomplete_token()
    {
        Assert.Null(Commercial().Find("business_type")!.Autocomplete);
        Assert.Null(Commercial().Find("employees")!.Autocomplete);
        Assert.Null(Commercial().Find("dba")!.Autocomplete);
    }

    // ---- C16: the client address ----------------------------------------------------------------

    [Theory]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("fe80::1%5", "fe80::1")]
    [InlineData("2001:db8::7", "2001:db8::7")]
    public void The_stored_client_address_has_no_zone_id_and_no_v4_mapping(string raw, string expected) =>
        Assert.Equal(expected, PublicFormService.ClientIp(System.Net.IPAddress.Parse(raw)));

    [Fact]
    public void No_address_is_no_address() => Assert.Null(PublicFormService.ClientIp(null));

    // ---- C16: the hex gate is anchored ----------------------------------------------------------------

    [Theory]
    [InlineData("#115c47\\n")]              // a trailing newline slips past ^...$ in .NET
    [InlineData("#115c47\\u0000")]
    [InlineData(" #115c47")]
    public void A_hex_colour_with_anything_after_it_is_not_a_hex_colour(string value)
    {
        var brand = BrandPalette.From(JsonDocument.Parse($$"""{"primary":"{{value}}"}""").RootElement.Clone(), DesignTokens.LoadEmbedded());

        Assert.Null(brand.Accent);
    }

    // ---- G: the contrast gate decides per colour ----------------------------------------------------------------

    [Fact]
    public void A_good_accent_survives_next_to_a_bad_ink_and_the_css_names_only_the_accent()
    {
        var brand = BrandPalette.From(JsonDocument.Parse("""{"primary":"#115c47","ink":"#ffff00"}""").RootElement.Clone(), DesignTokens.LoadEmbedded());

        Assert.Equal("#115c47", brand.Accent);
        Assert.Null(brand.Ink);
        Assert.Equal(":root{--color-accent:#115c47}", brand.Css);
    }

    [Fact]
    public void A_good_ink_survives_next_to_a_bad_accent()
    {
        var brand = BrandPalette.From(JsonDocument.Parse("""{"primary":"#aaccee","ink":"#0b1f3a"}""").RootElement.Clone(), DesignTokens.LoadEmbedded());

        Assert.Null(brand.Accent);
        Assert.Equal(":root{--color-ink:#0b1f3a}", brand.Css);
    }
}
