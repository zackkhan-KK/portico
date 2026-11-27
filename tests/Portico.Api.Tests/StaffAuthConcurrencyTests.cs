// A burst of parallel guesses must hit the lockout like serial ones. Without a lock held
// across "read locked_until, then count and lock", every request in the burst reads
// locked_until = null, each counts only committed rows, and the burst gets N guesses
// and may never lock the account at all.
//
// Two kinds of proof. The deterministic one holds begin_staff_login's advisory lock from a
// separate connection and shows the endpoints really wait on it. The burst one shows the
// guesses the burst gets are exactly the ten the policy allows, no more.
using System.Net;
using Dapper;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthConcurrencyTests(PorticoFixture fx)
{
    private const int Burst = 30;
    private const int LockThreshold = 10;
    private static readonly TimeSpan HeldFor = TimeSpan.FromMilliseconds(1500);

    // ---- Deterministic: the endpoints take the per-account lock -------------------------------

    /// <summary>
    /// Holds the advisory lock begin_staff_login takes for this account, starts the request, proves it
    /// has NOT completed while the lock is held, then releases the lock and returns the response.
    /// </summary>
    private async Task<HttpResponseMessage> SendWhileLockHeldAsync(StaffSeed account, Func<Task<HttpResponseMessage>> send)
    {
        await using var blocker = await fx.OpenPrivilegedAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await blocker.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended(@key, 0))",
            new { key = $"{fx.LakeForestId}:{account.Email.ToLowerInvariant()}" }, tx);

        var request = send();
        var first = await Task.WhenAny(request, Task.Delay(HeldFor));
        Assert.True(first != request, "the request completed while another transaction held the account's lock");

        await tx.RollbackAsync();
        return await request.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task<string> UnknownAccountBodyAsync(HttpClient client)
    {
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, "nobody-probe@lakeforest.test", "x");
        return await reference.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Login_waits_for_the_account_lock()
    {
        var client = fx.ClientFor("lakeforest");
        var referenceBody = await UnknownAccountBodyAsync(client);

        var response = await SendWhileLockHeldAsync(fx.LakeProbeLogin,
            async () => (await StaffLogin.PasswordStepAsync(client, fx.LakeProbeLogin.Email, "wrong password")).Response);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_account_lock_ignores_the_case_of_the_email()
    {
        var client = fx.ClientFor("lakeforest");
        var referenceBody = await UnknownAccountBodyAsync(client);
        var upper = fx.LakeProbeLogin.Email.ToUpperInvariant();
        Assert.NotEqual(fx.LakeProbeLogin.Email, upper);

        var response = await SendWhileLockHeldAsync(fx.LakeProbeLogin,
            async () => (await StaffLogin.PasswordStepAsync(client, upper, "wrong password")).Response);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Mfa_verify_waits_for_the_account_lock()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeProbeVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        var wrong = StaffLogin.CurrentCode(fx.LakeProbeVerify) == "000000" ? "111111" : "000000";

        var response = await SendWhileLockHeldAsync(fx.LakeProbeVerify,
            () => StaffLogin.VerifyStepAsync(client, pending!, wrong));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(response));
    }

    // ---- Burst: exactly the permitted guesses, then locked -----------------------------------

    /// <summary>
    /// The 20 attempts after the tenth are queued behind the account lock, and the lock is held for the whole
    /// request (including one Argon2id verification). begin_staff_login now waits at most 3 s (migration 008),
    /// so on a slow host the tail of a 30-deep burst times out: it gets the same 401 and is recorded as
    /// NOTHING (rolled back). Every attempt that WAS recorded after the tenth is a 'locked' rejection, so the
    /// count is between 1 and 20; what must stay exact is the ten guesses and the single lock, asserted by the caller.
    /// </summary>
    private static void AssertQueuedAttemptsWereLockedOrTimedOut(long lockedRows, int slow) =>
        Assert.InRange(lockedRows, Math.Max(0, (Burst - LockThreshold) - slow), Burst - LockThreshold);

    /// <summary>An attempt that took this long waited out begin_staff_login's 3 s lock_timeout (with margin for the response): it timed out and recorded nothing.</summary>
    private static readonly TimeSpan SlowAttempt = TimeSpan.FromSeconds(2.9);

    [Fact]
    public async Task Parallel_wrong_passwords_get_exactly_ten_guesses_then_the_account_is_locked()
    {
        var client = fx.ClientFor("lakeforest");
        var referenceBody = await UnknownAccountBodyAsync(client);

        var responses = await Task.WhenAll(Enumerable.Range(0, Burst).Select(async i =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (response, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeBurstLogin.Email, $"wrong {i}");
            return (response.StatusCode, cookie, Slow: clock.Elapsed >= SlowAttempt);
        }));
        var slow = responses.Count(r => r.Slow);
        Assert.All(responses, r => { Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode); Assert.Null(r.cookie); });

        var state = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeBurstLogin.Id);
        Assert.NotNull(state.LockedUntil);
        Assert.Equal(LockThreshold, state.FailedLogins);

        var email = fx.LakeBurstLogin.Email;
        Assert.Equal(LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email, "wrong_password"));
        AssertQueuedAttemptsWereLockedOrTimedOut(await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email, "locked"), slow);
        Assert.Equal(1, await AuthAuditQueries.StaffLockedCountAsync(fx, fx.LakeBurstLogin.Id));

        // Locked means locked, even for the correct password, and it says nothing different.
        var (locked, cookie2) = await StaffLogin.PasswordStepAsync(client, email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(referenceBody, await locked.Content.ReadAsStringAsync());
        Assert.Null(cookie2);
    }

    [Fact]
    public async Task Parallel_wrong_mfa_codes_on_one_pending_cookie_get_exactly_ten_guesses_then_the_account_is_locked()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeBurstVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);

        // No wrong code may be one the server would accept. The server accepts the current step and one
        // either side; excluding two either side leaves room for a step boundary passing mid-test.
        var now = DateTimeOffset.UtcNow;
        var valid = Enumerable.Range(-2, 5)
            .Select(step => TotpService.ComputeCode(fx.LakeBurstVerify.TotpSecret, now.AddSeconds(30 * step)))
            .ToHashSet();
        var wrong = Enumerable.Range(0, 1_000_000).Select(n => n.ToString("D6")).Where(c => !valid.Contains(c)).Take(Burst).ToList();

        var results = await Task.WhenAll(wrong.Select(async code =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var status = (await StaffLogin.VerifyStepAsync(client, pending!, code)).StatusCode;
            return (Status: status, Slow: clock.Elapsed >= SlowAttempt);
        }));
        var slow = results.Count(r => r.Slow);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Unauthorized, r.Status));

        var state = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeBurstVerify.Id);
        Assert.NotNull(state.LockedUntil);
        Assert.Equal(LockThreshold, state.FailedLogins);

        var email = fx.LakeBurstVerify.Email;
        Assert.Equal(LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email, "wrong_code"));
        AssertQueuedAttemptsWereLockedOrTimedOut(await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email, "locked"), slow);
        Assert.Equal(1, await AuthAuditQueries.StaffLockedCountAsync(fx, fx.LakeBurstVerify.Id));

        // The right code on the same pending cookie no longer signs in.
        var correct = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeBurstVerify));
        Assert.Equal(HttpStatusCode.Unauthorized, correct.StatusCode);
        Assert.Null(StaffLogin.CookieHeader(correct));
    }
}
