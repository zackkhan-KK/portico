// A TOTP code is one-time (RFC 6238 section 5.2: the verifier MUST NOT accept a second attempt of the same OTP).
// TotpService accepts the current 30 s step and one either side, so without memory a code that has already
// minted a staff session can mint another for up to 90 s. The memory is staff_user.mfa_last_used_step (008):
// the highest step ever accepted for the account. A step at or below it is refused.
//
// The row is read FOR UPDATE and written in the same transaction, so two requests presenting the same code
// cannot both read "unused": the second waits for the first to commit, then sees its step and is refused.
// begin_staff_login's advisory lock already serialises verifies for one email; this lock is on the row itself,
// so the rule holds for any caller of this method and does not rest on that other lock staying where it is.
//
// Must run as the verified staff actor (staff_user is staff-only under RLS) and inside the request transaction;
// when it returns false nothing was written.
using Dapper;
using Npgsql;

namespace Portico.Api.Infrastructure.Auth;

public static class MfaStepGuard
{
    /// <summary>True and records <paramref name="step"/> when it is above the stored step; false (nothing written) when it is at or below it, or the account is not in this tenant.</summary>
    public static async Task<bool> TryConsumeAsync(
        NpgsqlTransaction tx, Guid tenantId, Guid staffId, long step, CancellationToken ct = default)
    {
        var connection = tx.Connection ?? throw new InvalidOperationException("The transaction has no connection.");

        var rows = (await connection.QueryAsync<long?>(new CommandDefinition("""
            select mfa_last_used_step
            from staff_user
            where id = @staffId and tenant_id = @tenantId for update
            """, new { staffId, tenantId }, tx, cancellationToken: ct))).ToList();

        if (rows.Count == 0) return false;                       // no such account in this tenant
        var last = rows[0];
        if (last is not null && step <= last) return false;      // spent: this step or an earlier one was already accepted

        await connection.ExecuteAsync(new CommandDefinition("""
            update staff_user set mfa_last_used_step = @step where id = @staffId and tenant_id = @tenantId
            """, new { step, staffId, tenantId }, tx, cancellationToken: ct));
        return true;
    }
}
