// record_auth_event (006) accepts a closed list of authentication actions. The application
// types its callers against that list, but the database is the authority: an action outside
// the list must be refused there, whatever the caller is.
using Dapper;
using Npgsql;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class AuthAuditClosedListTests(PorticoFixture fx)
{
    private async Task<PostgresException> CallAsync(Guid sessionTenant, Guid argumentTenant, string action)
    {
        await using var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)",
            new { t = sessionTenant.ToString() }, tx);
        return await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteAsync(
            "select record_auth_event(@tenant, @action, null, null, null)", new { tenant = argumentTenant, action }, tx));
    }

    [Theory]
    [InlineData("submission.accepted")]
    [InlineData("auth.staff.login_failed")]
    [InlineData("auth.login_succeeded.extra")]
    public async Task An_action_outside_the_list_is_refused_by_the_database(string action)
    {
        var ex = await CallAsync(fx.LakeForestId, fx.LakeForestId, action);
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task A_tenant_other_than_the_sessions_is_refused_by_the_database()
    {
        var ex = await CallAsync(fx.LakeForestId, fx.OtherCityId, "auth.login_failed");
        Assert.Equal("42501", ex.SqlState);
    }
}
