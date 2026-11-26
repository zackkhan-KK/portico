// Staff sign-in through HTTP: enumeration resistance, lockout, mandatory TOTP,
// and tenant binding of the credentials.
using System.Net;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthTests(PorticoFixture fx)
{
    [Fact]
    public async Task Unknown_email_and_wrong_password_get_identical_responses()
    {
        var client = fx.ClientFor("lakeforest");

        var (unknown, unknownCookie) = await StaffLogin.PasswordStepAsync(client, "nobody@lakeforest.test", "whatever password");
        var (wrong, wrongCookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeReviewer.Email, "wrong password entirely");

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
        var client = fx.ClientFor("lakeforest");
        var (reference, _) = await StaffLogin.PasswordStepAsync(client, "nobody@lakeforest.test", "x");
        var referenceBody = await reference.Content.ReadAsStringAsync();

        for (var i = 0; i < 10; i++)
        {
            var (fail, _) = await StaffLogin.PasswordStepAsync(client, fx.LakeLockout.Email, $"wrong {i}");
            Assert.Equal(HttpStatusCode.Unauthorized, fail.StatusCode);
        }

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
    }

    [Fact]
    public async Task Nine_failures_do_not_lock_the_account()
    {
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("""
                update staff_user set locked_until = null, failed_logins = 0 where id = @id;
                delete from audit_event where entity_id = @id and action like 'auth.staff.%';
                """, new { id = fx.LakeReviewer.Id });
        }
        var client = fx.ClientFor("lakeforest");
        for (var i = 0; i < 9; i++)
            await StaffLogin.PasswordStepAsync(client, fx.LakeReviewer.Email, $"wrong {i}");

        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.NotNull(cookie);
    }

    [Fact]
    public async Task Successful_sign_in_is_audited()
    {
        var client = fx.ClientFor("lakeforest");
        await StaffLogin.SignInAsync(client, fx.LakeViewer);

        await using var db = await fx.OpenPrivilegedAsync();
        var count = await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where action = 'auth.staff.signed_in' and actor_id = @id and tenant_id = @t
            """, new { id = fx.LakeViewer.Id, t = fx.LakeForestId });
        Assert.True(count >= 1);
    }
}
