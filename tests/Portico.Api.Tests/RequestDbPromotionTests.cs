// How a request transaction treats an identity it PROMOTED after a verification (a password, a claim token).
//   RestartAsync            commits: the verification stands, so the identity is carried into the new transaction.
//   RollbackAndRestartAsync discards the work that earned the identity, so the identity is dropped with it: the
//                           follow-up audit row (claim.failed) is written as the anonymous caller it now is.
// Both are observed through a test-only endpoint on the real AuthDb (portico_auth connection, real policies).
using System.Net;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class RequestDbPromotionTests(PorticoFixture fx)
{
    [Fact]
    public async Task A_restart_keeps_the_promoted_identity_and_a_rollback_and_restart_drops_it()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("promote"));
        var response = await StaffLogin.GetAsync(fx.ClientFor("lakeforest"), $"/api/auth/_probe/promoted-identity?account={account.Id}", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        string Step(string name) => doc.RootElement.GetProperty(name).GetString()!;

        Assert.Equal("none|", Step("baseline"));                       // an anonymous request: no actor, no account
        Assert.Equal($"business|{account.Id}", Step("promoted"));
        Assert.Equal($"business|{account.Id}", Step("after_restart"));  // a commit: the verification stands
        Assert.Equal("none|", Step("after_rollback"));                   // rolled back: app.actor_type AND app.account_id are gone
        Assert.Equal("none|", Step("after_later_restart"));              // and a later commit does not resurrect them
    }

    [Fact]
    public async Task A_rolled_back_identity_cannot_mint()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("promote-audit"));
        await using var db = await fx.OpenPrivilegedAsync();
        const string Sql = "select id from audit_event where tenant_id = @t and action = 'claim.failed' and after->>'reason' = 'probe'";
        var existing = (await db.QueryAsync<long>(Sql, new { t = fx.LakeForestId })).ToHashSet();

        var response = await StaffLogin.GetAsync(fx.ClientFor("lakeforest"), $"/api/auth/_probe/promoted-identity?account={account.Id}", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The identity that was rolled back cannot mint: session_create refused it, and no session exists for that hash.
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("refused", doc.RootElement.GetProperty("mint").GetString());
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from app_session where token_hash = @h",
            new { h = doc.RootElement.GetProperty("mint_hash").GetString() }));

        var fresh = (await db.QueryAsync<long>(Sql, new { t = fx.LakeForestId })).Where(id => !existing.Contains(id)).ToList();
        // INCIDENTAL, not the proof: record_auth_event writes 'system' rows whatever identity the connection holds, so this
        // audit assertion cannot tell a resurrected identity from a dropped one. What kills the _promoted.Clear() mutant is
        // the refused mint above and the identity states in the first test.
        var row = await db.QuerySingleAsync<(string ActorType, Guid? ActorId)>(
            "select actor_type, actor_id from audit_event where id = @id", new { id = Assert.Single(fresh) });
        Assert.Equal("system", row.ActorType);
        Assert.Null(row.ActorId);
    }
}
