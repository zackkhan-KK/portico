// Security's hardening of RequestDb.PauseAsync / ResumeAsync (gap 22): the pause is for a request that has only READ; a pause never lands on the sign-in connection; and a resume
// that cannot replay the request's identity settings leaves nothing open (no connection, no half-built transaction, nothing in the pool carrying a tenant).
using Dapper;
using Microsoft.AspNetCore.Http;
using Npgsql;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PauseResumeHardeningTests(PorticoFixture fx)
{
    private NpgsqlDataSource OneConnectionPool() =>
        new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 1, Timeout = 2, ApplicationName = $"pauseresume-{Guid.NewGuid():N}" }.ConnectionString).Build();

    [Fact]
    public async Task A_request_that_has_promoted_its_identity_cannot_pause_because_a_rollback_would_drop_what_it_proved()
    {
        await using var source = OneConnectionPool();
        await using var db = new RequestDb();
        await db.BeginAsync(source, default);
        await db.EstablishAnonymousAsync(fx.LakeForestId);
        await db.PromoteToVerifiedStaffAsync(fx.LakeViewer.Id);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.PauseAsync());

        Assert.Contains("promoted", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(db.IsOpen);                                    // and it is still the same open transaction
    }

    [Fact]
    public async Task The_sign_in_connection_cannot_be_paused()
    {
        await using var source = NpgsqlDataSource.Create(fx.AuthConnectionString);
        await using var db = new AuthDb(source, new SessionContext(), new HttpContextAccessor());
        await db.BeginAsync(source, default);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.PauseAsync());

        Assert.Contains("sign-in", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_resume_that_cannot_replay_the_settings_leaves_no_connection_no_transaction_and_nothing_in_the_pool_carrying_a_tenant()
    {
        await using var source = OneConnectionPool();
        await using var db = new RequestDb();
        await db.BeginAsync(source, default);
        await db.EstablishAnonymousAsync(fx.LakeForestId);
        // a setting Postgres refuses (a name with no dot is not a custom parameter): remembered by the request, so the replay on a new connection must fail
        await Assert.ThrowsAnyAsync<PostgresException>(() => db.SetContextAsync("nodots", "x"));
        await db.PauseAsync();

        await Assert.ThrowsAnyAsync<PostgresException>(() => db.ResumeAsync());

        Assert.False(db.IsOpen);                                   // nothing is left open ...
        await using var next = await source.OpenConnectionAsync(); // ... the pool of ONE connection has its connection back (it would time out otherwise) ...
        Assert.True(string.IsNullOrEmpty(await next.ExecuteScalarAsync<string>("select current_setting('app.tenant_id', true)")));   // ... and it carries no tenant
    }
}
