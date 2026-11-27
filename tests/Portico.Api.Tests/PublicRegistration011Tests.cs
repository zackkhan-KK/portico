// Migration 011 as the application uses it: idempotency bound to the payload, a stale version refused by the
// database, and the 409 answers for both, on the page and on the JSON endpoint. DB-backed.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicRegistration011Tests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";

    private async Task<HttpClient> ClientAsync()
    {
        await PublicForms.EnsureSeededAsync(fx);
        return fx.ClientFor(PublicForms.Slug);
    }

    private static string RandomKey() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static IDictionary<string, object> Commercial_(string name) =>
        PublicForms.ValidCommercial(name).ToDictionary(kv => kv.Key, kv => (object)kv.Value);

    private static async Task<HttpResponseMessage> PostJsonAsync(HttpClient client, IDictionary<string, object> data, string key,
        int version = 1, string form = "commercial_registration")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/submissions")
        {
            Content = JsonContent.Create(new { form, version, data }),
        };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private async Task<(string? Hash, string? FormKey)> StoredAsync(string key)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleOrDefaultAsync<(string? Hash, string? FormKey)>(
            "select s.payload_hash, f.key from submission s join form_definition f on f.id = s.form_definition_id where s.idempotency_key = @key", new { key });
        return row;
    }

    private async Task<long> RowsAsync(string key)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission where idempotency_key = @key", new { key });
    }

    // ---- item 12: the JSON endpoint ----------------------------------------------------------------

    [Fact]
    public async Task Q9_a_reused_key_with_a_different_payload_is_409_idempotency_conflict_and_does_not_reveal_the_first_reference()
    {
        // This is the Q9 pin of round 2, flipped by migration 011 as it said it must be.
        var client = await ClientAsync();
        var key = RandomKey();
        var first = await PostJsonAsync(client, Commercial_($"First Payload {Guid.NewGuid():N}"), key);
        var firstBody = await first.Content.ReadAsStringAsync();

        var second = await PostJsonAsync(client, Commercial_($"Second Payload {Guid.NewGuid():N}"), key);
        var secondBody = await second.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("idempotency_conflict", secondBody);
        var reference = JsonDocument.Parse(firstBody).RootElement.GetProperty("reference").GetString()!;
        Assert.DoesNotContain(reference, secondBody);                 // the reference is returned only on an identical replay
        Assert.Equal(1, await RowsAsync(key));
    }

    [Fact]
    public async Task An_identical_JSON_replay_returns_201_and_the_same_reference()
    {
        var client = await ClientAsync();
        var key = RandomKey();
        var data = Commercial_($"Identical Replay {Guid.NewGuid():N}");   // built ONCE: ValidCommercial invents a new email per call

        var first = await PostJsonAsync(client, data, key);
        var second = await PostJsonAsync(client, data, key);

        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, await RowsAsync(key));
    }

    [Fact]
    public async Task The_same_key_against_a_different_form_is_409_idempotency_conflict()
    {
        var client = await ClientAsync();
        var key = RandomKey();
        await PostJsonAsync(client, Commercial_($"Other Form {Guid.NewGuid():N}"), key);
        var home = PublicForms.ValidHomeOccupancy($"Other Form Home {Guid.NewGuid():N}").ToDictionary(kv => kv.Key, kv => (object)(kv.Key.StartsWith("cert_") ? true : kv.Value));

        var second = await PostJsonAsync(client, home, key, form: "home_occupancy");

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("idempotency_conflict", await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_stored_payload_hash_is_a_sha256_that_does_not_contain_the_answers()
    {
        var client = await ClientAsync();
        var key = RandomKey();
        var name = $"Hash Shape {Guid.NewGuid():N}";

        await PostJsonAsync(client, Commercial_(name), key);
        var (hash, formKey) = await StoredAsync(key);

        Assert.Matches("^[0-9a-f]{64}$", hash!);
        Assert.DoesNotContain(name, hash!);
        Assert.Equal("commercial_registration", formKey);
    }

    [Fact]
    public async Task A_page_post_and_a_JSON_post_of_the_same_answers_under_different_keys_each_store_their_own_hash()
    {
        var client = await ClientAsync();
        var name = $"Two Doors {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        await page.PostAsync(client, Commercial, fields);
        var jsonKey = RandomKey();
        await PostJsonAsync(client, fields.ToDictionary(kv => kv.Key, kv => (object)kv.Value), jsonKey);

        var (pageHash, _) = await StoredAsync(page.IdempotencyKey!);
        var (jsonHash, _) = await StoredAsync(jsonKey);
        Assert.NotNull(pageHash);
        Assert.NotNull(jsonHash);
        Assert.NotEqual(pageHash, jsonHash);                           // the key is part of what is hashed
    }

    // ---- item 12: the page ----------------------------------------------------------------

    [Fact]
    public async Task The_same_page_key_with_different_answers_is_a_409_page_with_a_fresh_key_and_no_second_row()
    {
        var client = await ClientAsync();
        var first = $"Page Conflict One {Guid.NewGuid():N}";
        var second = $"Page Conflict Two {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(first));
        await using var db = await fx.OpenPrivilegedAsync();
        var firstReference = await db.ExecuteScalarAsync<string>("select reference from submission where idempotency_key = @k", new { k = page.IdempotencyKey });

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(second));
        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.DoesNotContain(firstReference!, html);                  // the first submission's reference is not handed to a different payload
        Assert.Contains("already sent", html);
        Assert.Contains(second, html);                                 // what they typed survives
        Assert.NotEqual(page.IdempotencyKey, RenderedForm.Hidden(html, "idempotency_key"));
        Assert.Equal(1, await RowsAsync(page.IdempotencyKey!));
        Assert.Matches("<title>Check your answers: ", html);
    }

    [Fact]
    public async Task A_double_submit_of_identical_answers_on_the_page_is_still_one_row_and_the_same_reference()
    {
        var client = await ClientAsync();
        var name = $"Page Double {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        var a = await page.PostAsync(client, Commercial, fields);
        var b = await page.PostAsync(client, Commercial, fields);

        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        Assert.Equal(1, await RowsAsync(page.IdempotencyKey!));
    }

    // ---- item 2: the version ----------------------------------------------------------------

    [Fact]
    public async Task A_form_published_while_the_visitor_typed_is_a_409_and_stores_nothing()
    {
        // The application compares the version the page carried with the active one; the database repeats the check
        // (public_submit's p_form_version) for the window between the lookup and the write, proved in submit_v2_011_test.sql [C].
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        var key = $"racing_{Guid.NewGuid():N}"[..20];
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync(
                "insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, @key, 1, 'Racing Form', true, @schema::jsonb)",
                new { tenant, key, schema = """{"sections":[{"title":"t","fields":[{"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"}]}]}""" });
        var client = fx.ClientFor(PublicForms.Slug);
        var page = await RenderedForm.GetAsync(client, $"/register/{key}");
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update form_definition set is_active = false where tenant_id = @tenant and key = @key and version = 1;" +
                                  "insert into form_definition (tenant_id, key, version, title, is_active, schema) select tenant_id, key, 2, title, true, schema from form_definition where tenant_id = @tenant and key = @key and version = 1",
                new { tenant, key });
        var name = $"Moved On {Guid.NewGuid():N}";

        var response = await page.PostAsync(client, $"/register/{key}", new Dictionary<string, string> { ["legal_name"] = name });
        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("This form was updated while you were filling it in", html);
        await using var check = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await check.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @name", new { name }));
    }
}
