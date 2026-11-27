// GET /api/staff/businesses/{id}: one business record, min role staff_viewer. It is in the contract
// (api/openapi.yaml) and the F3 e2e spec reads it; this slice implements it. A staff READ of a business record
// writes a business.read audit row in the request transaction, so an audit failure returns no data.
using System.Net;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffBusinessDetailTests(PorticoFixture fx)
{
    private static string Path(Guid id) => $"/api/staff/businesses/{id}";

    private async Task<Guid> LakeBusiness(string name)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("select id from business where tenant_id = @t and legal_name = @name", new { t = fx.LakeForestId, name });
    }

    [Fact]
    public async Task A_viewer_reads_one_record_and_one_business_read_row_is_written()
    {
        var id = await LakeBusiness("Alpha Coffee LLC");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        await using var db = await fx.OpenPrivilegedAsync();
        var before = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @id", new { id });

        var response = await StaffLogin.GetAsync(client, Path(id), cookie);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal("Alpha Coffee LLC", body.GetProperty("legal_name").GetString());
        Assert.True(body.GetProperty("claimed").GetBoolean());
        Assert.Equal("no-store", string.Join(",", response.Headers.GetValues("Cache-Control")));

        var rows = (await db.QueryAsync("""
            select tenant_id, actor_type, actor_id, entity_type from audit_event
            where action = 'business.read' and entity_id = @id order by id desc
            """, new { id })).ToList();
        Assert.Equal(before + 1, rows.Count);
        Assert.Equal(fx.LakeForestId, (Guid)rows[0].tenant_id);
        Assert.Equal("staff", (string)rows[0].actor_type);
        Assert.Equal(fx.LakeViewer.Id, (Guid)rows[0].actor_id);
        Assert.Equal("business", (string)rows[0].entity_type);
    }

    [Fact]
    public async Task Another_tenants_record_and_a_missing_id_are_the_same_404_and_write_no_audit_row()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var privateTenant = await PrivateTenant.EnsureAsync(fx);
        var foreign = await db.ExecuteScalarAsync<Guid>(
            "insert into business (tenant_id, legal_name, source) values (@t, 'Foreign Holdings LLC', 'staff') returning id", new { t = privateTenant });
        Assert.NotEqual(Guid.Empty, foreign);   // a real row, so the 404 below is isolation and not an empty fixture
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        // That tenant's own staff already read it elsewhere in the suite, so the claim is "this request adds none".
        var before = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @foreign", new { foreign });

        var cross = await StaffLogin.GetAsync(client, Path(foreign), cookie);
        var absent = await StaffLogin.GetAsync(client, Path(Guid.Parse("00000000-0000-4000-8000-000000000000")), cookie);

        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        Assert.Equal("not_found", await StaffBusinessesTests.ErrorCode(cross));
        Assert.Equal(await absent.Content.ReadAsStringAsync(), await cross.Content.ReadAsStringAsync());
        Assert.Equal(before, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @foreign", new { foreign }));
    }

    [Fact]
    public async Task No_session_gets_401_and_a_malformed_id_gets_404()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, Path(Guid.NewGuid()), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await StaffLogin.GetAsync(client, "/api/staff/businesses/not-a-guid", cookie)).StatusCode);
    }

    [Fact]
    public async Task If_the_audit_insert_fails_the_read_returns_no_data()
    {
        var id = await LakeBusiness("Beta Bakery LLC");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await StaffLogin.GetAsync(client, Path(id), cookie);
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("Beta Bakery", text);
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }
    }
}
