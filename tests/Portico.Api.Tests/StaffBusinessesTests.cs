// Integration tests for GET /api/staff/businesses, through the HTTP layer.
// These prove the isolation contract end to end: a verified session -> the
// session-context middleware -> RLS in Postgres -> audit in the same transaction.
using System.Net;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffBusinessesTests(PorticoFixture fx)
{
    private const string Path = "/api/staff/businesses";

    [Fact]
    public async Task Request_with_no_session_gets_401()
    {
        var client = fx.ClientFor("lakeforest");

        var response = await StaffLogin.GetAsync(client, Path, cookie: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthenticated", await ErrorCode(response));
        Assert.DoesNotContain("\"fields\"", await response.Content.ReadAsStringAsync());   // optional, omitted when empty
    }

    [Fact]
    public async Task Staff_in_tenant_A_sees_only_tenant_A_businesses()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        // Other test classes add businesses to the shared tenants, so the list is compared with what the privileged role says
        // tenant A owns, every page walked, never with a hard-coded set that only holds when this class happens to run first.
        var names = await AllNamesAsync(client, cookie);

        Assert.Equal(await TenantBusinessNamesAsync(fx.LakeForestId), names.Order().ToList());
        Assert.Contains("Alpha Coffee LLC", names);
        Assert.Contains("Beta Bakery LLC", names);
        Assert.Contains("Gamma Consulting", names);
        Assert.Empty(names.Intersect(await TenantBusinessNamesAsync(fx.OtherCityId)));
        Assert.DoesNotContain("Delta Logistics", names);
    }

    [Fact]
    public async Task Staff_in_tenant_B_cannot_read_tenant_A_businesses()
    {
        var client = fx.ClientFor("othercity");
        var cookie = await StaffLogin.SignInAsync(client, fx.OtherViewer);

        var names = await AllNamesAsync(client, cookie);

        Assert.Equal(await TenantBusinessNamesAsync(fx.OtherCityId), names.Order().ToList());
        Assert.Contains("Delta Logistics", names);
        Assert.Empty(names.Intersect(await TenantBusinessNamesAsync(fx.LakeForestId)));
    }

    /// <summary>Every business name the API returns for this session, following next_cursor to the end.</summary>
    private static async Task<List<string>> AllNamesAsync(HttpClient client, string cookie)
    {
        var all = new List<string>();
        string? cursor = null;
        do
        {
            var response = await StaffLogin.GetAsync(client, cursor is null ? $"{Path}?limit=100" : $"{Path}?limit=100&cursor={Uri.EscapeDataString(cursor)}", cookie);
            var page = await Json(response);
            all.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("legal_name").GetString()!));
            cursor = page.GetProperty("next_cursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("next_cursor").GetString();
        } while (cursor is not null);
        return all;
    }

    /// <summary>What the database says one tenant owns (privileged read, no RLS in the way), ordered the way the tests order.</summary>
    private async Task<List<string>> TenantBusinessNamesAsync(Guid tenantId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.QueryAsync<string>("select legal_name from business where tenant_id = @tenantId", new { tenantId })).Order().ToList();
    }

    [Fact]
    public async Task Tenant_A_session_replayed_on_tenant_B_host_gets_401()
    {
        var cookie = await StaffLogin.SignInAsync(fx.ClientFor("lakeforest"), fx.LakeViewer);

        var response = await StaffLogin.GetAsync(fx.ClientFor("othercity"), Path, cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Tenant_id_supplied_in_header_or_query_is_ignored()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}?tenant_id={fx.OtherCityId}&app.tenant_id={fx.OtherCityId}");
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("X-Tenant-Id", fx.OtherCityId.ToString());
        var names = await Names(await client.SendAsync(request));

        Assert.DoesNotContain("Delta Logistics", names);
        // "Alpha" is this tenant's, but not necessarily on the FIRST page: other test classes add businesses to the shared tenant (newest
        // first), so what proves the point is that the tenant's own rows are all there and the other tenant's never are, across every page.
        var everything = await AllNamesAsync(client, cookie);
        Assert.Contains("Alpha Coffee LLC", everything);
        Assert.DoesNotContain("Delta Logistics", everything);
    }

    [Fact]
    public async Task Staff_viewer_gets_403_on_a_staff_reviewer_endpoint()
    {
        var client = fx.ClientFor("lakeforest");
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var denied = await StaffLogin.GetAsync(client, "/api/staff/_probe/reviewer", viewer);
        var allowed = await StaffLogin.GetAsync(client, "/api/staff/_probe/reviewer", reviewer);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("forbidden", await ErrorCode(denied));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task Pending_mfa_session_cannot_reach_staff_endpoints()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeViewer.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);

        var response = await StaffLogin.GetAsync(client, Path, pending);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Staff_read_writes_a_business_read_audit_row_per_record_returned()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        var ids = await Ids(await StaffLogin.GetAsync(client, Path, cookie));

        await using var db = await fx.OpenPrivilegedAsync();
        var rows = (await db.QueryAsync<(Guid TenantId, string ActorType, Guid EntityId, string EntityType)>("""
            select tenant_id, actor_type, entity_id, entity_type from audit_event
            where action = 'business.read' and actor_id = @actor and created_at >= @before
            """, new { actor = fx.LakeReviewer.Id, before })).ToList();

        Assert.Equal(ids.Order(), rows.Select(r => r.EntityId).Order());
        Assert.All(rows, r =>
        {
            Assert.Equal(fx.LakeForestId, r.TenantId);
            Assert.Equal("staff", r.ActorType);
            Assert.Equal("business", r.EntityType);
        });
    }

    [Fact]
    public async Task Limit_is_capped_at_100_and_the_cursor_walks_every_row_once()
    {
        var client = fx.ClientFor("bulkcity");
        var cookie = await StaffLogin.SignInAsync(client, fx.BulkViewer);

        var first = await Json(await StaffLogin.GetAsync(client, $"{Path}?limit=500", cookie));
        var firstItems = first.GetProperty("items").EnumerateArray().ToList();
        var cursor = first.GetProperty("next_cursor").GetString();
        Assert.Equal(100, firstItems.Count);
        Assert.NotNull(cursor);

        var second = await Json(await StaffLogin.GetAsync(client, $"{Path}?limit=500&cursor={Uri.EscapeDataString(cursor!)}", cookie));
        var secondItems = second.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(30, secondItems.Count);
        Assert.Equal(JsonValueKind.Null, second.GetProperty("next_cursor").ValueKind);

        var all = firstItems.Concat(secondItems).Select(i => i.GetProperty("legal_name").GetString()).ToList();
        Assert.Equal(130, all.Distinct().Count());
        Assert.Equal("Bulk Business 001", all[0]);   // newest first
        Assert.Equal("Bulk Business 130", all[^1]);
    }

    [Fact]
    public async Task Default_limit_is_50()
    {
        var client = fx.ClientFor("bulkcity");
        var cookie = await StaffLogin.SignInAsync(client, fx.BulkViewer);

        var page = await Json(await StaffLogin.GetAsync(client, Path, cookie));

        Assert.Equal(50, page.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData("?cursor=not-a-cursor", "invalid_cursor")]
    [InlineData("?limit=0", "invalid_limit")]
    [InlineData("?limit=abc", "invalid_limit")]
    public async Task Bad_paging_parameters_get_400(string query, string code)
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var response = await StaffLogin.GetAsync(client, Path + query, cookie);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await ErrorCode(response));
    }

    [Fact]
    public async Task If_the_audit_insert_fails_the_read_fails_and_returns_no_data()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await StaffLogin.GetAsync(client, Path, cookie);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("internal_error", await ErrorCode(response));
            Assert.DoesNotContain("Alpha Coffee", body);
            Assert.DoesNotContain("audit_event", body);   // no database detail leaks
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private static async Task<List<string>> Names(HttpResponseMessage response) =>
        (await Json(response)).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("legal_name").GetString()!).ToList();

    private static async Task<List<Guid>> Ids(HttpResponseMessage response) =>
        (await Json(response)).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetGuid()).ToList();

    internal static async Task<string?> ErrorCode(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(body)) return null;
        return JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetString();
    }
}
