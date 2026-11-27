// Round 2 review (docs/reviews/W2.1-round2.md), sections S and A, DB-backed. Item numbers are that file's.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicRegistrationRound2SATests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";

    private async Task<HttpClient> ClientAsync()
    {
        await PublicForms.EnsureSeededAsync(fx);
        return fx.ClientFor(PublicForms.Slug);
    }

    private async Task<long> SubmissionsNamedAsync(string legalName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @legalName", new { legalName });
    }

    private static string RandomKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/submissions") { Content = JsonContent.Create(body) };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    // ---- S10, S11: bad input never becomes a 500 or an unbounded response ----------------------------------------------------------------

    [Fact]
    public async Task S10_an_unknown_name_cut_across_an_emoji_gives_a_clean_400_not_a_500()
    {
        var client = await ClientAsync();
        var data = PublicForms.ValidCommercial($"Emoji Cut {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)kv.Value);
        data[new string('a', 79) + "\U0001F600" + "tail"] = "x";     // a surrogate pair straddles position 80

        var response = await PostJsonAsync(client, new { form = "commercial_registration", version = 1, data });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());   // and the body is valid JSON
        Assert.Equal("validation_failed", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task S11_hundreds_of_array_values_are_capped_at_twenty_entries_and_a_count()
    {
        var client = await ClientAsync();
        var data = new Dictionary<string, object>(PublicForms.ValidCommercial($"Arrays {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)kv.Value));
        for (var i = 0; i < 400; i++) data[$"a{i}"] = Array.Empty<int>();

        var response = await PostJsonAsync(client, new { form = "commercial_registration", version = 1, data });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        var fields = doc.RootElement.GetProperty("error").GetProperty("fields").EnumerateObject().ToList();
        Assert.True(fields.Count <= 21, $"{fields.Count} entries");
        Assert.Matches(@"and \d+ more", body);
    }

    // ---- S16: the tenant comes from Host, so a shared cache must not keep this ----------------------------------------------------------------

    [Fact]
    public async Task S16_the_public_form_definition_is_not_cacheable()
    {
        var client = await ClientAsync();

        var response = await client.GetAsync("/api/public/forms/commercial_registration");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
    }

    // ---- S17: the same address rule as the support email ----------------------------------------------------------------

    [Theory]
    [InlineData("a,b@example.test")]
    [InlineData("a;b@example.test")]
    [InlineData("a<b@example.test")]
    [InlineData("a\"b@example.test")]
    [InlineData("a?b@example.test")]
    [InlineData("a&b@example.test")]
    [InlineData("a%b@example.test")]
    public async Task S17_an_email_with_list_or_query_characters_is_refused_on_the_field(string email)
    {
        var client = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial($"Odd Email {Guid.NewGuid():N}");
        fields["contact_email"] = email;

        var response = await page.PostAsync(client, Commercial, fields, idempotencyKey: RandomKey());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("href=\"#field-contact_email\"", await response.Content.ReadAsStringAsync());
    }

    // ---- A18, A22, A23: what the summary and the markup say ----------------------------------------------------------------

    [Fact]
    public async Task A18_every_summary_link_for_a_typed_field_names_the_field()
    {
        var client = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial($"Names Fields {Guid.NewGuid():N}");
        fields["contact_email"] = "nope";
        fields["contact_phone"] = "call me";
        fields["website"] = "ftp://x";
        fields["start_date"] = "03/01/2024";
        fields["business_type"] = "Pirate radio";

        var html = WebUtility.HtmlDecode(await (await page.PostAsync(client, Commercial, fields)).Content.ReadAsStringAsync());
        string Link(string key) => Regex.Match(html, $"<a href=\"#field-{key}\">(.*?)</a>").Groups[1].Value;

        Assert.StartsWith("Email: ", Link("contact_email"));
        Assert.StartsWith("Phone: ", Link("contact_phone"));
        Assert.StartsWith("Website: ", Link("website"));
        Assert.StartsWith("Date business started in Lake Forest: ", Link("start_date"));
        Assert.StartsWith("Type of business: ", Link("business_type"));
    }

    [Fact]
    public async Task A22_the_date_message_says_choose_and_the_iso_example_lives_in_the_hint()
    {
        var client = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial($"Date Words {Guid.NewGuid():N}");
        fields["start_date"] = "03/01/2024";

        var failed = WebUtility.HtmlDecode(await (await page.PostAsync(client, Commercial, fields)).Content.ReadAsStringAsync());

        Assert.Matches(">Date business started in Lake Forest: choose a date<", failed);
        Assert.DoesNotContain("2026-03-14", Regex.Match(failed, "id=\"error-summary\".*?</div>", RegexOptions.Singleline).Value);
        var hint = Regex.Match(failed, "<p class=\"hint\" id=\"field-start_date-hint\">(.*?)</p>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("2026-03-14", hint);
    }

    [Fact]
    public async Task A23_an_optional_field_with_no_help_starts_its_hint_with_the_word_with_no_leading_space()
    {
        var client = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        Assert.Contains("<p class=\"hint\" id=\"field-dba-hint\">Optional.</p>", page.Html);
    }

    [Fact]
    public async Task A21_the_capped_summary_says_the_rest_are_marked_on_the_form()
    {
        var client = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var junk = Enumerable.Range(0, 60).ToDictionary(i => $"f.junk_{i}", _ => "x");

        var html = await (await page.PostAsync(client, Commercial, new Dictionary<string, string>(), raw: junk)).Content.ReadAsStringAsync();

        Assert.Matches(@"and \d+ more, marked on the form below", html);
    }
}
