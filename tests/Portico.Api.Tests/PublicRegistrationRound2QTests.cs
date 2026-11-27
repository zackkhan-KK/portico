// Round 2 review (docs/reviews/W2.1-round2.md), section Q (tests), DB-backed. Item numbers are that file's.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicRegistrationRound2QTests(PorticoFixture fx)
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

    // ---- Q2: a bare field name, with no f. prefix, is not that field ----------------------------------------------------------------

    [Fact]
    public async Task Q2_a_post_with_only_a_bare_legal_name_is_400_names_the_missing_field_and_stores_nothing()
    {
        var client = await ClientAsync();
        var name = $"Bare Name LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, new Dictionary<string, string>(),
            raw: new Dictionary<string, string> { ["legal_name"] = name });
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("href=\"#field-legal_name\"", html);              // the required field is reported MISSING
        Assert.Contains("Unrecognised field: legal_name", html);           // and the bare name is refused, not matched
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    // ---- Q7: clipping on the page, and a string version on the JSON endpoint ----------------------------------------------------------------

    [Fact]
    public async Task Q7_a_long_unknown_name_is_clipped_to_eighty_characters_on_the_page()
    {
        var client = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var longName = new string('z', 500);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial($"Clip Page {Guid.NewGuid():N}"),
            raw: new Dictionary<string, string> { [longName] = "x" });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(new string('z', 81), html);
        Assert.Contains(new string('z', 80), html);
    }

    [Fact]
    public async Task Q7_a_JSON_version_that_is_a_string_is_a_409_not_a_match()
    {
        var client = await ClientAsync();
        var data = PublicForms.ValidCommercial($"String Version {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)kv.Value);

        var response = await PostJsonAsync(client, new { form = "commercial_registration", version = "1", data });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("form_version_changed", await response.Content.ReadAsStringAsync());
    }

    // ---- Q9: pin today's idempotency behaviour so migration 011 has to flip it on purpose ----------------------------------------------------------------

    [Fact]
    public async Task Q9_TODAY_a_reused_key_with_a_different_payload_returns_the_first_reference_and_migration_011_must_flip_this_to_409()
    {
        var client = await ClientAsync();
        var key = RandomKey();
        object Body(string name) => new
        {
            form = "commercial_registration", version = 1,
            data = PublicForms.ValidCommercial(name).ToDictionary(kv => kv.Key, kv => (object)kv.Value),
        };
        var first = await PostJsonAsync(client, Body($"First Payload {Guid.NewGuid():N}"), key);
        var second = await PostJsonAsync(client, Body($"Second Payload {Guid.NewGuid():N}"), key);

        // Review item 12 (round 1): the target behaviour is 409 idempotency_conflict for the second call.
        // It cannot be done without a migration (docs/reviews/W2.1-round1.md, ruling: migration 011).
        // UNTIL THEN this pins what happens: the first registration's reference comes back. Do not delete this
        // test when 011 lands; change the two assertions below to expect 409 and the conflict code.
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from submission where idempotency_key = @key", new { key }));
    }
}
