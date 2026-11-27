// Round 1 review (docs/reviews/W2.1-round1.md), the checks that need no database. Item numbers are that file's.
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Portico.Api.Features.Public;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class PublicIntakeRound1UnitTests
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

    private static string ErrorFor(string field, string? value)
    {
        var pairs = Valid().Where(p => p.Key != field).ToList();
        if (value is not null) pairs.Add(new(field, value));
        return FormValidator.Validate(Commercial(), pairs).Errors.Single(e => e.FieldKey == field).Message;
    }

    private static BrandPalette Brand(string json) =>
        BrandPalette.From(JsonDocument.Parse(json).RootElement.Clone(), DesignTokens.LoadEmbedded());

    // ---- 8: messages say what to do ----------------------------------------------------------------

    [Fact] public void Item8_a_bad_email_says_what_to_enter() => Assert.Equal("Email: enter your email address, like name@example.com", ErrorFor("contact_email", "nope"));
    [Fact] public void Item8_a_missing_email_says_what_to_enter() => Assert.Equal("Email: enter your email address, like name@example.com", ErrorFor("contact_email", null));
    [Fact] public void Item8_a_bad_date_says_what_to_enter() => Assert.Equal("Date business started in Lake Forest: choose a date", ErrorFor("start_date", "03/01/2024"));
    [Fact] public void Item8_a_bad_choice_says_to_select_one_of_the_options() => Assert.Equal("Type of business: select one of the options", ErrorFor("business_type", "Pirate radio"));

    [Fact]
    public void Item8_a_missing_required_text_or_choice_starts_with_enter_or_select()
    {
        Assert.StartsWith("Enter ", ErrorFor("contact_name", null));
        Assert.StartsWith("Select ", ErrorFor("business_type", null));
    }

    // ---- 9: autocomplete from maps_to ----------------------------------------------------------------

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
    public void Item9_autocomplete_comes_from_the_field_mapping(string key, string token) =>
        Assert.Equal(token, Commercial().Find(key)!.Autocomplete);

    [Theory]
    [InlineData("business_type")]
    [InlineData("employees")]
    [InlineData("dba")]          // maps to business.dba: no honest token, so none
    public void Item9_a_field_with_no_matching_token_has_none(string key) => Assert.Null(Commercial().Find(key)!.Autocomplete);

    // ---- 12: key length (the payload-hash binding needs a migration: see the report) ----------------------------------------------------------------

    [Theory]
    [InlineData("a:b.c_d-e1a:b.c_d-e1ab", true)]      // 22
    [InlineData("a:b.c_d-e1a:b.c_d-e1a", false)]      // 21
    [InlineData("e2e-1764200000000", false)]
    public void Item12_a_client_key_needs_at_least_22_characters(string key, bool ok) => Assert.Equal(ok, PublicFormService.IsClientKeyShape(key));

    // ---- 13: cap the list, clip the echo ----------------------------------------------------------------

    [Fact]
    public void Item13_sixty_problems_become_twenty_and_a_count()
    {
        var junk = Enumerable.Range(0, 60).Select(i => new KeyValuePair<string, string?>($"junk_{i}", "x")).ToList();

        var outcome = FormValidator.Validate(Commercial(), junk);

        Assert.Equal(21, outcome.Errors.Count);
        Assert.True(outcome.AllErrors.Count > 60);           // inline marking still knows every field
        Assert.Equal($"and {outcome.AllErrors.Count - 20} more", outcome.Errors[^1].Message);
    }

    [Fact]
    public void Item13_twenty_or_fewer_problems_are_all_shown_with_no_count()
    {
        var junk = Enumerable.Range(0, 5).Select(i => new KeyValuePair<string, string?>($"junk_{i}", "x")).ToList();

        Assert.DoesNotContain(FormValidator.Validate(Commercial(), junk).Errors, e => e.Message.StartsWith("and ", StringComparison.Ordinal));
    }

    [Fact]
    public void Item13_a_long_unknown_name_is_clipped_to_eighty_characters_in_its_message()
    {
        var outcome = FormValidator.Validate(Commercial(), [new(new string('z', 500), "x")]);

        var message = outcome.Errors.First(e => e.FieldKey is null).Message;
        Assert.DoesNotContain(new string('z', 81), message);
        Assert.Contains(new string('z', 80), message);
    }

    // ---- 15: the public projection ----------------------------------------------------------------

    [Fact]
    public void Item15_the_projection_keeps_only_the_allow_listed_field_properties()
    {
        const string schema = """
            {"internal_note":"hide","sections":[{"title":"You","secret_section":"hide","fields":[
              {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name","internal":"hide",
               "max_length":40,"help":"h","default":"d"},
              {"key":"n","label":"N","type":"number","min":1,"max":4},
              {"key":"s","label":"S","type":"select","options":["a","b"]}]}],
             "statuses":[{"key":"accepted","label":"Registered","on_enter":"hide"}],"on_accepted":{"generate_document":"x"}}
            """;

        var text = PublicFormProjection.Build(FormSchema.Parse(schema)).GetRawText();

        foreach (var hidden in new[] { "maps_to", "internal", "secret_section", "on_accepted", "on_enter", "generate_document", "hide" })
            Assert.DoesNotContain(hidden, text);
        using var doc = JsonDocument.Parse(text);
        var fields = doc.RootElement.GetProperty("sections")[0].GetProperty("fields");
        Assert.Equal(new[] { "default", "help", "key", "label", "max_length", "required", "type" },
            fields[0].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(new[] { "key", "label", "max", "min", "type" }, fields[1].EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(2, fields[2].GetProperty("options").GetArrayLength());
    }

    // ---- 16: hardening ----------------------------------------------------------------

    [Theory]
    [InlineData("#115c47\\n")]       // JSON escape: a trailing newline slips past ^...$
    [InlineData("#115c47\\u0000")]
    [InlineData("#115c47 ")]
    public void Item16_a_hex_colour_with_anything_after_it_is_not_one(string value) =>
        Assert.Null(Brand("{\"primary\":\"" + value + "\"}").Accent);

    [Theory]
    [InlineData("help@city.example", true)]
    [InlineData("a?b@city.example", false)]
    [InlineData("a&b@city.example", false)]
    [InlineData("a,b@city.example", false)]
    [InlineData("a;b@city.example", false)]
    [InlineData("a%b@city.example", false)]
    [InlineData("help@city.example\n", false)]
    public void Item16_the_support_email_excludes_query_and_list_characters(string email, bool ok) =>
        Assert.Equal(ok, TenantView.IsSafeEmail(email));

    [Theory]
    [InlineData("pay\u202Epal")]  // right-to-left override (Cf)
    [InlineData("a\u2066b")]  // isolate (Cf)
    [InlineData("a\u200Bb")]  // zero-width space (Cf)
    [InlineData("a\u2028b")]  // line separator (Zl)
    [InlineData("a\u2029b")]  // paragraph separator (Zp)
    public void Item16_format_separator_and_surrogate_characters_are_refused_outside_a_textarea(string value) =>
        Assert.Equal("Remove special characters from Legal business name", ErrorFor("legal_name", value));

    // xunit's theory serialiser replaces an unpaired surrogate with U+FFFD, so these are built at run time.
    [Theory]
    [InlineData(0xD800)]   // lone high surrogate (Cs)
    [InlineData(0xDC00)]   // lone low surrogate (Cs)
    public void Item16_an_unpaired_surrogate_is_refused_outside_a_textarea(int code) =>
        Assert.Equal("Remove special characters from Legal business name", ErrorFor("legal_name", "a" + (char)code + "b"));

    [Theory]
    [InlineData("Caf\u00e9 \u5317\u4eac")]
    [InlineData("Shop \ud83d\ude00")]  // a surrogate PAIR is an ordinary emoji
    public void Item16_ordinary_international_text_is_accepted(string value)
    {
        var pairs = Valid().Where(p => p.Key != "legal_name").Append(new("legal_name", value)).ToList();

        Assert.True(FormValidator.Validate(Commercial(), pairs).IsValid);
    }

    [Fact]
    public void Item16_a_textarea_may_hold_newlines_and_the_other_categories()
    {
        var s = FormSchema.Parse("""
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
            {"key":"notes","label":"Notes","type":"textarea"}]}]}
            """);

        Assert.True(FormValidator.Validate(s, [new("legal_name", "A"), new("notes", "one\ntwo\u200Bthree")]).IsValid);
    }

    [Fact]
    public void Item16_a_lone_surrogate_from_the_JSON_reader_is_reported_as_malformed_not_thrown()
    {
        using var doc = JsonDocument.Parse("""{"legal_name":"bad \ud800 half","ok":"fine"}""");

        var read = SubmissionJson.Read(doc.RootElement);

        Assert.True(read.Malformed);
    }

    [Fact]
    public void Item16_well_formed_JSON_values_become_pairs_with_numbers_and_booleans_as_text()
    {
        using var doc = JsonDocument.Parse("""{"a":"x","n":3,"t":true,"f":false,"z":null,"o":{}}""");

        var read = SubmissionJson.Read(doc.RootElement);

        Assert.False(read.Malformed);
        Assert.Equal(new[] { "a=x", "f=false", "n=3", "t=true", "z=" },
            read.Pairs.Select(p => $"{p.Key}={p.Value}").Order());
        Assert.Contains(read.Invalid, e => e.Message.Contains("string, number or boolean"));
    }

    [Theory]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("fe80::1%5", "fe80::1")]
    [InlineData("2001:db8::7", "2001:db8::7")]
    public void Item16_the_stored_address_has_no_zone_id_and_no_v4_mapping(string raw, string expected) =>
        Assert.Equal(expected, PublicFormService.ClientIp(IPAddress.Parse(raw)));

    [Fact] public void Item16_no_address_is_no_address() => Assert.Null(PublicFormService.ClientIp(null));

    [Fact]
    public void Item16_the_antiforgery_cookie_is_always_secure()
    {
        var services = new ServiceCollection().AddOptions().AddLogging().AddDataProtection().Services;
        services.AddPorticoWeb();

        var options = services.BuildServiceProvider().GetRequiredService<IOptions<AntiforgeryOptions>>().Value;

        Assert.Equal(CookieSecurePolicy.Always, options.Cookie.SecurePolicy);
    }

    // ---- 3g: a good accent beside a bad ink ----------------------------------------------------------------

    [Fact]
    public void Item3g_a_good_accent_survives_next_to_a_bad_ink()
    {
        var brand = Brand("""{"primary":"#115c47","ink":"#ffff00"}""");

        Assert.Equal("#115c47", brand.Accent);
        Assert.Null(brand.Ink);
        Assert.Equal(":root{--color-accent:#115c47}", brand.Css);
    }

    [Fact]
    public void Item3g_a_brand_that_fails_everywhere_produces_no_css_at_all() =>
        Assert.Null(Brand("""{"primary":"#aaccee","ink":"#ffff00"}""").Css);
}
