// The rejections that are neither a wrong password nor a wrong code: each returns what the
// contract says and leaves an audit row that names the reason.
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffAuthRejectionTests(PorticoFixture fx)
{
    [Fact]
    public async Task A_suspended_account_gets_the_unknown_account_response_and_is_audited_as_suspended()
    {
        var client = fx.ClientFor("lakeforest");
        var (unknown, _) = await StaffLogin.PasswordStepAsync(client, "nobody-suspended@lakeforest.test", PorticoFixture.StaffPassword);

        var (suspended, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeSuspended.Email, PorticoFixture.StaffPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, suspended.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await suspended.Content.ReadAsStringAsync());
        Assert.Null(cookie);
        Assert.Equal(1, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeSuspended.Email, "suspended"));
    }

    [Fact]
    public async Task An_account_without_mfa_enrolled_gets_403_and_is_audited()
    {
        var client = fx.ClientFor("lakeforest");

        var (response, cookie) = await StaffLogin.PasswordStepAsync(client, fx.LakeNoMfa.Email, PorticoFixture.StaffPassword);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("mfa_enrollment_required", await StaffBusinessesTests.ErrorCode(response));
        Assert.Null(cookie);
        Assert.Equal(1, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", fx.LakeNoMfa.Email, "mfa_not_enrolled"));
    }

    [Fact]
    public async Task Mfa_verify_for_a_locked_account_is_rejected_and_audited_as_locked()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeLockedVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);

        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("update staff_user set locked_until = now() + interval '15 minutes' where id = @id",
                new { id = fx.LakeLockedVerify.Id });
        }

        var response = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeLockedVerify));

        // The same answer as having no pending credential at all, and no session.
        var none = await client.PostAsJsonAsync(StaffLogin.VerifyPath, new { code = "000000" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(await none.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        Assert.Null(StaffLogin.CookieHeader(response));
        Assert.Equal(1, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", fx.LakeLockedVerify.Email, "locked"));
    }
}
