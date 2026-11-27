// The answers a staff reader sees: each stored value with the label the form gave it, in the form's order, in words.
// (W4.2 round 1, item 21.) The client holds no label table and no special-case key.
using Portico.Api.Features.Staff;

namespace Portico.Api.Tests;

public sealed class StaffAnswersTests
{
    private const string Schema = """
        {"sections":[
          {"title":"Business","fields":[
            {"key":"legal_name","label":"Legal business name","type":"text"},
            {"key":"employees","label":"Number of employees","type":"number"}]},
          {"title":"Contact","fields":[
            {"key":"agreed","label":"I agree to the terms","type":"checkbox"},
            {"key":"start_date","label":"Date business started","type":"date"}]}]}
        """;

    [Fact]
    public void Answers_follow_the_forms_order_and_use_the_forms_labels()
    {
        var answers = StaffAnswers.Build(Schema, """{"start_date":"2025-06-01","employees":4,"legal_name":"Acme Widgets"}""");

        Assert.Equal(
            [("legal_name", "Legal business name", "Acme Widgets"), ("employees", "Number of employees", "4"), ("start_date", "Date business started", "2025-06-01")],
            answers.Select(a => (a.Key, a.Label, a.Value)));
    }

    [Fact]
    public void A_key_the_form_does_not_know_is_still_shown_with_a_readable_label_and_no_key_is_special()
    {
        var answers = StaffAnswers.Build(Schema, """{"legal_name":"Acme","e2e":"w4.2","street_address_line_1":"1 Main St"}""");

        Assert.Equal(["Legal business name", "E2e", "Street address line 1"], answers.Select(a => a.Label));
    }

    [Fact]
    public void Values_are_in_words_not_json()
    {
        var answers = StaffAnswers.Build(Schema, """
            {"agreed":true,"employees":null,"legal_name":"","tags":["retail","food"],"owner":{"first_name":"Ana","born":1980},"ratio":1.5,"other":false}
            """).ToDictionary(a => a.Key, a => a.Value);

        Assert.Equal("Yes", answers["agreed"]);
        Assert.Equal("Not provided", answers["employees"]);
        Assert.Equal("Not provided", answers["legal_name"]);
        Assert.Equal("retail, food", answers["tags"]);
        Assert.Equal("First name: Ana; Born: 1980", answers["owner"]);
        Assert.Equal("1.5", answers["ratio"]);
        Assert.Equal("No", answers["other"]);
        Assert.DoesNotContain(answers.Values, v => v.Contains('{') || v.Contains('[') || v.Contains('"'));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"fields":[]}""")]
    [InlineData("""{"sections":"nope"}""")]
    public void A_missing_or_unreadable_schema_falls_back_to_readable_keys_and_never_throws(string? schema)
    {
        var answers = StaffAnswers.Build(schema, """{"legal_name":"Acme"}""");

        var only = Assert.Single(answers);
        Assert.Equal(("legal_name", "Legal name", "Acme"), (only.Key, only.Label, only.Value));
    }

    [Fact]
    public void A_form_with_top_level_fields_is_read_too_and_empty_data_gives_no_answers()
    {
        var top = StaffAnswers.Build("""{"fields":[{"key":"legal_name","label":"Legal business name"}]}""", """{"legal_name":"A"}""");

        Assert.Equal("Legal business name", Assert.Single(top).Label);
        Assert.Empty(StaffAnswers.Build(Schema, "{}"));
        Assert.Empty(StaffAnswers.Build(Schema, "[]"));
    }
}
