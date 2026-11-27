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
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthConcurrencyTests(PorticoFixture fx)
{
    private const int Burst = 30;
    private const int LockThreshold = 10;
    private static readonly TimeSpan HeldFor = TimeSpan.FromMilliseconds(1500);
    // The slow-hasher burst. If the hash ran INSIDE the account lock, the Nth queued attempt would wait (N-1) x HashDuration for it; the
    // test can only tell the two designs apart if that reaches the function's lock_timeout (begin_staff_login, migration 007/010) for a small N.
    private static readonly TimeSpan HashDuration = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(3);
    private const int AttemptsBehindTheLockThatTimeOut = 3;   // the third queued attempt would wait 2 x HashDuration = LockTimeout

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

    /// <summary>A password check that takes 1.5 s, so holding the account lock across it is impossible to miss.</summary>
    private sealed class SlowHasher(IPasswordHasher inner) : IPasswordHasher
    {
        public string Hash(string password) => inner.Hash(password);
        public bool Verify(string password, string storedHash) { Thread.Sleep(HashDuration); return inner.Verify(password, storedHash); }
    }

    private static PorticoApiFactory SlowHashHost(string appConnectionString) => new(appConnectionString)
    {
        ExtraServices = services =>
        {
            services.Remove(services.Single(d => d.ServiceType == typeof(IPasswordHasher)));
            services.AddSingleton<IPasswordHasher>(sp => new SlowHasher(new Argon2idPasswordHasher()));
        },
    };

    /// <summary>Thirty parallel wrong passwords for one account against a host whose hash takes <see cref="HashDuration"/>.</summary>
    private async Task AssertSlowBurstIsExactAsync(PorticoApiFactory host, StaffSeed staff)
    {
        // The margin that makes this test mean something: with the hash inside the lock, the third queued attempt waits
        // (3 - 1) x HashDuration, which must reach the lock_timeout, or a lock held across the hash would go unnoticed.
        Assert.True(HashDuration * (AttemptsBehindTheLockThatTimeOut - 1) >= LockTimeout,
                    $"{AttemptsBehindTheLockThatTimeOut - 1} x {HashDuration.TotalSeconds}s must reach the {LockTimeout.TotalSeconds}s lock_timeout");

        using var client = host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });
        var statuses = await Task.WhenAll(Enumerable.Range(0, Burst).Select(async i =>
            (await StaffLogin.PasswordStepAsync(client, staff.Email, $"wrong {i}")).Response.StatusCode));
        if (statuses.Any(s => s != HttpStatusCode.Unauthorized))
            Assert.Fail("not every sign-in under load was a plain 401 (" + string.Join(",", statuses.GroupBy(s => (int)s).Select(g => $"{g.Key}x{g.Count()}")) + "); the host logged: " + string.Join(" || ", host.CapturedLogs().Where(l => l.Contains(" Error:")).Select(l => l[..Math.Min(l.Length, 600)]).Take(2)));
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Unauthorized, s));

        var state = await AuthAuditQueries.StaffStateAsync(fx, staff.Id);
        Assert.NotNull(state.LockedUntil);
        Assert.Equal(LockThreshold, state.FailedLogins);
        Assert.Equal(LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", staff.Email, "wrong_password"));
        Assert.Equal(Burst - LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", staff.Email, "locked"));
        Assert.Equal(0, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", staff.Email, "lock_timeout"));
        Assert.Equal(1, await AuthAuditQueries.StaffLockedCountAsync(fx, staff.Id));
    }

    [Fact]
    public async Task A_slow_password_check_never_holds_the_account_lock_so_a_burst_is_still_exactly_ten_guesses_and_twenty_locked()
    {
        // WHAT THIS PROVES: the account lock is not held across the hash (no lock_timeout, exactly ten guesses evaluated), and a
        // BOUNDED pool queues a burst bigger than itself instead of failing it. The pools are small (8) on purpose, so thirty
        // attempts must queue. It does NOT prove the shipped default pool sizes are enough for any server: that is the next test.
        var smallPools = new Npgsql.NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 8 }.ConnectionString;
        using var host = SlowHashHost(smallPools);
        await AssertSlowBurstIsExactAsync(host, fx.LakeSlowHash);
    }

    [Fact]
    public async Task The_same_slow_burst_with_the_shipped_default_pool_sizes_is_also_exact()
    {
        // No override: app 40 and sign-in 20, as PoolDefaults ships them. One instance on a 100-slot server. The idle pools the
        // other hosts left behind are released first, because in production there is no other host on the server, and
        // leaving them would double-count (that was how the 53300 first showed).
        // Idle connections are released from BOTH kinds of pool: the static ones (the fixture's privileged connections) and the
        // data-source ones, which ClearAllPools does not touch (the shared host's app and sign-in pools, up to 60 idle slots).
        Npgsql.NpgsqlConnection.ClearAllPools();
        fx.Factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().Clear();
        fx.Factory.Services.GetRequiredKeyedService<Npgsql.NpgsqlDataSource>(Portico.Api.Infrastructure.Db.AuthDataSource.Key).Clear();
        using var host = SlowHashHost(fx.AppConnectionString);
        await AssertSlowBurstIsExactAsync(host, fx.LakeSlowHashDefaults);
    }

    // The Argon2id hash runs OUTSIDE the per-account lock (two short transactions on ONE connection: the lock is released across the hash, the
    // connection is not, so the bounded pool is what limits how many hashes run at once), so no
    // queued attempt waits for another's hash and none times out: exactly ten guesses are evaluated, the other twenty
    // meet an already-locked account, and no lock_timeout is ever audited. The assertions below are EXACT.

    [Fact]
    public async Task Parallel_wrong_passwords_get_exactly_ten_guesses_then_the_account_is_locked()
    {
        var client = fx.ClientFor("lakeforest");
        var referenceBody = await UnknownAccountBodyAsync(client);

        var responses = await Task.WhenAll(Enumerable.Range(0, Burst).Select(async i =>
        {
            var (response, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeBurstLogin.Email, $"wrong {i}");
            return (response.StatusCode, cookie);
        }));
        Assert.All(responses, r => { Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode); Assert.Null(r.cookie); });

        var state = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeBurstLogin.Id);
        Assert.NotNull(state.LockedUntil);
        Assert.Equal(LockThreshold, state.FailedLogins);

        var email = fx.LakeBurstLogin.Email;
        Assert.Equal(LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email, "wrong_password"));
        Assert.Equal(Burst - LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email, "locked"));
        Assert.Equal(0, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", email, "lock_timeout"));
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
            var status = (await StaffLogin.VerifyStepAsync(client, pending!, code)).StatusCode;
            return status;
        }));
        Assert.All(results, status => Assert.Equal(HttpStatusCode.Unauthorized, status));

        var state = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeBurstVerify.Id);
        Assert.NotNull(state.LockedUntil);
        Assert.Equal(LockThreshold, state.FailedLogins);

        var email = fx.LakeBurstVerify.Email;
        Assert.Equal(LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email, "wrong_code"));
        Assert.Equal(Burst - LockThreshold, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email, "locked"));
        Assert.Equal(0, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", email, "lock_timeout"));
        Assert.Equal(1, await AuthAuditQueries.StaffLockedCountAsync(fx, fx.LakeBurstVerify.Id));

        // The right code on the same pending cookie no longer signs in.
        var correct = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeBurstVerify));
        Assert.Equal(HttpStatusCode.Unauthorized, correct.StatusCode);
        Assert.Null(StaffLogin.CookieHeader(correct));
    }
}
