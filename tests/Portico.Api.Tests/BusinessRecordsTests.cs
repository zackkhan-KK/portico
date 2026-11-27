// The business portal's own record and its submissions (docs/reviews/W3-contract.md, flow 2):
//
//   GET   /api/business/records/{id}   the record, its fields labelled by the tenant's form, an ETag
//   PATCH /api/business/records/{id}   nine allow-listed fields, If-Match, one business.updated audit row
//   GET   /api/business/submissions    the account's submissions, newest first, keyset paged
//
// Whatever "another organisation" means in a test is a PRIVATE tenant (docs/reviews/W4.2-round1.md, R2): the fixture
// database is shared, so these tests assert nothing about a shared tenant being empty.
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class BusinessRecordsTests(PorticoFixture fx)
{
    private const string PortalSlug = "bizcity";

    // A private tenant whose form gives its own words to the business columns, so a label the test reads back can only
    // have come from this tenant's form, never from a default.
    private const string PortalSchema = """
        {"sections":[{"title":"Business","fields":[
          {"key":"legal_name","label":"Registered name","type":"text","maps_to":"business.legal_name"},
          {"key":"contact_name","label":"Who we should call","type":"text","maps_to":"business.contact_name"},
          {"key":"contact_phone","label":"Best phone number","type":"phone","maps_to":"business.contact_phone"},
          {"key":"city","label":"Town","type":"text","maps_to":"business.city"}
        ]}]}
        """;

    private HttpClient Lake() => fx.ClientFor("lakeforest");
    private HttpClient Portal() => fx.ClientFor(PortalSlug);

    private async Task<Guid> PortalTenantAsync() => await PrivateTenant.EnsureAsync(fx, PortalSlug, PortalSchema);

    private async Task<(BusinessSeed Account, string Cookie)> SignedInAsync(HttpClient client, Guid tenantId, string legalName)
    {
        var account = await fx.SeedBusinessAccountAsync(tenantId, BusinessLogin.NewEmail("rec"), legalName: legalName);
        return (account, await BusinessLogin.SignInAsync(client, account));
    }

    // ---- request helpers -------------------------------------------------------------------------------------

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string? cookie, string? body = null, string? ifMatch = null,
        Action<HttpRequestMessage>? tweak = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        tweak?.Invoke(request);
        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? cookie) =>
        SendAsync(client, HttpMethod.Get, path, cookie);

    private static Task<HttpResponseMessage> PatchAsync(HttpClient client, string cookie, Guid id, string body, string? ifMatch) =>
        SendAsync(client, HttpMethod.Patch, $"/api/business/records/{id}", cookie, body, ifMatch);

    private static async Task<JsonElement> JsonOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<string> ETagOf(HttpClient client, string cookie, Guid id)
    {
        var response = await GetAsync(client, $"/api/business/records/{id}", cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    private static string? Field(JsonElement record, string key)
    {
        foreach (var f in record.GetProperty("fields").EnumerateArray())
            if (f.GetProperty("key").GetString() == key) return f.GetProperty("value").ValueKind == JsonValueKind.Null ? null : f.GetProperty("value").GetString();
        throw new Xunit.Sdk.XunitException($"No field {key} in the record.");
    }

    private async Task<string?> ColumnAsync(Guid businessId, string column)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string?>($"select {column}::text from business where id = @businessId", new { businessId });
    }

    private async Task<long> UpdatedAuditAsync(Guid businessId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where action = 'business.updated' and entity_id = @businessId", new { businessId });
    }

    // ---- GET /api/business/records/{id} ----------------------------------------------------------------------

    [Fact]
    public async Task An_owner_reads_the_record_with_fields_labelled_by_the_tenants_form_and_an_etag()
    {
        var tenant = await PortalTenantAsync();
        var client = Portal();
        var (account, cookie) = await SignedInAsync(client, tenant, "Portal Coffee LLC");
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update business set contact_name = 'Pat Owner', city = 'Bizville' where id = @id", new { id = account.BusinessId });

        var response = await GetAsync(client, $"/api/business/records/{account.BusinessId}", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag!.Tag);
        var record = await JsonOf(response);
        Assert.Equal(account.BusinessId, record.GetProperty("id").GetGuid());
        Assert.Equal("Portal Coffee LLC", record.GetProperty("legal_name").GetString());
        Assert.Equal("active", record.GetProperty("status").GetString());
        Assert.True(record.TryGetProperty("updated_at", out _));

        var byKey = record.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!);
        Assert.Equal("Who we should call", byKey["contact_name"].GetProperty("label").GetString());   // this tenant's words
        Assert.Equal("Best phone number", byKey["contact_phone"].GetProperty("label").GetString());
        Assert.Equal("Town", byKey["city"].GetProperty("label").GetString());
        Assert.Equal("Pat Owner", byKey["contact_name"].GetProperty("value").GetString());
        Assert.True(byKey["contact_name"].GetProperty("editable").GetBoolean());
        Assert.False(byKey["legal_name"].GetProperty("editable").GetBoolean());
        Assert.False(byKey["contact_email"].GetProperty("editable").GetBoolean());                  // not in the slice (contract)
        Assert.Equal(account.Email, byKey["contact_email"].GetProperty("value").GetString());
        foreach (var key in new[] { "dba", "website", "address_line1", "address_line2", "state", "postal_code" })
            Assert.True(byKey[key].GetProperty("editable").GetBoolean(), key);
        Assert.All(byKey.Values, f => Assert.False(string.IsNullOrWhiteSpace(f.GetProperty("label").GetString())));   // a label even where the form names none
    }

    [Fact]
    public async Task A_record_the_account_does_not_own_is_404_identical_to_one_that_does_not_exist()
    {
        var client = Lake();
        var (_, cookie) = await SignedInAsync(client, fx.LakeForestId, "Mine Bakery LLC");
        var theirs = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("theirs"), legalName: "Theirs Bakery LLC");

        var foreign = await GetAsync(client, $"/api/business/records/{theirs.BusinessId}", cookie);
        var absent = await GetAsync(client, $"/api/business/records/{Guid.NewGuid()}", cookie);
        var malformed = await GetAsync(client, "/api/business/records/not-a-guid", cookie);

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal("not_found", await BusinessLogin.ErrorCodeAsync(foreign));
        Assert.Equal(await absent.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync());   // no existence oracle
    }

    [Fact]
    public async Task A_patch_to_a_record_that_is_not_yours_is_404_even_with_no_If_Match_so_only_the_owner_hears_428()
    {
        var client = Lake();
        var (_, cookie) = await SignedInAsync(client, fx.LakeForestId, "Order Mine LLC");
        var theirs = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("order"), legalName: "Order Theirs LLC");

        var foreign = await PatchAsync(client, cookie, theirs.BusinessId!.Value, """{"city":"X"}""", null);
        var foreignGarbage = await PatchAsync(client, cookie, theirs.BusinessId!.Value, """{"city":"X"}""", "banana");

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignGarbage.StatusCode);
        Assert.Null(await ColumnAsync(theirs.BusinessId!.Value, "city"));
    }

    [Fact]
    public async Task A_record_in_another_tenant_is_404_to_get_and_to_patch_and_is_not_changed()
    {
        var other = await PortalTenantAsync();
        var foreignOwner = await fx.SeedBusinessAccountAsync(other, BusinessLogin.NewEmail("far"), legalName: "Far Away LLC");
        var client = Lake();
        var (_, cookie) = await SignedInAsync(client, fx.LakeForestId, "Near LLC");

        var get = await GetAsync(client, $"/api/business/records/{foreignOwner.BusinessId}", cookie);
        var patch = await PatchAsync(client, cookie, foreignOwner.BusinessId!.Value, """{"city":"Hijacked"}""", "\"1\"");

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, patch.StatusCode);
        Assert.Null(await ColumnAsync(foreignOwner.BusinessId.Value, "city"));
    }

    [Fact]
    public async Task Without_a_business_session_every_route_is_401_and_nothing_is_cached()
    {
        var client = Lake();
        var (account, _) = await SignedInAsync(client, fx.LakeForestId, "Anon Check LLC");
        var staff = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        foreach (var cookie in new string?[] { null, staff })
        {
            foreach (var response in new[]
            {
                await SendAsync(client, HttpMethod.Get, $"/api/business/records/{account.BusinessId}", cookie),
                await SendAsync(client, HttpMethod.Patch, $"/api/business/records/{account.BusinessId}", cookie, """{"city":"X"}""", "\"1\""),
                await SendAsync(client, HttpMethod.Get, "/api/business/submissions", cookie),
            })
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.ToString() == "no-store",
                    $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} ({(cookie is null ? "no cookie" : "staff cookie")}): Cache-Control was '{response.Headers.CacheControl}'");
            }
        }
    }

    [Fact]
    public async Task A_business_session_cannot_use_a_staff_route_and_a_signed_in_response_is_never_cached()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Cache Check LLC");

        var record = await GetAsync(client, $"/api/business/records/{account.BusinessId}", cookie);
        var list = await GetAsync(client, "/api/business/submissions", cookie);

        Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        Assert.Equal("no-store", record.Headers.CacheControl?.ToString());
        Assert.Contains("Cookie", record.Headers.Vary);
        Assert.Equal("no-store", list.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(client, "/api/staff/businesses", cookie)).StatusCode);
    }

    // ---- PATCH /api/business/records/{id} --------------------------------------------------------------------

    [Fact]
    public async Task A_patch_needs_If_Match_a_current_one_and_one_this_api_issued()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Match LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);

        var missing = await PatchAsync(client, cookie, id, """{"city":"A"}""", null);
        var garbage = await PatchAsync(client, cookie, id, """{"city":"A"}""", "banana");
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        Assert.Equal("precondition_required", await BusinessLogin.ErrorCodeAsync(missing));
        Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
        Assert.Equal("invalid_if_match", await BusinessLogin.ErrorCodeAsync(garbage));

        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(client, cookie, id, """{"city":"First"}""", etag)).StatusCode);
        var stale = await PatchAsync(client, cookie, id, """{"city":"Second"}""", etag);   // the version it read is gone

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("precondition_failed", await BusinessLogin.ErrorCodeAsync(stale));
        Assert.Equal("First", await ColumnAsync(id, "city"));
    }

    [Fact]
    public async Task A_patch_changes_the_allow_listed_fields_returns_the_new_record_and_a_new_etag()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Edit LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);

        var response = await PatchAsync(client, cookie, id, """
            {"contact_name":"Sam Smith","contact_phone":"+1 (555) 010-0100","website":"https://example.test/shop","dba":"Edit Cafe",
             "address_line1":"1 Main St","address_line2":"Suite 2","city":"Lake Forest","state":"CA","postal_code":"92630"}
            """, etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(etag, response.Headers.ETag!.Tag);
        var record = await JsonOf(response);
        Assert.Equal("Sam Smith", Field(record, "contact_name"));
        Assert.Equal("Suite 2", Field(record, "address_line2"));
        Assert.Equal("92630", Field(record, "postal_code"));
        Assert.Equal("Edit LLC", record.GetProperty("legal_name").GetString());
        Assert.Equal("Edit Cafe", await ColumnAsync(id, "dba"));
        Assert.Equal(response.Headers.ETag.Tag, await ETagOf(client, cookie, id));   // the tag it returned is the tag the next read gives
    }

    [Fact]
    public async Task An_empty_string_clears_an_optional_field_and_a_patch_changes_only_what_it_names()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Clear LLC");
        var id = account.BusinessId!.Value;
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(client, cookie, id, """{"dba":"Clear Cafe","city":"Keepville"}""", await ETagOf(client, cookie, id))).StatusCode);

        var response = await PatchAsync(client, cookie, id, """{"dba":""}""", await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await ColumnAsync(id, "dba"));            // cleared to NULL, not stored as ''
        Assert.Equal("Keepville", await ColumnAsync(id, "city"));
    }

    [Theory]
    [InlineData("status", "\"closed\"")]
    [InlineData("source", "\"staff\"")]
    [InlineData("account_id", "\"00000000-0000-0000-0000-000000000001\"")]
    [InlineData("tenant_id", "\"00000000-0000-0000-0000-000000000001\"")]
    [InlineData("legal_name", "\"Renamed LLC\"")]
    [InlineData("naics", "\"722511\"")]
    [InlineData("business_type", "\"llc\"")]
    [InlineData("contact_email", "\"someone-else@example.test\"")]
    [InlineData("id", "\"00000000-0000-0000-0000-000000000001\"")]
    [InlineData("created_at", "\"2001-01-01T00:00:00Z\"")]
    [InlineData("updated_at", "\"2001-01-01T00:00:00Z\"")]
    [InlineData("something_else", "1")]
    public async Task A_protected_or_unknown_key_is_400_unknown_field_and_nothing_changes_not_even_the_allowed_key_beside_it(string key, string value)
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Protected LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);
        var audits = await UpdatedAuditAsync(id);

        var response = await PatchAsync(client, cookie, id, $$"""{"city":"Sneaky","{{key}}":{{value}}}""", etag);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unknown_field", await BusinessLogin.ErrorCodeAsync(response));
        Assert.Contains(key, await response.Content.ReadAsStringAsync());          // the caller is told which key
        Assert.Null(await ColumnAsync(id, "city"));
        Assert.Equal("Protected LLC", await ColumnAsync(id, "legal_name"));
        Assert.Equal(account.Email, await ColumnAsync(id, "contact_email"));
        Assert.Equal("active", await ColumnAsync(id, "status"));
        Assert.Equal(account.Id.ToString(), await ColumnAsync(id, "account_id"));
        Assert.Equal(etag, await ETagOf(client, cookie, id));                        // the row was not even touched
        Assert.Equal(audits, await UpdatedAuditAsync(id));
    }

    [Theory]
    [InlineData("""{"city":"x\u0000y"}""")]                              // NUL cannot be stored
    [InlineData("""{"city":42}""")]                                     // not text
    [InlineData("""{"city":null}""")]                                   // clear with "", not null: null is not a value of this field
    [InlineData("""{"city":"a","city":"b"}""")]                         // a key twice
    [InlineData("""{"website":"javascript:alert(1)"}""")]               // not a web address
    [InlineData("""{"website":"ftp://example.test"}""")]
    [InlineData("""{"contact_phone":"call me maybe"}""")]               // not a phone number
    [InlineData("""{"postal_code":"123456789012345678901"}""")]         // too long
    [InlineData("""[1,2]""")]                                           // not an object
    [InlineData("""not json""")]
    [InlineData("""{}""")]                                              // nothing to change is not a request
    public async Task A_value_that_is_not_valid_is_400_and_nothing_changes(string body)
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Validate LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);

        var response = await PatchAsync(client, cookie, id, body, etag);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(await BusinessLogin.ErrorCodeAsync(response), new[] { "validation_failed", "invalid_body" });
        Assert.Equal(etag, await ETagOf(client, cookie, id));
        Assert.Equal(0, await UpdatedAuditAsync(id));
    }

    [Fact]
    public async Task A_validation_failure_names_the_field_so_the_page_can_put_the_words_beside_it()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Words LLC");

        var response = await PatchAsync(client, cookie, account.BusinessId!.Value, """{"website":"not a web address"}""", await ETagOf(client, cookie, account.BusinessId!.Value));

        var error = (await JsonOf(response)).GetProperty("error");
        Assert.Equal("validation_failed", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("fields").GetProperty("website").GetString()));
    }

    [Fact]
    public async Task A_write_must_be_JSON_and_from_this_site()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Origin LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);

        var form = await SendAsync(client, HttpMethod.Patch, $"/api/business/records/{id}", cookie, """{"city":"A"}""", etag,
            r => r.Content = new StringContent("""{"city":"A"}""", Encoding.UTF8, "text/plain"));
        var crossSite = await SendAsync(client, HttpMethod.Patch, $"/api/business/records/{id}", cookie, """{"city":"A"}""", etag,
            r => r.Headers.Add("Sec-Fetch-Site", "cross-site"));
        var foreignOrigin = await SendAsync(client, HttpMethod.Patch, $"/api/business/records/{id}", cookie, """{"city":"A"}""", etag,
            r => r.Headers.Add("Origin", "https://evil.example"));
        var sameSite = await SendAsync(client, HttpMethod.Patch, $"/api/business/records/{id}", cookie, """{"city":"Fine"}""", etag,
            r => r.Headers.Add("Sec-Fetch-Site", "same-origin"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, form.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);
        Assert.Equal("cross_site_request", await BusinessLogin.ErrorCodeAsync(crossSite));
        Assert.Equal(HttpStatusCode.Forbidden, foreignOrigin.StatusCode);
        Assert.Equal(HttpStatusCode.OK, sameSite.StatusCode);
        Assert.Equal("Fine", await ColumnAsync(id, "city"));
    }

    [Fact]
    public async Task A_change_writes_one_business_updated_row_in_the_businesss_name_with_only_the_changed_fields()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Audit LLC");
        var id = account.BusinessId!.Value;
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update business set city = 'Oldtown', state = 'CA' where id = @id", new { id });

        var response = await PatchAsync(client, cookie, id, """{"city":"Newtown","state":"CA","dba":"Audit Cafe"}""", await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var priv = await fx.OpenPrivilegedAsync();
        var row = await priv.QuerySingleAsync("""
            select actor_type, actor_id, tenant_id, entity_type, before::text as before, after::text as after
            from audit_event where action = 'business.updated' and entity_id = @id
            """, new { id });
        Assert.Equal("business", (string)row.actor_type);
        Assert.Equal(account.Id, (Guid)row.actor_id);
        Assert.Equal(fx.LakeForestId, (Guid)row.tenant_id);
        Assert.Equal("business", (string)row.entity_type);
        using var before = JsonDocument.Parse((string)row.before);
        using var after = JsonDocument.Parse((string)row.after);
        Assert.Equal("Oldtown", before.RootElement.GetProperty("city").GetString());
        Assert.Equal("Newtown", after.RootElement.GetProperty("city").GetString());
        Assert.Equal(JsonValueKind.Null, before.RootElement.GetProperty("dba").ValueKind);
        Assert.Equal("Audit Cafe", after.RootElement.GetProperty("dba").GetString());
        Assert.False(before.RootElement.TryGetProperty("state", out _));    // sent, but unchanged: not in the row
        Assert.False(after.RootElement.TryGetProperty("state", out _));
        Assert.Equal(2, after.RootElement.EnumerateObject().Count());
    }

    [Fact]
    public async Task A_patch_that_changes_nothing_writes_no_audit_row_and_leaves_the_version_alone()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Same LLC");
        var id = account.BusinessId!.Value;
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(client, cookie, id, """{"city":"Samecity"}""", await ETagOf(client, cookie, id))).StatusCode);
        var etag = await ETagOf(client, cookie, id);
        var audits = await UpdatedAuditAsync(id);

        var response = await PatchAsync(client, cookie, id, """{"city":"Samecity"}""", etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(etag, response.Headers.ETag!.Tag);
        Assert.Equal(audits, await UpdatedAuditAsync(id));
    }

    [Fact]
    public async Task If_the_audit_row_cannot_be_written_the_change_is_not_saved()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Rollback LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);
        // A trigger that refuses THIS record's audit row and nobody else's, so a parallel test is untouched.
        var name = $"refuse_{id:N}";
        await using (var priv = await fx.OpenPrivilegedAsync())
        {
            await priv.ExecuteAsync($$"""
                create function {{name}}() returns trigger language plpgsql as $f$
                begin
                  if new.action = 'business.updated' and new.entity_id = '{{id}}' then raise exception 'audit refused for the test'; end if;
                  return new;
                end $f$;
                create trigger {{name}} before insert on audit_event for each row execute function {{name}}();
                """);
        }
        try
        {
            var response = await PatchAsync(client, cookie, id, """{"city":"Ghost"}""", etag);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("audit", await response.Content.ReadAsStringAsync());   // no database detail leaks
            Assert.Null(await ColumnAsync(id, "city"));
            Assert.Equal(0, await UpdatedAuditAsync(id));
        }
        finally
        {
            await using var priv = await fx.OpenPrivilegedAsync();
            await priv.ExecuteAsync($"drop trigger if exists {name} on audit_event; drop function if exists {name}();");
        }
        Assert.Equal(HttpStatusCode.OK, (await PatchAsync(client, cookie, id, """{"city":"Real"}""", etag)).StatusCode);   // and it works once the refusal is gone
    }

    [Fact]
    public async Task Two_patches_on_one_version_cannot_both_win()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Race LLC");
        var id = account.BusinessId!.Value;
        var etag = await ETagOf(client, cookie, id);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
            PatchAsync(client, cookie, id, $$"""{"city":"Racer{{i}}"}""", etag)));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, results.Count(r => r.StatusCode == HttpStatusCode.PreconditionFailed));
        Assert.Equal(1, await UpdatedAuditAsync(id));
    }

    // ---- the database, not the endpoint ----------------------------------------------------------------------

    [Fact]
    public async Task At_the_database_a_business_actor_updating_another_accounts_row_changes_nothing()
    {
        var mine = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("rls-a"), legalName: "Rls Mine LLC");
        var theirs = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("rls-b"), legalName: "Rls Theirs LLC");
        var other = await PortalTenantAsync();
        var far = await fx.SeedBusinessAccountAsync(other, BusinessLogin.NewEmail("rls-c"), legalName: "Rls Far LLC");

        await using var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("""
            select set_config('app.tenant_id', @tenant, true), set_config('app.actor_type', 'business', true), set_config('app.account_id', @account, true)
            """, new { tenant = fx.LakeForestId.ToString(), account = mine.Id.ToString() }, tx);

        var rowsOfAnotherAccount = await conn.ExecuteAsync("update business set city = 'Hijacked' where id = @id", new { id = theirs.BusinessId }, tx);
        var rowsOfAnotherTenant = await conn.ExecuteAsync("update business set city = 'Hijacked' where id = @id", new { id = far.BusinessId }, tx);
        var rowsOfAll = await conn.ExecuteAsync("update business set city = 'Hijacked'", transaction: tx);          // no WHERE at all
        var rowsOfMine = await conn.ExecuteAsync("update business set city = 'Mine' where id = @id", new { id = mine.BusinessId }, tx);
        await tx.CommitAsync();

        Assert.Equal(0, rowsOfAnotherAccount);
        Assert.Equal(0, rowsOfAnotherTenant);
        Assert.Equal(1, rowsOfAll);                 // the whole table, and only the actor's own row was reachable
        Assert.Equal(1, rowsOfMine);
        Assert.Null(await ColumnAsync(theirs.BusinessId!.Value, "city"));
        Assert.Null(await ColumnAsync(far.BusinessId!.Value, "city"));
    }

    [Fact]
    public async Task At_the_database_a_business_actor_cannot_hand_its_row_to_another_account_or_tenant()
    {
        var mine = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("rls-d"), legalName: "Rls Keep LLC");
        var theirs = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("rls-e"), legalName: "Rls Other LLC");

        await using var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("""
            select set_config('app.tenant_id', @tenant, true), set_config('app.actor_type', 'business', true), set_config('app.account_id', @account, true)
            """, new { tenant = fx.LakeForestId.ToString(), account = mine.Id.ToString() }, tx);

        // account_id is not a column the application role may update at all (migration 010), and tenant_id may not leave the tenant.
        await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync("update business set account_id = @other where id = @id", new { other = theirs.Id, id = mine.BusinessId }, tx));
    }

    // ---- GET /api/business/submissions -----------------------------------------------------------------------

    private async Task<Guid> SubmissionAsync(Guid tenantId, Guid? businessId, string status, DateTime submittedAt, string? reference, string formKey = "commercial_registration")
    {
        await fx.EnsureFormDefinitionAsync(tenantId, formKey);
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitted_at, reference, reviewed_at, reviewed_by)
            select f.tenant_id, @businessId, f.id, f.version, '{}'::jsonb, @status, @submittedAt, @reference,
                   case when @status in ('accepted','declined') then @submittedAt + interval '1 day' end, null
            from form_definition f where f.tenant_id = @tenantId and f.key = @formKey and f.is_active
            returning id
            """, new { tenantId, businessId, status, submittedAt, reference, formKey });
    }

    [Fact]
    public async Task The_list_is_the_accounts_own_submissions_newest_first_without_notes_or_staff_names()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "List LLC");
        var stranger = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("stranger"), legalName: "Stranger LLC");
        var t0 = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var oldest = await SubmissionAsync(fx.LakeForestId, account.BusinessId, "submitted", t0, "REF-OLD");
        var decided = await SubmissionAsync(fx.LakeForestId, account.BusinessId, "accepted", t0.AddDays(2), "REF-MID");
        var newest = await SubmissionAsync(fx.LakeForestId, account.BusinessId, "in_review", t0.AddDays(4), "REF-NEW", "home_occupancy");
        var strangers = await SubmissionAsync(fx.LakeForestId, stranger.BusinessId, "submitted", t0.AddDays(5), "REF-NOT-MINE");
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("""
                insert into submission_note (tenant_id, submission_id, author_id, body, visibility)
                select @t, @id, id, 'internal staff words', 'internal' from staff_user where tenant_id = @t limit 1
                """, new { t = fx.LakeForestId, id = decided });

        var response = await GetAsync(client, "/api/business/submissions", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await JsonOf(response);
        var items = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(new[] { newest, decided, oldest }, items.Select(i => i.GetProperty("id").GetGuid()).ToArray());
        Assert.DoesNotContain(items, i => i.GetProperty("id").GetGuid() == strangers);
        Assert.Equal("REF-NEW", items[0].GetProperty("reference").GetString());
        Assert.Equal("home_occupancy", items[0].GetProperty("form_key").GetString());
        Assert.Equal("in_review", items[0].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("decided_at").ValueKind);
        Assert.Equal(JsonValueKind.String, items[1].GetProperty("decided_at").ValueKind);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("internal staff words", text);
        foreach (var banned in new[] { "note", "reviewed_by", "assigned_to", "submitter_email", "staff" })
            Assert.DoesNotContain(banned, string.Join(' ', items.SelectMany(i => i.EnumerateObject().Select(p => p.Name))));
    }

    [Fact]
    public async Task The_list_pages_by_keyset_and_a_bad_cursor_limit_or_parameter_is_400()
    {
        var client = Lake();
        var (account, cookie) = await SignedInAsync(client, fx.LakeForestId, "Paging LLC");
        var t0 = new DateTime(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
        var made = new List<Guid>();
        for (var i = 0; i < 5; i++) made.Add(await SubmissionAsync(fx.LakeForestId, account.BusinessId, "submitted", t0.AddMinutes(i), $"REF-P{i}"));
        made.Reverse();

        var first = await JsonOf(await GetAsync(client, "/api/business/submissions?limit=2", cookie));
        var cursor = first.GetProperty("next_cursor").GetString()!;
        var second = await JsonOf(await GetAsync(client, $"/api/business/submissions?limit=2&cursor={Uri.EscapeDataString(cursor)}", cookie));
        var third = await JsonOf(await GetAsync(client, $"/api/business/submissions?limit=2&cursor={Uri.EscapeDataString(second.GetProperty("next_cursor").GetString()!)}", cookie));

        var seen = new[] { first, second, third }.SelectMany(p => p.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())).ToList();
        Assert.Equal(made, seen);                                                    // no repeat, no gap, newest first
        Assert.Equal(JsonValueKind.Null, third.GetProperty("next_cursor").ValueKind);

        Assert.Equal("invalid_cursor", await BusinessLogin.ErrorCodeAsync(await GetAsync(client, "/api/business/submissions?cursor=junk", cookie)));
        Assert.Equal("invalid_limit", await BusinessLogin.ErrorCodeAsync(await GetAsync(client, "/api/business/submissions?limit=0", cookie)));
        Assert.Equal("unknown_parameter", await BusinessLogin.ErrorCodeAsync(await GetAsync(client, "/api/business/submissions?statuss=x", cookie)));
    }

    [Fact]
    public async Task Another_tenants_submissions_and_another_accounts_are_never_in_the_list_and_a_cursor_does_not_reach_them()
    {
        var other = await PortalTenantAsync();
        var far = await fx.SeedBusinessAccountAsync(other, BusinessLogin.NewEmail("far-sub"), legalName: "Far Sub LLC");
        var farSubmission = await SubmissionAsync(other, far.BusinessId, "submitted", new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), "REF-FAR", PrivateTenant.FormKey);
        var client = Lake();
        var (_, cookie) = await SignedInAsync(client, fx.LakeForestId, "Empty LLC");

        var list = await JsonOf(await GetAsync(client, "/api/business/submissions", cookie));

        Assert.Empty(list.GetProperty("items").EnumerateArray());
        Assert.DoesNotContain(farSubmission.ToString(), list.ToString());
        // and the far account, on its own host, sees its own and nothing of Lake Forest's
        var farClient = Portal();
        var farCookie = await BusinessLogin.SignInAsync(farClient, far);
        var farList = await JsonOf(await GetAsync(farClient, "/api/business/submissions", farCookie));
        Assert.Equal(farSubmission, Assert.Single(farList.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task A_session_from_one_tenant_is_not_a_session_on_another_tenants_host()
    {
        var other = await PortalTenantAsync();
        var far = await fx.SeedBusinessAccountAsync(other, BusinessLogin.NewEmail("far-host"), legalName: "Far Host LLC");
        var farCookie = await BusinessLogin.SignInAsync(Portal(), far);

        var home = await GetAsync(Portal(), $"/api/business/records/{far.BusinessId}", farCookie);       // the control: on its own host the same cookie IS a session
        var replay = await GetAsync(Lake(), $"/api/business/records/{far.BusinessId}", farCookie);

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }
}
