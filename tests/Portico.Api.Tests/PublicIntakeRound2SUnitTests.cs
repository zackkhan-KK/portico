// Round 2 section S (security), unit level (docs/reviews/W2.1-round2.md). No database.
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Portico.Api.Features.Public;
using Portico.Api.Infrastructure.Session;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class PublicIntakeRound2SUnitTests
{
    private sealed class TestingEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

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

    private static ValidationOutcome With(string field, string value) =>
        FormValidator.Validate(Commercial(), Valid().Where(p => p.Key != field).Append(new(field, value)).ToList());

    private const string Textarea = """
        {"sections":[{"title":"t","fields":[
        {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
        {"key":"notes","label":"Notes","type":"textarea"}]}]}
        """;

    // ---- S10: a cut name must stay valid Unicode ----------------------------------------------------------------

    [Fact]
    public void S10_clip_never_splits_a_surrogate_pair()
    {
        var name = new string('a', 79) + "\U0001F600" + "tail";     // the emoji's two UTF-16 units sit at positions 79 and 80

        var clipped = FormValidator.Clip(name);

        new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(clipped);     // throws on a lone surrogate
        Assert.StartsWith(new string('a', 79), clipped);
        Assert.True(clipped.Length <= FormValidator.MaxEchoedNameLength + 3);
    }

    [Fact]
    public void S10_clip_leaves_a_short_name_and_a_plain_long_name_alone_and_cuts_at_eighty()
    {
        Assert.Equal("short", FormValidator.Clip("short"));
        Assert.StartsWith(new string('z', 80), FormValidator.Clip(new string('z', 500)));
        Assert.DoesNotContain(new string('z', 81), FormValidator.Clip(new string('z', 500)));
    }

    // ---- S11: one cap for every kind of error ----------------------------------------------------------------

    [Fact]
    public void S11_cap_keeps_twenty_and_adds_a_count_for_any_list()
    {
        var many = Enumerable.Range(0, 300).Select(i => new FieldError($"f{i}", "x")).ToList();

        var capped = FormValidator.Cap(many);

        Assert.Equal(21, capped.Count);
        Assert.Matches(@"^and 280 more", capped[^1].Message);
        Assert.Null(capped[^1].FieldKey);
    }

    [Fact]
    public void S11_cap_leaves_a_short_list_alone()
    {
        var few = Enumerable.Range(0, 20).Select(i => new FieldError($"f{i}", "x")).ToList();

        Assert.Equal(few, FormValidator.Cap(few));
    }

    // ---- S13: anchors that mean the whole string ----------------------------------------------------------------

    [Fact]
    public void S13_a_tenant_slug_with_a_trailing_newline_is_not_a_slug()
    {
        // The tenant-from-host rule moved to PublicUrls (W1.1c): one label under the configured base domain.
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Public:BaseUrlTemplate"] = "https://{tenant}.portico.app" }).Build();
        var urls = Portico.Api.Infrastructure.Http.PublicUrls.Create(config, new TestingEnvironment());

        Assert.Equal("lakeforest", urls.TenantSlug("lakeforest.portico.app"));
        Assert.Null(urls.TenantSlug("lakeforest\n.portico.app"));
    }

    [Fact]
    public void S13_a_field_key_with_a_trailing_newline_is_not_a_key()
    {
        const string schema = """
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name\n","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"}]}]}
            """;

        Assert.Throws<FormSchemaException>(() => FormSchema.Parse(schema));
    }

    // ---- S14: bidi controls everywhere, joiners where scripts need them ----------------------------------------------------------------

    [Theory]
    [InlineData(0x202A)] [InlineData(0x202B)] [InlineData(0x202C)] [InlineData(0x202D)] [InlineData(0x202E)]
    [InlineData(0x2066)] [InlineData(0x2067)] [InlineData(0x2068)] [InlineData(0x2069)]
    public void S14_bidi_controls_are_refused_in_a_textarea_too(int code)
    {
        var schema = FormSchema.Parse(Textarea);

        var outcome = FormValidator.Validate(schema, [new("legal_name", "A"), new("notes", "x" + char.ConvertFromUtf32(code) + "y")]);

        Assert.Contains(outcome.AllErrors, e => e.FieldKey == "notes");
    }

    [Fact]
    public void S14_a_textarea_still_takes_newlines_and_a_zero_width_space()
    {
        var schema = FormSchema.Parse(Textarea);

        Assert.True(FormValidator.Validate(schema, [new("legal_name", "A"), new("notes", "one\ntwo\u200Bthree")]).IsValid);
    }

    [Theory]
    [InlineData("\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645")]     // Persian: a zero-width non-joiner is part of the word
    [InlineData("\u0915\u094D\u200D\u0937")]                              // Devanagari: a zero-width joiner makes the conjunct
    [InlineData("\U0001F468\u200D\U0001F469\u200D\U0001F467")]           // an emoji family is joined with ZWJ
    public void S14_joiners_are_accepted_in_a_single_line_field(string value) =>
        Assert.DoesNotContain(With("legal_name", value).AllErrors, e => e.FieldKey == "legal_name");

    [Theory]
    [InlineData("a\u200Bb")]      // zero-width space is still refused
    [InlineData("a\u2060b")]      // word joiner
    [InlineData("a\uFEFFb")]      // byte order mark
    public void S14_other_invisible_characters_are_still_refused_in_a_single_line_field(string value) =>
        Assert.Contains(With("legal_name", value).AllErrors, e => e.FieldKey == "legal_name");

    // ---- S15: the public projection checks types, not just names ----------------------------------------------------------------

    [Fact]
    public void S15_a_property_of_the_wrong_type_is_dropped_not_copied()
    {
        const string schema = """
            {"description":{"x":1},"sections":[{"title":["no"],"fields":[
              {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
              {"key":"extra","label":"Extra","type":"text","required":"yes",
               "help":{"nested":"object"},"default":[1,2],"min":"3","max":true,"max_length":"40"},
              {"key":"s","label":"S","type":"select","options":["a",5,{"b":1},"c",null]},
              {"key":"ok","label":"Fine","type":"number","required":true,"min":1,"max":9,"max_length":5,"default":3}]}],
             "statuses":[{"key":"accepted","label":"Registered"},{"key":7,"label":"x"},{"key":"declined","label":{"o":1}}]}
            """;

        using var doc = JsonDocument.Parse(PublicFormProjection.Build(FormSchema.Parse(schema)).GetRawText());
        var root = doc.RootElement;
        var fields = root.GetProperty("sections")[0].GetProperty("fields");   // [0] legal_name, [1] extra, [2] select, [3] number

        Assert.False(root.TryGetProperty("description", out _));
        Assert.False(root.GetProperty("sections")[0].TryGetProperty("title", out _));
        Assert.Equal(new[] { "key", "label", "type" }, fields[1].EnumerateObject().Select(p => p.Name).Order());   // required/help/default/min/max/max_length all mistyped
        Assert.Equal(new[] { "a", "c" }, fields[2].GetProperty("options").EnumerateArray().Select(o => o.GetString()));
        Assert.Equal(new[] { "default", "key", "label", "max", "max_length", "min", "required", "type" }, fields[3].EnumerateObject().Select(p => p.Name).Order());
        var statuses = root.GetProperty("statuses");
        Assert.Equal(1, statuses.GetArrayLength());       // only the well-typed status survives
        Assert.Equal("accepted", statuses[0].GetProperty("key").GetString());
    }

    [Fact]
    public void S15_a_boolean_default_for_a_checkbox_is_kept()
    {
        const string schema = """
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
            {"key":"news","label":"News","type":"checkbox","default":true}]}]}
            """;

        using var doc = JsonDocument.Parse(PublicFormProjection.Build(FormSchema.Parse(schema)).GetRawText());

        Assert.True(doc.RootElement.GetProperty("sections")[0].GetProperty("fields")[1].GetProperty("default").GetBoolean());
    }

    [Fact]
    public void S15_a_default_whose_type_does_not_match_the_field_type_is_dropped()
    {
        // Ruling on S15: scalar defaults stay, but the default must be the kind of value the field holds.
        const string schema = """
            {"sections":[{"title":"t","fields":[
            {"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"},
            {"key":"a_text","label":"A","type":"text","default":5},
            {"key":"a_box","label":"B","type":"checkbox","default":"yes"},
            {"key":"a_count","label":"C","type":"number","default":"3"},
            {"key":"a_choice","label":"D","type":"select","options":["x","y"],"default":true},
            {"key":"text_ok","label":"E","type":"text","default":"fine"},
            {"key":"box_ok","label":"F","type":"checkbox","default":false},
            {"key":"count_ok","label":"G","type":"number","default":3},
            {"key":"choice_ok","label":"H","type":"select","options":["x","y"],"default":"x"}]}]}
            """;

        using var doc = JsonDocument.Parse(PublicFormProjection.Build(FormSchema.Parse(schema)).GetRawText());
        var fields = doc.RootElement.GetProperty("sections")[0].GetProperty("fields").EnumerateArray()
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.TryGetProperty("default", out _));

        Assert.False(fields["a_text"]);      // a number under a text field
        Assert.False(fields["a_box"]);       // text under a checkbox
        Assert.False(fields["a_count"]);     // text under a number field
        Assert.False(fields["a_choice"]);    // a boolean under a select
        Assert.True(fields["text_ok"]);
        Assert.True(fields["box_ok"]);
        Assert.True(fields["count_ok"]);
        Assert.True(fields["choice_ok"]);
    }

    // ---- S17: the email field refuses what the support address refuses ----------------------------------------------------------------

    [Theory]
    [InlineData("a,b@example.test")]
    [InlineData("a;b@example.test")]
    [InlineData("a<b@example.test")]
    [InlineData("a\"b@example.test")]
    [InlineData("a?b@example.test")]
    [InlineData("a&b@example.test")]
    [InlineData("a%b@example.test")]
    [InlineData("a@b,c.example")]
    public void S17_an_email_with_list_markup_or_query_characters_is_refused(string email) =>
        Assert.Contains(With("contact_email", email).AllErrors, e => e.FieldKey == "contact_email");

    [Theory]
    [InlineData("pat@example.test")]
    [InlineData("pat+tag@example.test")]
    [InlineData("first.last@sub.example.test")]
    public void S17_an_ordinary_email_is_still_accepted(string email) =>
        Assert.DoesNotContain(With("contact_email", email).AllErrors, e => e.FieldKey == "contact_email");
}
