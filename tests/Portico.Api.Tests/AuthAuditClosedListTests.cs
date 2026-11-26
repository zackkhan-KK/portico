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
    /// <summary>
    /// Calls record_auth_event as the application role, in a session for sessionTenant, with
    /// argumentTenant as the p_tenant argument. Returns the database error, or null if it succeeded.
    /// The transaction is always rolled back, so nothing is left behind.
    /// </summary>
    private async Task<PostgresException?> CallAsync(Guid sessionTenant, Guid argumentTenant, string action)
    {
        await using var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)",
            new { t = sessionTenant.ToString() }, tx);
        try
        {
            await conn.ExecuteAsync(
                "select record_auth_event(@tenant, @action, null, null, null)", new { tenant = argumentTenant, action }, tx);
            return null;
        }
        catch (PostgresException ex)
        {
            return ex;
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task A_listed_action_for_the_sessions_own_tenant_succeeds()
    {
        // The control for the refusals below: same helper, same session, only the action differs.
        Assert.Null(await CallAsync(fx.LakeForestId, fx.LakeForestId, "auth.login_failed"));
    }

    [Theory]
    [InlineData("submission.accepted")]
    [InlineData("auth.staff.login_failed")]
    [InlineData("auth.login_succeeded.extra")]
    public async Task An_action_outside_the_list_is_refused_by_the_database(string action)
    {
        var ex = await CallAsync(fx.LakeForestId, fx.LakeForestId, action);

        Assert.NotNull(ex);
        Assert.Equal("42501", ex.SqlState);
        Assert.Contains("auth_action_not_allowed", ex.MessageText);
    }

    [Fact]
    public async Task A_tenant_other_than_the_sessions_is_refused_by_the_database()
    {
        var ex = await CallAsync(fx.LakeForestId, fx.OtherCityId, "auth.login_failed");

        Assert.NotNull(ex);
        Assert.Equal("42501", ex.SqlState);
        Assert.Contains("tenant_mismatch", ex.MessageText);
    }
}
