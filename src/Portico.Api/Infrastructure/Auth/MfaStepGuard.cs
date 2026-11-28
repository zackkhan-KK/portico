// A TOTP code is one-time (RFC 6238 section 5.2: the verifier MUST NOT accept a second attempt of the same OTP).
// TotpService accepts the current 30 s step and one either side, so without memory a code that has already
// minted a staff session can mint another for up to 90 s. The memory is staff_user.mfa_last_used_step (008):
// the highest step ever accepted for the account. A step at or below it is refused.
//
// The application never touches staff_user for this. Sign-in runs on portico_auth, which holds no table privilege (010),
// so the whole rule lives in ONE security-definer function, consume_staff_mfa_step (015), which takes the staff row's lock
// (SELECT ... FOR UPDATE), refuses a step at or below the stored one, and otherwise stores it, in the request transaction.
// Two requests presenting one code at the same moment cannot both read "unused": the second waits for the first to commit,
// then sees its step and is refused. This class only calls the function.
//
// Runs on the sign-in connection (AuthDb), inside the request transaction, with the session tenant set. When it returns
// false nothing was written. A tenant that is not the session's raises 42501; a non-positive step raises 22023.
using Dapper;
using Npgsql;

namespace Portico.Api.Infrastructure.Auth;

public static class MfaStepGuard
{
    /// <summary>True and records <paramref name="step"/> when it is above the stored step; false (nothing written) when it is at or below it, or the account is not in this tenant.</summary>
    public static Task<bool> TryConsumeAsync(
        NpgsqlTransaction tx, Guid tenantId, Guid staffId, long step, CancellationToken ct = default)
    {
        var connection = tx.Connection ?? throw new InvalidOperationException("The transaction has no connection.");
        return connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "select consume_staff_mfa_step(@tenantId, @staffId, @step)",
            new { tenantId, staffId, step }, tx, cancellationToken: ct));
    }
}
