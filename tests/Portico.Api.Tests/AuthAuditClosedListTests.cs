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
    /// Calls record_auth_event as the sign-in role (portico_auth; since 010 the request path has its own narrow function), in a session for sessionTenant, with
    /// argumentTenant as the p_tenant argument. Returns the database error, or null if it succeeded.
    /// The transaction is always rolled back, so nothing is left behind.
    /// </summary>
    private async Task<PostgresException?> CallAsync(Guid sessionTenant, Guid argumentTenant, string action)
    {
        await using var conn = new NpgsqlConnection(fx.AuthConnectionString);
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

    /// <summary>The request path (portico_app): one action, through its own function; the full function is not executable.</summary>
    private async Task<PostgresException?> CallAsAppAsync(string sql, string action)
    {
        await using var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)", new { t = fx.LakeForestId.ToString() }, tx);
        try { await conn.ExecuteAsync(sql, new { tenant = fx.LakeForestId, action }, tx); return null; }
        catch (PostgresException ex) { return ex; }
    }

    [Fact]
    public async Task The_request_path_may_record_a_logout_and_nothing_else_and_cannot_call_the_full_function()
    {
        Assert.Null(await CallAsAppAsync("select record_app_auth_event(@tenant, @action, null, null, null)", "auth.logout"));
        foreach (var action in new[] { "auth.login_succeeded", "auth.locked", "auth.email_verified", "auth.session_revoked", "claim.invited", "auth.staff_invited", "auth.login_failed" })
        {
            var refused = await CallAsAppAsync("select record_app_auth_event(@tenant, @action, null, null, null)", action);
            Assert.NotNull(refused);
            Assert.Equal("42501", refused.SqlState);
            Assert.Contains("auth_action_not_allowed", refused.MessageText);
        }
        var full = await CallAsAppAsync("select record_auth_event(@tenant, @action, null, null, null)", "auth.logout");
        Assert.NotNull(full);
        Assert.Equal("42501", full.SqlState);
        Assert.Contains("permission denied for function record_auth_event", full.MessageText);
    }

    [Fact]
    public void The_actions_the_application_may_record_are_exactly_logout_and_the_enum_says_so()
    {
        var appCallable = Enum.GetValues<Portico.Api.Infrastructure.Audit.AuthAuditAction>()
            .Where(Portico.Api.Infrastructure.Audit.AuthAuditActionNames.IsRequestPathAction)
            .Select(a => a.ToString()).Order().ToArray();
        Assert.Equal(["Logout"], appCallable);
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
