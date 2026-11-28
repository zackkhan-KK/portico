// TOTP codes are one-time (flow F3). The red tests in StaffMfaReplayTests prove the replay is refused over HTTP;
// these pin the rule underneath, so a weaker rule cannot pass by accident:
//   - TryVerify reports WHICH step matched (the step is what gets stored);
//   - the guard refuses a step AT the stored one (<=, not <) and any step below it, and moves forward only;
//   - the guard takes the row lock, so two requests presenting one code cannot both read "unused";
//   - over HTTP the stored step is the step of the code used, a lower step is refused after a higher one,
//     and a replay is audited with its own reason and counted like any wrong code.
// Every test that spends steps uses an account of its own. Nothing here depends on the clock crossing a 30 s boundary:
// a code for step N is valid whenever the server's step is N-1, N or N+1, and the tests only use codes for the test's own
// step or the one after, which is inside that window whichever side of a boundary the request lands.
using System.Net;
using Dapper;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

public sealed class TotpTryVerifyTests
{
    private const string Secret = "JBSWY3DPEHPK3PXP";
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_700_000_010);   // 10 s into a step
    private static long StepOf(DateTimeOffset t) => t.ToUnixTimeSeconds() / 30;

    [Theory]
    [InlineData(-30, -1)]
    [InlineData(0, 0)]
    [InlineData(30, 1)]
    public void The_matched_step_is_the_step_the_code_was_made_for(int offsetSeconds, int expectedOffsetSteps)
    {
        var code = TotpService.ComputeCode(Secret, At.AddSeconds(offsetSeconds));

        Assert.True(TotpService.TryVerify(Secret, code, At, out var step));
        Assert.Equal(StepOf(At) + expectedOffsetSteps, step);
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    public void A_code_two_steps_away_does_not_verify(int offsetSeconds)
    {
        var code = TotpService.ComputeCode(Secret, At.AddSeconds(offsetSeconds));
        // Constant secret and constant time: this is deterministic. (If it ever collided with an in-window code it would fail every run, not some.)
        Assert.False(TotpService.TryVerify(Secret, code, At, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("+12345")]
    public void A_malformed_code_does_not_verify(string code) =>
        Assert.False(TotpService.TryVerify(Secret, code, At, out _));

    [Fact]
    public void Verify_and_TryVerify_agree()
    {
        var good = TotpService.ComputeCode(Secret, At);
        Assert.Equal(TotpService.Verify(Secret, good, At), TotpService.TryVerify(Secret, good, At, out _));
        Assert.Equal(TotpService.Verify(Secret, "000000", At), TotpService.TryVerify(Secret, "000000", At, out _));
    }
}

[Collection(PorticoCollection.Name)]
public sealed class MfaStepGuardTests(PorticoFixture fx)
{
    private static long _counter;

    private async Task<Guid> NewAccountAsync(Guid? tenantId = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role)
            values (@t, @email, 'x', 'step guard', 'staff_viewer') returning id
            """, new { t = tenantId ?? fx.LakeForestId, email = $"stepguard{Interlocked.Increment(ref _counter)}-{Guid.NewGuid():N}@lakeforest.test" });
    }

    /// <summary>
    /// A connection as portico_auth, which holds NO table privilege, inside a transaction with the session tenant set and no
    /// actor: exactly what the sign-in endpoint has when it spends a step (015). The guard can only work through the function.
    /// </summary>
    private async Task<(NpgsqlConnection Conn, NpgsqlTransaction Tx)> OpenStaffTxAsync(Guid tenantId)
    {
        var conn = new NpgsqlConnection(fx.AuthConnectionString);
        await conn.OpenAsync();
        var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', 'none', true)",
            new { t = tenantId.ToString() }, tx);
        return (conn, tx);
    }

    [Fact]
    public async Task The_sign_in_login_holds_no_table_privilege_on_staff_user_and_cannot_write_the_step_directly()
    {
        var id = await NewAccountAsync();
        var (conn, tx) = await OpenStaffTxAsync(fx.LakeForestId);
        await using var _c = conn; await using var _t = tx;

        var read = await Assert.ThrowsAsync<PostgresException>(() => conn.ExecuteScalarAsync<long?>(
            "select mfa_last_used_step from staff_user where id = @id", new { id }, tx));
        Assert.Equal("42501", read.SqlState);
        await tx.RollbackAsync();

        var (conn2, tx2) = await OpenStaffTxAsync(fx.LakeForestId);
        await using var _c2 = conn2; await using var _t2 = tx2;
        var write = await Assert.ThrowsAsync<PostgresException>(() => conn2.ExecuteAsync(
            "update staff_user set mfa_last_used_step = 1 where id = @id", new { id }, tx2));
        Assert.Equal("42501", write.SqlState);
        Assert.Null(await StoredAsync(id));
    }

    [Fact]
    public async Task A_tenant_that_is_not_the_sessions_is_refused_with_42501_and_writes_nothing()
    {
        var id = await NewAccountAsync();
        var (conn, tx) = await OpenStaffTxAsync(fx.LakeForestId);
        await using var _c = conn; await using var _t = tx;

        var ex = await Assert.ThrowsAsync<PostgresException>(() => MfaStepGuard.TryConsumeAsync(tx, fx.OtherCityId, id, 5_000));

        Assert.Equal("42501", ex.SqlState);
        Assert.Null(await StoredAsync(id));
    }

    /// <summary>Consumes one step in its own committed transaction.</summary>
    private async Task<bool> ConsumeAsync(Guid staffId, long step, Guid? tenantId = null)
    {
        var (conn, tx) = await OpenStaffTxAsync(tenantId ?? fx.LakeForestId);
        await using var _c = conn; await using var _t = tx;
        var ok = await MfaStepGuard.TryConsumeAsync(tx, tenantId ?? fx.LakeForestId, staffId, step);
        await tx.CommitAsync();
        return ok;
    }

    private async Task<long?> StoredAsync(Guid staffId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long?>("select mfa_last_used_step from staff_user where id = @id", new { id = staffId });
    }

    [Fact]
    public async Task A_first_step_is_accepted_and_stored()
    {
        var id = await NewAccountAsync();
        Assert.Null(await StoredAsync(id));

        Assert.True(await ConsumeAsync(id, 5_000));

        Assert.Equal(5_000, await StoredAsync(id));
    }

    [Fact]
    public async Task The_same_step_is_refused()   // kills "<" where "<=" is needed
    {
        var id = await NewAccountAsync();
        Assert.True(await ConsumeAsync(id, 5_000));

        Assert.False(await ConsumeAsync(id, 5_000));
    }

    [Fact]
    public async Task A_lower_step_is_refused_and_does_not_move_the_stored_step()
    {
        var id = await NewAccountAsync();
        Assert.True(await ConsumeAsync(id, 5_000));

        Assert.False(await ConsumeAsync(id, 4_999));
        Assert.False(await ConsumeAsync(id, 1));

        Assert.Equal(5_000, await StoredAsync(id));
    }

    [Fact]
    public async Task A_higher_step_is_accepted_and_moves_the_stored_step_forward()
    {
        var id = await NewAccountAsync();
        Assert.True(await ConsumeAsync(id, 5_000));

        Assert.True(await ConsumeAsync(id, 5_001));
        Assert.Equal(5_001, await StoredAsync(id));
    }

    [Fact]
    public async Task One_accounts_step_does_not_spend_another_accounts()
    {
        var a = await NewAccountAsync();
        var b = await NewAccountAsync();
        Assert.True(await ConsumeAsync(a, 5_000));

        Assert.True(await ConsumeAsync(b, 5_000));
    }

    [Fact]
    public async Task An_unknown_account_and_an_account_of_another_tenant_are_refused_and_nothing_is_written()
    {
        var lake = await NewAccountAsync();

        Assert.False(await ConsumeAsync(Guid.NewGuid(), 5_000));
        // The right account id under the wrong tenant: the tenant condition and RLS both say no.
        Assert.False(await ConsumeAsync(lake, 5_000, fx.OtherCityId));
        Assert.Null(await StoredAsync(lake));
    }

    // Two requests presenting one code at the same moment. A takes the step and has not committed. B must WAIT for A's row lock
    // at its read; when A commits, B reads A's step and is refused. Without the lock B reads the old value, passes the comparison,
    // and writes: both are accepted and the code has been used twice.
    [Fact]
    public async Task Two_concurrent_requests_with_one_step_cannot_both_be_accepted()
    {
        var id = await NewAccountAsync();
        var (connA, txA) = await OpenStaffTxAsync(fx.LakeForestId);
        await using var _ca = connA; await using var _ta = txA;
        var (connB, txB) = await OpenStaffTxAsync(fx.LakeForestId);
        await using var _cb = connB; await using var _tb = txB;
        var pidB = await connB.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: txB);

        Assert.True(await MfaStepGuard.TryConsumeAsync(txA, fx.LakeForestId, id, 7_000));   // A: stored in its transaction, not committed

        var b = MfaStepGuard.TryConsumeAsync(txB, fx.LakeForestId, id, 7_000);

        // Wait until B is blocked on a lock (polled, not slept: no timing assumption), then let A commit.
        await using (var watcher = await fx.OpenPrivilegedAsync())
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            string? wait = null;
            while (DateTime.UtcNow < deadline && wait != "Lock")
            {
                if (b.IsCompleted) break;
                wait = await watcher.ExecuteScalarAsync<string?>("select wait_event_type from pg_stat_activity where pid = @pid", new { pid = pidB });
                if (wait != "Lock") await Task.Delay(25);
            }
            Assert.False(b.IsCompleted && wait != "Lock", "B finished without ever waiting on A's lock");
        }
        Assert.False(b.IsCompletedSuccessfully && await b, "B was accepted while A held the step");

        await txA.CommitAsync();
        var acceptedB = await b.WaitAsync(TimeSpan.FromSeconds(15));
        await txB.CommitAsync();

        Assert.False(acceptedB, "both concurrent requests were accepted with the same step");
        Assert.Equal(7_000, await StoredAsync(id));
    }
}

[Collection(PorticoCollection.Name)]
public sealed class StaffMfaStepHttpTests(PorticoFixture fx)
{
    private static long StepOf(DateTimeOffset t) => t.ToUnixTimeSeconds() / 30;

    private async Task<long?> StoredAsync(StaffSeed staff)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long?>("select mfa_last_used_step from staff_user where id = @id", new { id = staff.Id });
    }

    private async Task<HttpResponseMessage> SignInWithAsync(HttpClient client, StaffSeed staff, string code)
    {
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        return await StaffLogin.VerifyStepAsync(client, pending!, code);
    }

    [Fact]
    public async Task The_stored_step_is_the_step_of_the_code_that_was_used()
    {
        var staff = await fx.SeedLakeStaffAsync("mfastep-stored", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var now = DateTimeOffset.UtcNow;
        var nextStepCode = TotpService.ComputeCode(staff.TotpSecret, now.AddSeconds(30));   // valid whichever side of a boundary the server is on

        var response = await SignInWithAsync(client, staff, nextStepCode);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(StepOf(now) + 1, await StoredAsync(staff));
    }

    [Fact]
    public async Task A_code_from_an_earlier_step_is_refused_after_a_later_step_was_used()
    {
        var staff = await fx.SeedLakeStaffAsync("mfastep-lower", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var now = DateTimeOffset.UtcNow;
        var later = TotpService.ComputeCode(staff.TotpSecret, now.AddSeconds(30));
        var earlier = TotpService.ComputeCode(staff.TotpSecret, now);

        Assert.Equal(HttpStatusCode.NoContent, (await SignInWithAsync(client, staff, later)).StatusCode);
        var replay = await SignInWithAsync(client, staff, earlier);   // a genuine code, in the window, one step older

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(replay));
        Assert.Null(StaffLogin.CookieHeader(replay));
        Assert.Equal(StepOf(now) + 1, await StoredAsync(staff));
    }

    [Fact]
    public async Task The_next_code_is_accepted_after_one_was_spent()
    {
        var staff = await fx.SeedLakeStaffAsync("mfastep-forward", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var now = DateTimeOffset.UtcNow;
        var current = TotpService.ComputeCode(staff.TotpSecret, now);
        var next = TotpService.ComputeCode(staff.TotpSecret, now.AddSeconds(30));

        Assert.Equal(HttpStatusCode.NoContent, (await SignInWithAsync(client, staff, current)).StatusCode);
        var second = await SignInWithAsync(client, staff, next);   // the rule is "strictly later", not "one sign-in per window"

        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        Assert.NotNull(StaffLogin.CookieHeader(second));
    }

    [Fact]
    public async Task A_replay_is_audited_with_its_own_reason_and_counted_like_a_wrong_code()
    {
        var staff = await fx.SeedLakeStaffAsync("mfastep-audit", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var code = StaffLogin.CurrentCode(staff);
        Assert.Equal(HttpStatusCode.NoContent, (await SignInWithAsync(client, staff, code)).StatusCode);
        var (failedBefore, _) = await AuthAuditQueries.StaffStateAsync(fx, staff.Id);
        Assert.Equal(0L, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", staff.Email, "replayed_code"));

        var replay = await SignInWithAsync(client, staff, code);

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(1L, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", staff.Email, "replayed_code"));
        var (failedAfter, _) = await AuthAuditQueries.StaffStateAsync(fx, staff.Id);
        Assert.Equal(failedBefore + 1, failedAfter);
    }

    // consume_staff_mfa_step waits at most 3 s for the staff row's lock (lock_timeout) and then raises 55P03. That is "another
    // transaction holds this account's row", never a server fault and never a replay: the answer is the SAME 401 as a wrong code,
    // the transaction is rolled back so the code is NOT spent, the timeout is audited with its own reason, and the same code works
    // once the row is free. The lock is held from a separate connection for longer than the timeout, so the request really queues.
    [Fact]
    public async Task A_contended_staff_row_answers_like_a_wrong_code_and_does_not_spend_the_code()
    {
        var staff = await fx.SeedLakeStaffAsync("mfastep-contended", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var code = StaffLogin.CurrentCode(staff);
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        var timeoutsBefore = await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", staff.Email, "lock_timeout");
        var wrong = await StaffLogin.VerifyStepAsync(client, pending!, code == "000000" ? "000001" : "000000");

        HttpResponseMessage contended;
        TimeSpan elapsed;
        await using (var holder = await fx.OpenPrivilegedAsync())
        await using (var tx = await holder.BeginTransactionAsync())
        {
            await holder.ExecuteAsync("select 1 from staff_user where id = @id for update", new { id = staff.Id }, tx);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            contended = await StaffLogin.VerifyStepAsync(client, pending!, code).WaitAsync(TimeSpan.FromSeconds(30));
            elapsed = clock.Elapsed;
            await tx.RollbackAsync();
        }

        Assert.Equal(HttpStatusCode.Unauthorized, contended.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await contended.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(contended));
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(10));   // it really waited out the 3 s lock_timeout, and did not hang
        Assert.Null(await StoredAsync(staff));                                          // rolled back: the code was not spent
        Assert.Equal(timeoutsBefore + 1, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", staff.Email, "lock_timeout"));

        var retry = await StaffLogin.VerifyStepAsync(client, pending!, code);           // the row is free: the same code signs in
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
        Assert.NotNull(StaffLogin.CookieHeader(retry));
    }

    [Fact]
    public async Task A_replay_looks_exactly_like_a_wrong_code_to_the_caller()
    {
        var staff = await fx.SeedLakeStaffAsync("mfastep-oracle", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var code = StaffLogin.CurrentCode(staff);
        Assert.Equal(HttpStatusCode.NoContent, (await SignInWithAsync(client, staff, code)).StatusCode);
        var wrongCode = code == "000000" ? "000001" : "000000";

        var replay = await SignInWithAsync(client, staff, code);
        var wrong = await SignInWithAsync(client, staff, wrongCode);

        Assert.Equal(wrong.StatusCode, replay.StatusCode);
        Assert.Equal(await wrong.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(wrong.Headers.Contains("Set-Cookie"), replay.Headers.Contains("Set-Cookie"));
    }
}
