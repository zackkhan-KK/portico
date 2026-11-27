// Round 2 section A (accessibility), unit level (docs/reviews/W2.1-round2.md). No database.
// The wording of every message is part of the page a screen-reader user hears and reads in the summary.
using System.Text.RegularExpressions;
using Portico.Api.Features.Public;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class PublicIntakeRound2AUnitTests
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

    private static string Message(FormSchema schema, string field, string? value, IEnumerable<KeyValuePair<string, string?>>? baseline = null)
    {
        var pairs = (baseline ?? Valid()).Where(p => p.Key != field).ToList();
        if (value is not null) pairs.Add(new(field, value));
        return FormValidator.Validate(schema, pairs).AllErrors.Single(e => e.FieldKey == field).Message;
    }

    private static string Message(string field, string? value) => Message(Commercial(), field, value);

    private const string Small = """
        {"sections":[{"title":"t","fields":[
        {"key":"legal_name","label":"Name","type":"text","required":true,"max_length":5,"maps_to":"business.legal_name"},
        {"key":"seats","label":"Seats","type":"number","min":2,"max":4}]}]}
        """;

    // ---- A18: the link text names the field, for each of the typed fields ----------------------------------------------------------------

    [Fact] public void A18_email_invalid_names_the_field() => Assert.Equal("Email: enter your email address, like name@example.com", Message("contact_email", "nope"));
    [Fact] public void A18_email_missing_names_the_field() => Assert.Equal("Email: enter your email address, like name@example.com", Message("contact_email", null));
    [Fact] public void A18_phone_names_the_field() => Assert.Equal("Phone: enter a phone number, like (949) 555-0100", Message("contact_phone", "call me"));
    [Fact] public void A18_url_names_the_field() => Assert.Equal("Website: enter a web address starting with http:// or https://", Message("website", "ftp://x"));
    [Fact] public void A18_select_invalid_names_the_field() => Assert.Equal("Type of business: select one of the options", Message("business_type", "Pirate radio"));
    [Fact] public void A18_select_missing_names_the_field() => Assert.Equal("Select type of business", Message("business_type", null));

    // ---- A22: the date says choose; the ISO example belongs to the hint ----------------------------------------------------------------

    [Fact]
    public void A22_an_invalid_date_says_choose_a_date_with_the_field_name_and_no_iso_example()
    {
        var message = Message("start_date", "03/01/2024");

        Assert.Equal("Date business started in Lake Forest: choose a date", message);
        Assert.DoesNotContain("2026", message);
    }

    [Fact]
    public void A22_a_required_date_that_is_missing_says_the_same()
    {
        var schema = FormSchema.Parse("""
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
            {"key":"opened","label":"Opening day","type":"date","required":true}]}]}
            """);

        Assert.Equal("Opening day: choose a date", Message(schema, "opened", null, [new("legal_name", "A")]));
    }

    // ---- A19: bounds, lengths and characters say what to do ----------------------------------------------------------------

    [Fact] public void A19_a_number_under_the_minimum_says_the_number_to_enter() => Assert.Equal("Seats: enter a number of 2 or more", Message(FormSchema.Parse(Small), "seats", "1", [new("legal_name", "A")]));
    [Fact] public void A19_a_number_over_the_maximum_says_the_number_to_enter() => Assert.Equal("Seats: enter a number of 4 or less", Message(FormSchema.Parse(Small), "seats", "9", [new("legal_name", "A")]));
    [Fact] public void A19_a_number_that_is_not_a_number_says_to_enter_a_number() => Assert.Equal("Seats: enter a number", Message(FormSchema.Parse(Small), "seats", "many", [new("legal_name", "A")]));
    [Fact] public void A19_text_over_the_limit_says_to_shorten_it() => Assert.Equal("Shorten Name to 5 characters or fewer", Message(FormSchema.Parse(Small), "legal_name", "Sixsix", []));
    [Fact] public void A19_a_special_character_says_to_remove_it() => Assert.Equal("Remove special characters from Legal business name", Message("legal_name", "a\u200Bb"));

    [Fact]
    public void A19_the_seeded_minimum_reads_as_an_instruction()
    {
        Assert.Equal("Number of employees: enter a number of 0 or more", Message("employees", "-3"));
    }

    // ---- no message states only what is wrong ----------------------------------------------------------------

    [Fact]
    public void Every_message_for_the_seeded_form_starts_with_a_verb_or_names_its_field()
    {
        var bad = new Dictionary<string, string?>
        {
            ["contact_email"] = "x", ["contact_phone"] = "x", ["website"] = "x", ["start_date"] = "x", ["business_type"] = "x",
            ["employees"] = "-1", ["legal_name"] = "a\u200Bb",
        };
        var pairs = Valid().Where(p => !bad.ContainsKey(p.Key)).Concat(bad.Select(b => new KeyValuePair<string, string?>(b.Key, b.Value))).ToList();

        var errors = FormValidator.Validate(Commercial(), pairs).AllErrors;

        Assert.Equal(7, errors.Count);
        var verbs = new[] { "Enter ", "Select ", "Choose ", "Shorten ", "Remove ", "Tick " };
        Assert.All(errors, e =>
        {
            var field = Commercial().Find(e.FieldKey!)!;
            Assert.True(verbs.Any(v => e.Message.StartsWith(v, StringComparison.Ordinal)) || e.Message.StartsWith(field.Label + ": ", StringComparison.Ordinal), e.Message);
        });
    }
}
