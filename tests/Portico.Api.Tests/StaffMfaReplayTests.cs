// W8 cycle 1, flow F3 (staff review with mandatory MFA), control: authorization enforcement.
//
// A TOTP code must be one-time. TotpService.Verify accepts any code in the current step +/-1 and
// keeps no used-step state; staff_user.mfa_last_used_step (008) exists but nothing reads or writes
// it; the pending-MFA credential is a stateless cookie that is only dropped client-side. So a code
// that has already minted a staff session can mint another.
//
// Timing: ComputeCode(now) stays valid for the current step and one step either side, so a code
// computed here is accepted by the server for at least 30 s whatever the clock does. Every call
// below runs within milliseconds, so these tests fail for the replay, not for a clock tick.
// Each test uses its own seeded account so it spends its own step and no lockout counter is shared.
//
// Fix (not made here): on a successful verify, compare the matched step to mfa_last_used_step and
// reject <=, otherwise store it, atomically in the same UPDATE.
using System.Net;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffMfaReplayTests(PorticoFixture fx)
{
    [Fact]
    public async Task Same_pending_cookie_and_same_code_cannot_be_verified_twice()
    {
        var staff = fx.LakeMfaReplaySameCookie;
        var client = fx.ClientFor("lakeforest");
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);
        var code = StaffLogin.CurrentCode(staff);

        var first = await StaffLogin.VerifyStepAsync(client, pending!, code);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);   // setup: the code is good once
        Assert.NotNull(StaffLogin.CookieHeader(first));

        // Replay: the pending cookie a client "removes" is still a valid credential on the wire.
        var replay = await StaffLogin.VerifyStepAsync(client, pending!, code);

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(replay));
        Assert.Null(StaffLogin.CookieHeader(replay));
    }

    [Fact]
    public async Task Fresh_password_step_followed_by_an_already_used_code_is_rejected()
    {
        var staff = fx.LakeMfaReplayFreshLogin;
        var client = fx.ClientFor("lakeforest");
        var code = StaffLogin.CurrentCode(staff);

        var (s1, pending1) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, s1.StatusCode);
        var first = await StaffLogin.VerifyStepAsync(client, pending1!, code);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);   // setup: the code is good once

        // An observer of the spent code (shoulder-surf, proxy log) who also has the password.
        var (s2, pending2) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, s2.StatusCode);
        Assert.NotNull(pending2);
        var replay = await StaffLogin.VerifyStepAsync(client, pending2!, code);

        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal("invalid_code", await StaffBusinessesTests.ErrorCode(replay));
        Assert.Null(StaffLogin.CookieHeader(replay));
    }
}
