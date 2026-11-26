// begin_staff_login waits at most 3 s for the per-account advisory lock (migration 008) and
// then raises SQLSTATE 55P03 (lock_timeout). If a statement_timeout were ever set it would
// raise 57014 instead. Both mean "another attempt on this account is still in flight", never
// a server fault, so the application must answer with the SAME status and body as an ordinary
// failed attempt, roll the request transaction back, and write nothing.
//
// The comparison is against a real WRONG-PASSWORD response (and, for verify, a real wrong-code
// response), not only the unknown-account body. The lock is held from a separate connection for
// longer than the timeout, so the request really does queue behind it and really does time out.
using System.Diagnostics;
using System.Net;
using Dapper;
using Npgsql;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthLockTimeoutTests(PorticoFixture fx)
{
    // lock_timeout (3 s) + one Argon2id verification + the response. 8 s leaves room for a loaded
    // CI host without letting a hang (the old behaviour waits for ever) pass.
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan HeldFor = TimeSpan.FromSeconds(5);

    /// <summary>Holds the advisory lock begin_staff_login takes for this account while <paramref name="send"/> runs.</summary>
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

    private async Task<long> AttemptRowsAsync(StaffSeed account)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from login_attempt where tenant_id = @t and email = @email::citext",
            new { t = fx.LakeForestId, email = account.Email });
    }

    [Fact]
    public async Task Login_that_times_out_waiting_for_the_account_lock_looks_exactly_like_a_wrong_password_and_writes_nothing()
    {
        var client = fx.ClientFor("lakeforest");
        // The reference: a real wrong password for this very account.
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutLogin.Email, "not the password");
        Assert.Equal(HttpStatusCode.Unauthorized, reference.StatusCode);
        var referenceBody = await reference.Content.ReadAsStringAsync();

        var attemptsBefore = await AttemptRowsAsync(fx.LakeTimeoutLogin);
        var stateBefore = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeTimeoutLogin.Id);

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutLogin,
            async () => (await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutLogin.Email, PorticoFixture.StaffPassword)).Response);

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(reference.StatusCode, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), Ceiling);   // it did wait for the lock, and not for ever

        // Rolled back, not committed: no attempt row, no counter movement.
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutLogin));
        Assert.Equal(stateBefore, await AuthAuditQueries.StaffStateAsync(fx, fx.LakeTimeoutLogin.Id));
    }

    [Fact]
    public async Task Login_cancelled_by_a_statement_timeout_looks_exactly_like_a_wrong_password_and_writes_nothing()
    {
        // 57014 (query_canceled) is what statement_timeout raises while the call waits for the lock.
        // Set it for this app instance only, ahead of the function's own 3 s lock_timeout.
        var cs = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { Options = "-c statement_timeout=1500" }.ConnectionString;
        using var factory = new PorticoApiFactory(cs);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutStatement.Email, "not the password");
        Assert.Equal(HttpStatusCode.Unauthorized, reference.StatusCode);
        var referenceBody = await reference.Content.ReadAsStringAsync();
        var attemptsBefore = await AttemptRowsAsync(fx.LakeTimeoutStatement);

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutStatement,
            async () => (await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutStatement.Email, PorticoFixture.StaffPassword)).Response);

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(reference.StatusCode, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(1.0), TimeSpan.FromSeconds(2.9));   // cancelled at 1.5 s, before lock_timeout
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutStatement));
    }

    [Fact]
    public async Task Verify_that_times_out_waiting_for_the_account_lock_looks_exactly_like_a_wrong_code_and_keeps_the_pending_cookie()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);

        // The reference: a real wrong code on this pending cookie.
        var wrong = StaffLogin.CurrentCode(fx.LakeTimeoutVerify) == "000000" ? "111111" : "000000";
        var reference = await StaffLogin.VerifyStepAsync(client, pending!, wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, reference.StatusCode);
        var referenceBody = await reference.Content.ReadAsStringAsync();
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(reference));
        var attemptsBefore = await AttemptRowsAsync(fx.LakeTimeoutVerify);

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutVerify,
            () => StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeTimeoutVerify)));

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(reference.StatusCode, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));                 // no session granted, pending cookie not cleared
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), Ceiling);
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutVerify));

        // The timeout was not a rejection of the credential: once the lock is free the same
        // pending cookie and a current code still sign in.
        var retry = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeTimeoutVerify));
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
    }
}
