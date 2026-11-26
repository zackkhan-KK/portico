// A burst of parallel guesses must hit the lockout like serial ones. Without a lock held
// across "read locked_until, then count and lock", every request in the burst reads
// locked_until = null, each counts only committed rows, and the burst gets N guesses
// and may never lock the account at all.
using System.Net;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthConcurrencyTests(PorticoFixture fx)
{
    private const int Burst = 30;

    [Fact]
    public async Task Parallel_wrong_passwords_lock_the_account_like_serial_ones()
    {
        var client = fx.ClientFor("lakeforest");
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, "nobody-burst@lakeforest.test", "x");
        var referenceBody = await reference.Content.ReadAsStringAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, Burst).Select(async i =>
        {
            var (response, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeBurstLogin.Email, $"wrong {i}");
            return (response.StatusCode, cookie);
        }));
        Assert.All(responses, r => { Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode); Assert.Null(r.cookie); });

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync<(DateTime? LockedUntil, int FailedLogins)>(
            "select locked_until, failed_logins from staff_user where id = @id", new { id = fx.LakeBurstLogin.Id });
        Assert.NotNull(row.LockedUntil);
        Assert.True(row.FailedLogins >= 10, $"failed_logins was {row.FailedLogins}");

        // Locked means locked, even for the correct password, and it says nothing different.
        var (locked, cookie2) = await StaffLogin.PasswordStepAsync(client, fx.LakeBurstLogin.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(referenceBody, await locked.Content.ReadAsStringAsync());
        Assert.Null(cookie2);

        // The lock is a single transition, however many requests raced to cause it.
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'auth.locked' and after->>'email_hash' = @hash",
            new { t = fx.LakeForestId, hash = StaffAuthTests.EmailHash(fx.LakeBurstLogin.Email) }));
    }

    [Fact]
    public async Task Parallel_wrong_mfa_codes_on_one_pending_cookie_lock_the_account()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeBurstVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);
        var current = StaffLogin.CurrentCode(fx.LakeBurstVerify);
        var wrong = Enumerable.Range(0, 1_000_000).Select(n => n.ToString("D6")).Where(c => c != current).Take(Burst).ToList();

        var statuses = await Task.WhenAll(wrong.Select(async code =>
            (await StaffLogin.VerifyStepAsync(client, pending!, code)).StatusCode));
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Unauthorized, s));

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync<(DateTime? LockedUntil, int FailedLogins)>(
            "select locked_until, failed_logins from staff_user where id = @id", new { id = fx.LakeBurstVerify.Id });
        Assert.NotNull(row.LockedUntil);
        Assert.True(row.FailedLogins >= 10, $"failed_logins was {row.FailedLogins}");

        // The right code on the same pending cookie no longer signs in.
        var correct = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeBurstVerify));
        Assert.Equal(HttpStatusCode.Unauthorized, correct.StatusCode);
        Assert.Null(StaffLogin.CookieHeader(correct));
    }
}
