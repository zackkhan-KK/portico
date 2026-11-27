// The scanner process's own check of its login, on its own connection (it has no other). Kept out of DbRoleGuard.cs, which is the web process's: this file may name the scanner
// connection, that one may not (ArchitectureTests).
using Dapper;
using Npgsql;

namespace Portico.Api.Infrastructure.Db;

/// <summary>
/// The scanner process's own check of its login, on its own connection (it has no other): it IS portico_scanner (current and session user), is a member of nothing privileged,
/// holds no table or sequence privilege, and may execute exactly the definer functions 990 pins for it. The pin table is not readable by this login (it has no table privilege at all), so
/// the expected set is in code; ScannerRoleGuardTests compares it with the pin, so the two cannot drift apart unseen.
/// </summary>
public sealed class ScannerRoleGuard(ScannerDataSource source, ILogger<ScannerRoleGuard> log) : IHostedService
{
    /// <summary>The functions db/migrations/990_role_grants.sql pins for portico_scanner (regprocedure text).</summary>
    public static readonly string[] ExpectedExecute =
    [
        "delete_unconsumed_upload_keys(uuid,text[],interval)",
        "known_storage_keys(uuid,text[])",
        "list_pending_documents(uuid,timestamp with time zone,uuid)",
        "list_tenant_ids()",
        "list_tenants_with_pending()",
        "list_unconsumed_upload_keys(uuid,interval)",
        "set_document_scan_status(uuid,text,text)",
    ];

    public async Task StartAsync(CancellationToken ct)
    {
        await using var conn = await source.Required.OpenConnectionAsync(ct);
        var user = await conn.ExecuteScalarAsync<string>("select current_user");
        var login = await conn.ExecuteScalarAsync<string>("select session_user");
        if (user != "portico_scanner" || login != "portico_scanner")
            throw new InvalidOperationException(
                $"Refusing to start: ConnectionStrings:Scanner must log in as portico_scanner (it is '{login}', running as '{user}'). Only that role may record a scan verdict or run the sweep.");

        var bad = (await conn.QueryAsync<string>($$"""
            select r.rolname from pg_roles r
            where ({{DbRoleGuard.PrivilegedRole}} or r.rolname in ('portico_definer', 'portico_app', 'portico_auth'))
              and (pg_has_role(current_user, r.oid, 'MEMBER') or pg_has_role(session_user, r.oid, 'MEMBER'))
            order by 1
            """)).ToList();
        if (bad.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:Scanner role is SUPERUSER, BYPASSRLS or a member of such a role (one that can create roles or databases or replicate, or a pg_* server role) or of portico_definer, portico_app or portico_auth ({string.Join(", ", bad)}). See migration 011.");

        if (!await conn.ExecuteScalarAsync<bool>("select to_regprocedure('list_tenants_with_pending()') is not null"))
            throw new InvalidOperationException("Refusing to start: migration 011 (list_tenants_with_pending) and 990 are not applied in this database, so the scanner has nothing to call.");

        await DbRoleGuard.AssertNoTablePrivilegesAsync(conn, "portico_scanner");
        await AssertRoleCannotAsync(conn, "portico_scanner");
        await DbRoleGuard.AssertExecuteSetAsync(conn, "Scanner", ExpectedExecute);
        log.LogInformation("Scanner role check passed: connected as {Role}", user);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// What a role that only calls definer functions must not be able to do at all, read through the catalogs for the NAMED role (so the web process can check it without the
    /// credential): create roles, create databases, replicate, CREATE in any schema that is not the system's, or CREATE in this database. Each is a way to turn a scan credential into more.
    /// </summary>
    internal static async Task AssertRoleCannotAsync(NpgsqlConnection conn, string role)
    {
        var attributes = await conn.QuerySingleOrDefaultAsync<(bool CreateRole, bool CreateDb, bool Replication)>(
            "select rolcreaterole, rolcreatedb, rolreplication from pg_roles where rolname = @role", new { role });
        if (attributes.CreateRole) throw new InvalidOperationException($"Refusing to start: {role} can create roles (CREATEROLE). The scanner calls definer functions and nothing else.");
        if (attributes.CreateDb) throw new InvalidOperationException($"Refusing to start: {role} can create databases (CREATEDB). The scanner calls definer functions and nothing else.");
        if (attributes.Replication) throw new InvalidOperationException($"Refusing to start: {role} can replicate (REPLICATION). The scanner calls definer functions and nothing else.");

        var schemas = (await conn.QueryAsync<string>(
            "select n.nspname from pg_namespace n where n.nspname !~ '^pg_' and n.nspname <> 'information_schema' and has_schema_privilege(@role, n.oid, 'CREATE') order by 1", new { role })).ToList();
        if (schemas.Count > 0) throw new InvalidOperationException($"Refusing to start: {role} holds CREATE on a schema ({string.Join(", ", schemas)}). It may create nothing.");
        if (await conn.ExecuteScalarAsync<bool>("select has_database_privilege(@role, current_database(), 'CREATE')", new { role }))
            throw new InvalidOperationException($"Refusing to start: {role} holds CREATE on the database. It may create nothing.");
    }
}
