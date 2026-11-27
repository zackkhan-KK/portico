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
        var timeoutsBefore = await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeTimeoutLogin.Email, "lock_timeout");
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
        // The timeout IS audited (one row, reason lock_timeout, no lock needed: it is written after the rollback), as the business sign-in does.
        Assert.Equal(timeoutsBefore + 1, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeTimeoutLogin.Email, "lock_timeout"));
        Assert.Equal(stateBefore, await AuthAuditQueries.StaffStateAsync(fx, fx.LakeTimeoutLogin.Id));
    }

    [Fact]
    public async Task Login_cancelled_by_a_statement_timeout_looks_exactly_like_a_wrong_password_and_writes_nothing()
    {
        // 57014 (query_canceled) is what statement_timeout raises while the call waits for the lock.
        // Set it for this app instance only, ahead of the function's own 3 s lock_timeout.
        // Staff sign-in runs on the portico_auth connection, so that is the connection the timeout goes on.
        var cs = new NpgsqlConnectionStringBuilder(fx.AuthConnectionString) { Options = "-c statement_timeout=1000" }.ConnectionString;
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["ConnectionStrings:Auth"] = cs });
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
        var timeoutsBefore = await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeTimeoutStatement.Email, "lock_timeout");

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutStatement,
            async () => (await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutStatement.Email, PorticoFixture.StaffPassword)).Response);

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(reference.StatusCode, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(0.7), TimeSpan.FromSeconds(2.6));   // cancelled at 1.0 s, well before the 3 s lock_timeout
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutStatement));
        Assert.Equal(timeoutsBefore + 1, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeTimeoutStatement.Email, "lock_timeout"));
    }

    [Fact]
    public async Task Verify_that_times_out_waiting_for_the_account_lock_is_the_same_invalid_code_as_wrong_code_and_locked_with_no_cookie_change_and_no_audit_row()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);

        // Reference 1: a real wrong code (on another account's pending cookie, so this one is untouched).
        var (_, wrongPending) = await StaffLogin.PasswordStepAsync(client, fx.LakeWrongCode.Email, PorticoFixture.StaffPassword);
        var wrongCode = StaffLogin.CurrentCode(fx.LakeWrongCode) == "000000" ? "111111" : "000000";
        var wrongResponse = await StaffLogin.VerifyStepAsync(client, wrongPending!, wrongCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(wrongResponse));

        // Reference 2: a real LOCKED account (correct code, locked_until in the future).
        var (_, lockedPending) = await StaffLogin.PasswordStepAsync(client, fx.LakeTimeoutLocked.Email, PorticoFixture.StaffPassword);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update staff_user set locked_until = now() + interval '15 minutes' where id = @id", new { id = fx.LakeTimeoutLocked.Id });
        var lockedResponse = await StaffLogin.VerifyStepAsync(client, lockedPending!, StaffLogin.CurrentCode(fx.LakeTimeoutLocked));
        Assert.Equal(HttpStatusCode.Unauthorized, lockedResponse.StatusCode);

        var email = fx.LakeTimeoutVerify.Email;
        var attemptsBefore = await AttemptRowsAsync(fx.LakeTimeoutVerify);
        var failedBefore = await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email);
        var mfaFailedBefore = await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email);

        var (response, elapsed) = await SendWhileLockHeldAsync(fx.LakeTimeoutVerify,
            () => StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeTimeoutVerify)));

        // Identical to a wrong code AND to a locked account: status, body, headers.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(await wrongResponse.Content.ReadAsStringAsync(), body);
        Assert.Equal(await lockedResponse.Content.ReadAsStringAsync(), body);
        // RAW headers: no Set-Cookie at all, so the pending cookie is neither cleared nor reissued
        // (StaffLogin.CookieHeader drops "name=" values, which is exactly how a cleared cookie looks).
        StaffAuthRejectionTests.AssertNoCookieHeaders(response);
        StaffAuthRejectionTests.AssertNoCookieHeaders(wrongResponse);
        StaffAuthRejectionTests.AssertNoCookieHeaders(lockedResponse);
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), Ceiling);

        // The transaction is rolled back, so no login_attempt row and no counter movement; the timeout itself is
        // audited ONCE, as an mfa_failed with reason lock_timeout (written after the rollback, so it needs no lock).
        Assert.Equal(attemptsBefore, await AttemptRowsAsync(fx.LakeTimeoutVerify));
        Assert.Equal(failedBefore, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email));
        Assert.Equal(mfaFailedBefore + 1, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email));
        Assert.Equal(1, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email, "lock_timeout"));

        // The timeout was not a rejection of the credential: once the lock is free the same pending
        // cookie and a current code still sign in.
        var retry = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeTimeoutVerify));
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
    }

}
