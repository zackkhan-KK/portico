// begin_staff_login waits at most 3 s for the per-account advisory lock (migration 008) and
// then raises SQLSTATE 55P03. The application must turn that into the SAME 401 as any other
// failed attempt, not a 500, and the request's transaction must be rolled back, not committed.
//
// The lock is held from a separate connection for longer than the timeout, so the request
// really does queue behind it and really does time out.
using System.Diagnostics;
using System.Net;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthLockTimeoutTests(PorticoFixture fx)
{
    // The function waits 3 s, then one Argon2id verification, then the response. 8 s leaves room
    // for a loaded CI host without letting a hang (the old behaviour waits forever) pass.
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan HeldFor = TimeSpan.FromSeconds(5);

    /// <summary>Holds the advisory lock begin_staff_login takes for this account until the returned task completes.</summary>
    private async Task<(HttpResponseMessage Response, TimeSpan Elapsed)> SendWhileLockHeldAsync(
        StaffSeed account, Func<Task<HttpResponseMessage>> send)
    {
        await using var blocker = await fx.OpenPrivilegedAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await blocker.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended(@key, 0))",
            new { key = $"{fx.LakeForestId}:{account.Email.ToLowerInvariant()}" }, tx);
        try
        {
            var clock = Stopwatch.StartNew();
            var response = await send().WaitAsync(HeldFor + TimeSpan.FromSeconds(30));
            clock.Stop();
            return (response, clock.Elapsed);
        }
        finally
        {
            await tx.RollbackAsync();
        }
    }

    private async Task<string> UnknownAccountBodyAsync(HttpClient client)
    {
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, "nobody-timeout-probe@lakeforest.test", "x");
        return await reference.Content.ReadAsStringAsync();
    }

    private async Task<long> AttemptRowsAsync(StaffSeed account)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from login_attempt where tenant_id = @t and email = @email::citext",
            new { t = fx.LakeForestId, email = account.Email });
    }

    [Fact]
    public async Task Login_that_times_out_waiting_for_the_account_lock_gets_the_reference_401_and_writes_nothing()
    {
        var client = fx.ClientFor("lakeforest");
        var referenceBody = await UnknownAccountBodyAsync(client);
        var attemptsBefore = await AttemptRowsAsync(fx.LakeTimeoutLogin);
        var stateBefore = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeTimeoutLogin.Id);

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutLogin,
            async () => (await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutLogin.Email, PorticoFixture.StaffPassword)).Response);

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), Ceiling);   // it did wait for the lock, and not forever

        // Rolled back, not committed: no attempt row, no counter movement.
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutLogin));
        Assert.Equal(stateBefore, await AuthAuditQueries.StaffStateAsync(fx, fx.LakeTimeoutLogin.Id));
    }

    [Fact]
    public async Task Verify_that_times_out_waiting_for_the_account_lock_gets_invalid_code_and_keeps_the_pending_cookie()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);
        var attemptsBefore = await AttemptRowsAsync(fx.LakeTimeoutVerify);

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutVerify,
            () => StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeTimeoutVerify)));

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(response));
        Assert.Null(StaffLogin.CookieHeader(response));                 // no session granted, pending cookie not cleared
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), Ceiling);
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutVerify));

        // The timeout was not a rejection of the credential: once the lock is free the same
        // pending cookie and a current code still sign in.
        var retry = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeTimeoutVerify));
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
    }
}
