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

        // The same answer, byte for byte and header for header, as a plain wrong code, so someone who
        // holds the password cannot tell "locked" from "wrong code" (or from a lock-wait timeout).
        // The reference is taken on a DIFFERENT account's pending cookie so it cannot touch this one.
        var (otherStep1, otherPending) = await StaffLogin.PasswordStepAsync(client, fx.LakeWrongCode.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, otherStep1.StatusCode);
        var wrong = StaffLogin.CurrentCode(fx.LakeWrongCode) == "000000" ? "111111" : "000000";
        var reference = await StaffLogin.VerifyStepAsync(client, otherPending!, wrong);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal(await reference.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        AssertNoCookieHeaders(response);          // the pending cookie is neither cleared nor reissued
        AssertNoCookieHeaders(reference);
        Assert.Equal(1, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", fx.LakeLockedVerify.Email, "locked"));
    }

    [Fact]
    public async Task Mfa_verify_for_a_suspended_account_is_the_same_invalid_code_and_is_audited_as_suspended()
    {
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeSuspendedVerify.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update staff_user set status = 'suspended' where id = @id", new { id = fx.LakeSuspendedVerify.Id });

        var response = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(fx.LakeSuspendedVerify));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(response));
        AssertNoCookieHeaders(response);
        Assert.Equal(1, await AuthAuditQueries.CountAsync(fx, "auth.mfa_failed", fx.LakeSuspendedVerify.Email, "suspended"));
    }

    /// <summary>
    /// The RAW response, not StaffLogin.CookieHeader: that helper drops Set-Cookie values ending in '=',
    /// which is exactly how a CLEARED cookie looks, so it cannot tell "kept" from "cleared".
    /// </summary>
    internal static void AssertNoCookieHeaders(HttpResponseMessage response)
    {
        Assert.False(response.Headers.Contains("Set-Cookie"),
            "the response set or cleared a cookie: " + string.Join(" | ", response.Headers.TryGetValues("Set-Cookie", out var v) ? v : []));
    }
}
