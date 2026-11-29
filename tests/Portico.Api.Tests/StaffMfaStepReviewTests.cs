// totp-replay.1: what review of the one-time TOTP step asked to be proved over HTTP, beyond StaffMfaReplayTests / StaffMfaStepTests.
//   1. replaying one code up to the lockout limit locks the account, and the next attempt, even with a GOOD unspent code, gets the lock response;
//   3. the +/-1 step skew: a first sign-in with the PREVIOUS step's code is accepted; spending the NEXT step's code refuses the current step's;
//   4. the replay's audit row: tenant, actor and reason, and no auth.login_succeeded row is written for the replay;
//   5. a pending credential from one tenant, presented to another tenant's host, is refused and spends nothing;
//   6. CurrentCode refuses a second call for an account marked as a replay account (it clears the spent step, which would defeat the replay).
// Nothing here depends on the clock crossing a 30 s boundary: the skew tests first wait until the clock is in the middle of a step (seconds 3 to 20 of 30),
// and the rest use the code of the test's own step or one step either side, which the server accepts whichever side of a boundary it lands on.
using System.Net;
using Dapper;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffMfaStepReviewTests(PorticoFixture fx)
{
    private const int LockThreshold = 10;   // 10 failures in 15 minutes (007)
    private static long StepOf(DateTimeOffset t) => t.ToUnixTimeSeconds() / 30;

    /// <summary>Waits until the clock is 3 to 20 s into a 30 s step, so a test that takes a few seconds cannot straddle a boundary.</summary>
    private static async Task WaitForMidStepAsync()
    {
        while (true)
        {
            var into = DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30;
            if (into is >= 3 and < 20) return;
            await Task.Delay(500);
        }
    }

    private async Task<long?> StoredAsync(StaffSeed staff)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long?>("select mfa_last_used_step from staff_user where id = @id", new { id = staff.Id });
    }

    /// <summary>
    /// The auth.locked rows for this account. Written by the endpoint (keyed by the email hash) before 010, and by record_staff_login_failure itself (keyed by
    /// the staff id, entity_id) from 010 on; this counts either, so the same test holds on both schemas.
    /// </summary>
    private async Task<long> LockEventsAsync(StaffSeed staff)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where tenant_id = @t and action = 'auth.locked' and (after->>'email_hash' = @hash or entity_id = @id)
            """, new { t = fx.LakeForestId, hash = AuthAuditQueries.EmailHash(staff.Email), id = staff.Id });
    }

    private async Task<HttpResponseMessage> VerifyOnFreshPasswordStepAsync(HttpClient client, StaffSeed staff, string code)
    {
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        return await StaffLogin.VerifyStepAsync(client, pending!, code);
    }

    // ---- 1. lockout through replays --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Replaying_one_code_up_to_the_limit_locks_the_account_and_the_next_attempt_gets_the_lock_response()
    {
        var staff = await fx.SeedLakeStaffAsync("mfareview-lockout", "staff_reviewer", replayAccount: true);
        var client = fx.ClientFor("lakeforest");
        var code = StaffLogin.CurrentCode(staff);
        var (s1, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, s1.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await StaffLogin.VerifyStepAsync(client, pending!, code)).StatusCode);   // spends the step; a success resets the counters
        var spent = await StoredAsync(staff);
        Assert.NotNull(spent);

        for (var i = 1; i < LockThreshold; i++)
        {
            var replay = await StaffLogin.VerifyStepAsync(client, pending!, code);
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        }
        var (failedAtNine, lockedAtNine) = await AuthAuditQueries.StaffStateAsync(fx, staff.Id);
        Assert.Equal(LockThreshold - 1, failedAtNine);
        Assert.Null(lockedAtNine);                                                       // nine replays are not a lock

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.VerifyStepAsync(client, pending!, code)).StatusCode);   // the tenth
        var (_, locked) = await AuthAuditQueries.StaffStateAsync(fx, staff.Id);
        Assert.NotNull(locked);
        Assert.True(locked > DateTime.UtcNow.AddMinutes(14), $"locked_until {locked:O} is not about 15 minutes ahead");
        Assert.Equal(LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", staff.Email, "replayed_code"));
        Assert.Equal(1, await LockEventsAsync(staff));

        // The next attempt carries a GOOD code that has not been spent (the next step's, inside the skew window). It must still get the
        // lock response: the same 401 invalid_code and headers as a wrong code, no cookie, audited as 'locked', and the step is not spent.
        var good = TotpService.ComputeCode(staff.TotpSecret, DateTimeOffset.UtcNow.AddSeconds(30));
        var wrongCode = good == "000000" ? "000001" : "000000";
        var lockedAttempt = await StaffLogin.VerifyStepAsync(client, pending!, good);
        var wrongAttempt = await StaffLogin.VerifyStepAsync(client, pending!, wrongCode);
        Assert.Equal(HttpStatusCode.Unauthorized, lockedAttempt.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(lockedAttempt));
        Assert.Equal(await wrongAttempt.Content.ReadAsStringAsync(), await lockedAttempt.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(lockedAttempt));
        Assert.Equal(2, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", staff.Email, "locked"));   // the good code and the wrong one
        Assert.Equal(spent, await StoredAsync(staff));                                   // the lock came before the step was spent
        Assert.Equal(1, await LockEventsAsync(staff));                                      // being locked is not a second lock
    }

    // ---- 3. the +/-1 skew over HTTP -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_first_sign_in_with_the_previous_steps_code_is_accepted_and_stores_that_step()
    {
        await WaitForMidStepAsync();
        var staff = await fx.SeedLakeStaffAsync("mfareview-skew-minus", "staff_reviewer");
        var now = DateTimeOffset.UtcNow;
        var previous = TotpService.ComputeCode(staff.TotpSecret, now.AddSeconds(-30));

        var response = await VerifyOnFreshPasswordStepAsync(fx.ClientFor("lakeforest"), staff, previous);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.NotNull(StaffLogin.CookieHeader(response));
        Assert.Equal(StepOf(now) - 1, await StoredAsync(staff));
    }

    [Fact]
    public async Task Spending_the_next_steps_code_refuses_the_current_and_the_previous_steps_codes()
    {
        await WaitForMidStepAsync();
        var staff = await fx.SeedLakeStaffAsync("mfareview-skew-plus", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");
        var now = DateTimeOffset.UtcNow;
        var next = TotpService.ComputeCode(staff.TotpSecret, now.AddSeconds(30));
        var current = TotpService.ComputeCode(staff.TotpSecret, now);
        var previous = TotpService.ComputeCode(staff.TotpSecret, now.AddSeconds(-30));
        Assert.Equal(HttpStatusCode.NoContent, (await VerifyOnFreshPasswordStepAsync(client, staff, next)).StatusCode);
        Assert.Equal(StepOf(now) + 1, await StoredAsync(staff));

        foreach (var older in new[] { current, previous })
        {
            var refused = await VerifyOnFreshPasswordStepAsync(client, staff, older);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(refused));
            Assert.Null(StaffLogin.CookieHeader(refused));
        }
        Assert.Equal(StepOf(now) + 1, await StoredAsync(staff));                         // refusals did not move it
    }

    // ---- 4. the replay's audit row ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_replay_writes_one_system_audit_row_in_its_tenant_with_its_reason_and_no_sign_in_row()
    {
        var staff = await fx.SeedLakeStaffAsync("mfareview-audit", "staff_reviewer", replayAccount: true);
        var client = fx.ClientFor("lakeforest");
        var code = StaffLogin.CurrentCode(staff);
        var (s1, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, s1.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await StaffLogin.VerifyStepAsync(client, pending!, code)).StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        var signedIn = () => db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where action = 'auth.login_succeeded' and actor_id = @id", new { id = staff.Id });
        Assert.Equal(1, await signedIn());

        var replay = await StaffLogin.VerifyStepAsync(client, pending!, code);

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        var rows = (await db.QueryAsync<(Guid TenantId, string ActorType, Guid? ActorId, string? EntityType, string? Reason, string? EmailHash)>("""
            select tenant_id, actor_type, actor_id, entity_type, after->>'reason', after->>'email_hash'
            from audit_event
            where action = 'auth.mfa_failed' and after->>'email_hash' = @hash and after->>'reason' = 'replayed_code'
            """, new { hash = AuthAuditQueries.EmailHash(staff.Email) })).ToList();
        var row = Assert.Single(rows);
        Assert.Equal(fx.LakeForestId, row.TenantId);
        Assert.Equal("system", row.ActorType);                                           // written before any actor exists, by record_auth_event
        Assert.Null(row.ActorId);
        Assert.Equal("replayed_code", row.Reason);
        Assert.Equal(AuthAuditQueries.EmailHash(staff.Email), row.EmailHash);
        Assert.Equal(0, await db.ExecuteScalarAsync<long>(                               // never the raw address
            "select count(*) from audit_event where tenant_id = @t and after::text ilike '%' || @email || '%'", new { t = fx.LakeForestId, email = staff.Email }));
        Assert.Equal(1, await signedIn());                                               // the replay wrote NO auth.login_succeeded row
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from login_attempt where tenant_id = @t and email = @email and succeeded", new { t = fx.LakeForestId, email = staff.Email }));
    }

    // ---- 5. cross-tenant refusal over HTTP -------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pending_credential_presented_to_another_tenants_host_is_refused_and_spends_nothing()
    {
        var staff = await fx.SeedLakeStaffAsync("mfareview-crosstenant", "staff_reviewer", replayAccount: true);
        var lake = fx.ClientFor("lakeforest");
        var other = fx.ClientFor("othercity");
        var code = StaffLogin.CurrentCode(staff);
        var (s1, pending) = await StaffLogin.PasswordStepAsync(lake, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, s1.StatusCode);
        var since = DateTime.UtcNow.AddSeconds(-1);

        var refused = await StaffLogin.VerifyStepAsync(other, pending!, code);          // a valid code for this account, at the wrong city

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Null(StaffLogin.CookieHeader(refused));
        Assert.Null(await StoredAsync(staff));                                           // nothing was spent
        var (failed, locked) = await AuthAuditQueries.StaffStateAsync(fx, staff.Id);
        Assert.Equal(0, failed);
        Assert.Null(locked);
        await using (var db = await fx.OpenPrivilegedAsync())
            Assert.Equal(0, await db.ExecuteScalarAsync<long>(                           // and no tenant's audit trail holds a row about this address
                "select count(*) from audit_event where after->>'email_hash' = @hash and created_at >= @since",
                new { hash = AuthAuditQueries.EmailHash(staff.Email), since }));

        var legit = await StaffLogin.VerifyStepAsync(lake, pending!, code);              // the same code still signs in at its own city
        Assert.Equal(HttpStatusCode.NoContent, legit.StatusCode);
    }

    // ---- 6. the CurrentCode reset is guarded ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_replay_account_refuses_a_second_CurrentCode()
    {
        var staff = await fx.SeedLakeStaffAsync("mfareview-guard", "staff_reviewer", replayAccount: true);
        _ = StaffLogin.CurrentCode(staff);                                               // the one code a replay assertion may ask for

        var ex = Assert.Throws<InvalidOperationException>(() => StaffLogin.CurrentCode(staff));

        Assert.Contains("replay", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(staff.Email, ex.Message);
    }

    [Fact]
    public async Task An_ordinary_account_may_ask_for_a_code_any_number_of_times()
    {
        var staff = await fx.SeedLakeStaffAsync("mfareview-ordinary", "staff_reviewer");
        var client = fx.ClientFor("lakeforest");

        for (var i = 0; i < 3; i++) _ = await StaffLogin.SignInAsync(client, staff);     // three sign-ins in one step: each asks CurrentCode again
    }
}
