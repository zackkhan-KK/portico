// Reads of the pre-authentication audit trail, by the hash 006 stores in place of the email.
using System.Security.Cryptography;
using System.Text;
using Dapper;

namespace Portico.Api.Tests.Infrastructure;

public static class AuthAuditQueries
{
    /// <summary>What record_auth_event (006) stores in place of the address: sha256 of the lowercased email.</summary>
    public static string EmailHash(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.ToLowerInvariant()))).ToLowerInvariant();

    /// <summary>Rows for this account in Lake Forest with this action, optionally with this reason.</summary>
    public static async Task<long> CountAsync(PorticoFixture fx, string action, string email, string? reason = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("""
            select count(*) from audit_event
            where tenant_id = @t and action = @action and after->>'email_hash' = @hash
              and (@reason::text is null or after->>'reason' = @reason)
            """, new { t = fx.LakeForestId, action, hash = EmailHash(email), reason });
    }

    /// <summary>
    /// auth.locked rows for this staff member. Since migration 010 record_staff_login_failure writes them itself, keyed by
    /// the account (entity_type 'staff_user', entity_id), not by an email hash.
    /// </summary>
    public static async Task<long> StaffLockedCountAsync(PorticoFixture fx, Guid staffId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'auth.locked' and entity_type = 'staff_user' and entity_id = @id",
            new { t = fx.LakeForestId, id = staffId });
    }

    public static async Task<(int FailedLogins, DateTime? LockedUntil)> StaffStateAsync(PorticoFixture fx, Guid staffId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.QuerySingleAsync<(int, DateTime?)>(
            "select failed_logins, locked_until from staff_user where id = @id", new { id = staffId });
    }
}
