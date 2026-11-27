// Lock order across the one-time-token functions: business (or account) FIRST, token second, everywhere.
//
// token_issue('email_verification') locks the business_account row and then retires the account's open token.
// token_consume('email_verification') used to lock the TOKEN first and then the account: the opposite order, an ABBA
// deadlock between a resend and a verification click.
//
// The interleaving is forced, not hoped for: a holder keeps the account row locked; the resend queues for it (it takes
// the account first); the verification then takes the token row (old order) or queues for the account (new order) and
// waits; the holder commits. In the old order the resend holds the account and wants the token, the verification holds
// the token and wants the account: PostgreSQL kills one with 40P01. In the new order nobody ever holds the token while
// waiting for the account, so there is no cycle.
using Dapper;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class TokenLockOrderTests(PorticoFixture fx)
{
    private async Task<NpgsqlTransaction> BeginAuthAsync(NpgsqlConnection conn)
    {
        await conn.OpenAsync();
        var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)", new { t = fx.LakeForestId.ToString() }, tx);
        return tx;
    }

    private static async Task WaitUntilBlockedAsync(NpgsqlConnection observer, int pid)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await observer.ExecuteScalarAsync<bool>("select exists (select 1 from pg_stat_activity where pid = @pid and wait_event_type = 'Lock')", new { pid })) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"backend {pid} never blocked on a lock");
    }

    [Fact]
    public async Task A_resend_and_a_verification_click_on_one_account_never_deadlock()
    {
        var email = BusinessLogin.NewEmail("pending");
        Guid accountId;
        var firstToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var secondToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        await using (var seed = await fx.OpenPrivilegedAsync())
        {
            accountId = await seed.ExecuteScalarAsync<Guid>(
                "insert into business_account (tenant_id, email, password_hash, status) values (@t, @email, 'H', 'pending') returning id",
                new { t = fx.LakeForestId, email });
            await seed.ExecuteAsync(
                "insert into auth_token (tenant_id, purpose, account_id, email, token_hash, expires_at) values (@t, 'email_verification', @accountId, @email, @firstToken, now() + interval '1 day')",
                new { t = fx.LakeForestId, accountId, email, firstToken });
        }

        await using var holder = await fx.OpenPrivilegedAsync();
        await using var observer = await fx.OpenPrivilegedAsync();
        await using var resendConn = new NpgsqlConnection(fx.AuthConnectionString);
        await using var verifyConn = new NpgsqlConnection(fx.AuthConnectionString);

        await using var holderTx = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("select 1 from business_account where id = @accountId for update", new { accountId }, holderTx);

        await using var resendTx = await BeginAuthAsync(resendConn);
        var resendPid = await resendConn.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: resendTx);
        var resend = Task.Run(async () =>
        {
            await resendConn.ExecuteAsync("select * from token_issue(@t, 'email_verification', @secondToken, null, @email::citext)",
                new { t = fx.LakeForestId, secondToken, email }, resendTx);
            await resendTx.CommitAsync();
        });
        await WaitUntilBlockedAsync(observer, resendPid);   // the resend is queued for the account row

        await using var verifyTx = await BeginAuthAsync(verifyConn);
        var verifyPid = await verifyConn.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: verifyTx);
        var verify = Task.Run(async () =>
        {
            await verifyConn.ExecuteAsync("select * from token_consume(@t, 'email_verification', @firstToken, true)",
                new { t = fx.LakeForestId, firstToken }, verifyTx);
            await verifyTx.CommitAsync();
        });
        await WaitUntilBlockedAsync(observer, verifyPid);   // the verification is waiting too

        await holderTx.CommitAsync();                       // release the account row: now the orders collide, or do not

        var results = await Task.WhenAll(Capture(resend), Capture(verify));
        foreach (var error in results.Where(e => e is not null))
            Assert.False(error is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected },
                "a resend and a verification deadlocked (40P01): the token functions take the account and the token in opposite orders");

        // The resend won the race for the account, retired the first token and issued the second, so the click on the
        // first link is the ordinary invalid-token refusal, and nothing was verified by it.
        Assert.Null(results[0]);
        var refusal = Assert.IsType<PostgresException>(results[1]);
        Assert.Equal("token_invalid", refusal.MessageText);
        await using var check = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await check.ExecuteScalarAsync<long>("select count(*) from auth_token where account_id = @accountId and consumed_at is null and token_hash = @secondToken", new { accountId, secondToken }));
        Assert.Null(await check.ExecuteScalarAsync<DateTime?>("select email_verified_at from business_account where id = @accountId", new { accountId }));
    }

    private static async Task<Exception?> Capture(Task task)
    {
        try { await task; return null; } catch (Exception ex) { return ex; }
    }
}
