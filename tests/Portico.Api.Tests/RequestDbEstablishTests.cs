// The one place an ANONYMOUS request context is set: RequestDb.EstablishAnonymousAsync. Public pages (W2.1's PublicPageModel)
// and the session-context middleware both go through it, so the identity-setting rule (only RequestDb and the middleware may
// name an app.* identity setting) holds on the merged tree with no third file in its allow-list.
using Dapper;
using Npgsql;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class RequestDbEstablishTests(PorticoFixture fx)
{
    private static async Task<(string Tenant, string Actor, string Account, string Staff)> SettingsAsync(RequestDb db)
    {
        var row = await db.QuerySingleOrDefaultAsync<(string, string, string, string)>(
            "select coalesce(current_setting('app.tenant_id', true), ''), coalesce(current_setting('app.actor_type', true), ''), " +
            "coalesce(current_setting('app.account_id', true), ''), coalesce(current_setting('app.staff_id', true), '')");
        return row;   // Dapper maps the four columns to the tuple by position
    }

    [Fact]
    public async Task An_anonymous_context_is_the_tenant_and_no_actor_no_account_no_staff_and_survives_a_restart()
    {
        await using var data = new NpgsqlDataSourceBuilder(fx.AppConnectionString).Build();
        await using var db = new RequestDb();
        await db.BeginAsync(data, CancellationToken.None);

        await db.EstablishAnonymousAsync(fx.LakeForestId);

        Assert.Equal((fx.LakeForestId.ToString(), "", "", ""), await SettingsAsync(db));
        await db.RestartAsync();   // a commit: the same context carries into the next transaction
        Assert.Equal((fx.LakeForestId.ToString(), "", "", ""), await SettingsAsync(db));
        // What anonymous means to RLS: the tenant's public data is visible, staff-only data is not.
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from staff_user"));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from app_session"));
    }

    [Fact]
    public async Task Establishing_anonymous_again_clears_a_previous_identity_it_never_inherits_one()
    {
        await using var data = new NpgsqlDataSourceBuilder(fx.AppConnectionString).Build();
        await using var db = new RequestDb();
        await db.BeginAsync(data, CancellationToken.None);
        await db.PromoteToVerifiedStaffAsync(fx.LakeReviewer.Id);
        Assert.Equal("staff", (await SettingsAsync(db)).Actor);

        await db.EstablishAnonymousAsync(fx.LakeForestId);

        Assert.Equal((fx.LakeForestId.ToString(), "", "", ""), await SettingsAsync(db));
    }
}
