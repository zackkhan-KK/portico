// Staff sign-in through HTTP: enumeration resistance, lockout, mandatory TOTP,
// and tenant binding of the credentials.
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthTests(PorticoFixture fx)
{
    /// <summary>What record_auth_event (006) stores in place of the address: sha256 of the lowercased email.</summary>
    internal static string EmailHash(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.ToLowerInvariant()))).ToLowerInvariant();

    [Fact]
    public async Task Unknown_email_and_wrong_password_get_identical_responses()
    {
        var client = fx.ClientFor("lakeforest");

        var (unknown, unknownCookie) = await StaffLogin.PasswordStepAsync(client, "nobody@lakeforest.test", "whatever password");
        var (wrong, wrongCookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeWrongPassword.Email, "wrong password entirely");

        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(unknown.StatusCode, wrong.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await wrong.Content.ReadAsStringAsync());
        Assert.Null(unknownCookie);
        Assert.Null(wrongCookie);
    }

    [Fact]
    public async Task Credentials_from_another_tenant_are_rejected_like_an_unknown_account()
    {
        var (response, cookie) = await StaffLogin.PasswordStepAsync(
            fx.ClientFor("othercity"), fx.LakeViewer.Email, PorticoFixture.StaffPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_credentials", await StaffBusinessesTests.ErrorCode(response));
        Assert.Null(cookie);
    }

    [Fact]
    public async Task Unknown_tenant_host_gets_404()
    {
        var (response, _) = await StaffLogin.PasswordStepAsync(
            fx.ClientFor("nosuchcity"), fx.LakeViewer.Email, PorticoFixture.StaffPassword);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("tenant_not_found", await StaffBusinessesTests.ErrorCode(response));
    }

    [Fact]
    public async Task Wrong_totp_code_does_not_establish_a_session()
    {
        var client = fx.ClientFor("lakeforest");
        var (_, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeViewer.Email, PorticoFixture.StaffPassword);
        var wrongCode = StaffLogin.CurrentCode(fx.LakeViewer) == "000000" ? "111111" : "000000";

        var response = await StaffLogin.VerifyStepAsync(client, pending!, wrongCode);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(response));
        Assert.Null(StaffLogin.CookieHeader(response));
    }

    [Fact]
    public async Task Account_locks_after_10_failures_in_15_minutes_and_says_nothing_different()
    {
        // Start from a clean slate at the sources the lockout and the audit counts read.
        await using (var reset = await fx.OpenPrivilegedAsync())
        {
            await reset.ExecuteAsync("""
                update staff_user set failed_logins = 0, locked_until = null where id = @id;
                delete from login_attempt where tenant_id = @t and email = @email;
                delete from audit_event where tenant_id = @t and after->>'email_hash' = @hash;
                """, new { id = fx.LakeLockout.Id, t = fx.LakeForestId, email = fx.LakeLockout.Email, hash = EmailHash(fx.LakeLockout.Email) });
        }

        var client = fx.ClientFor("lakeforest");
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, "nobody@lakeforest.test", "x");
        var referenceBody = await reference.Content.ReadAsStringAsync();

        for (var i = 0; i < 10; i++)
        {
            var (fail, _) = await StaffLogin.PasswordStepAsync(client, fx.LakeLockout.Email, $"wrong {i}");
            Assert.Equal(HttpStatusCode.Unauthorized, fail.StatusCode);
        }

        // Every failure is audited, and the lock itself is audited exactly once, as a system event
        // that carries a hash of the email and never the address.
        var hash = EmailHash(fx.LakeLockout.Email);
        Assert.Equal(10, await AuditCountAsync("auth.login_failed", hash));
        Assert.Equal(1, await AuthAuditQueries.StaffLockedCountAsync(fx, fx.LakeLockout.Id));

        // Correct password, but the account is locked: same response as an unknown account.
        var (locked, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeLockout.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal(referenceBody, await locked.Content.ReadAsStringAsync());
        Assert.Null(cookie);

        await using var db = await fx.OpenPrivilegedAsync();
        var lockedUntil = await db.ExecuteScalarAsync<DateTime?>(
            "select locked_until from staff_user where id = @id", new { id = fx.LakeLockout.Id });
        Assert.NotNull(lockedUntil);
        Assert.True(lockedUntil > DateTime.UtcNow.AddMinutes(14));

        // The attempt made while locked is audited as a failed login with reason 'locked' and is
        // recorded in login_attempt, but it is not a second lock.
        Assert.Equal(11, await AuditCountAsync("auth.login_failed", hash));
        Assert.Equal(1, await AuthAuditQueries.StaffLockedCountAsync(fx, fx.LakeLockout.Id));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where tenant_id = @t and action = 'auth.login_failed'
              and after->>'email_hash' = @hash and after->>'reason' = 'locked'
            """, new { t = fx.LakeForestId, hash }));
        Assert.Equal(11, await db.ExecuteScalarAsync<long>(
            "select count(*) from login_attempt where tenant_id = @t and email = @email and not succeeded",
            new { t = fx.LakeForestId, email = fx.LakeLockout.Email }));

        // System events only, and no raw address anywhere in the rows.
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where tenant_id = @t and after->>'email_hash' = @hash and actor_type <> 'system'
            """, new { t = fx.LakeForestId, hash }));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and after::text ilike '%' || @email || '%'",
            new { t = fx.LakeForestId, email = fx.LakeLockout.Email }));
    }

    [Fact]
    public async Task Nine_failures_do_not_lock_the_account()
    {
        // This account is used by no other test, and its failure history is cleared at its source:
        // login_attempt is what the lockout window counts.
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("""
                update staff_user set locked_until = null, failed_logins = 0 where id = @id;
                delete from login_attempt where tenant_id = @t and email = @email;
                """, new { id = fx.LakeNine.Id, t = fx.LakeForestId, email = fx.LakeNine.Email });
        }
        var client = fx.ClientFor("lakeforest");
        for (var i = 0; i < 9; i++)
            await StaffLogin.PasswordStepAsync(client, fx.LakeNine.Email, $"wrong {i}");

        var beforeSignIn = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeNine.Id);
        Assert.Equal(9, beforeSignIn.FailedLogins);
        Assert.Null(beforeSignIn.LockedUntil);

        var cookie = await StaffLogin.SignInAsync(client, fx.LakeNine);

        Assert.NotNull(cookie);
        // A verified sign-in clears the count.
        var afterSignIn = await AuthAuditQueries.StaffStateAsync(fx, fx.LakeNine.Id);
        Assert.Equal(0, afterSignIn.FailedLogins);
        Assert.Null(afterSignIn.LockedUntil);
    }

    [Fact]
    public async Task Successful_sign_in_is_audited()
    {
        var client = fx.ClientFor("lakeforest");
        var before = await SucceededCountAsync(fx.LakeViewer.Id);

        // A failed attempt adds no sign-in row.
        await StaffLogin.PasswordStepAsync(client, fx.LakeViewer.Email, "not the password");
        Assert.Equal(before, await SucceededCountAsync(fx.LakeViewer.Id));

        await StaffLogin.SignInAsync(client, fx.LakeViewer);

        // Exactly one more, written as the staff member, not as the system.
        Assert.Equal(before + 1, await SucceededCountAsync(fx.LakeViewer.Id));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where action = 'auth.login_succeeded' and actor_id = @id and tenant_id = @t and actor_type <> 'staff'
            """, new { id = fx.LakeViewer.Id, t = fx.LakeForestId }));
    }

    private async Task<long> SucceededCountAsync(Guid staffId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where action = 'auth.login_succeeded' and actor_id = @id and tenant_id = @t
            """, new { id = staffId, t = fx.LakeForestId });
    }

    private async Task<long> AuditCountAsync(string action, string emailHash)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where tenant_id = @t and action = @action and after->>'email_hash' = @emailHash
            """, new { t = fx.LakeForestId, action, emailHash });
    }
}
