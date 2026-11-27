// Refuses to start the API on a connection, or a database, that could bypass row-level security.
//
// Tenant isolation lives in Postgres (002_rls.sql). It only holds if the app connects as a role
// without SUPERUSER or BYPASSRLS, directly or through role membership. A misconfigured connection
// string would otherwise disable every policy silently, so this fails the boot instead.
//
// Since migration 008 the same applies to the security-definer functions that sign people in: they
// must be owned by the NOLOGIN portico_definer role (not a superuser), pin their search_path, and not
// be executable by PUBLIC. Whether 008 is applied is decided PER DATABASE, by whether any definer
// function in `public` is owned by portico_definer (a role is cluster-wide, so its mere existence says
// nothing about THIS database). A database without 008 is a refusal to start EVERYWHERE, unless
// Database:AllowMissingDefinerRole=true is set AND the environment is Development or Testing (both, never one).
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Boot/
// TenantOwnershipBootAssertion.cs took the idea of a boot-time assertion that
// stops the host rather than logging a warning. The check itself is new.
using Dapper;
using Npgsql;

namespace Portico.Api.Infrastructure.Db;

public sealed class DbRoleGuard(
    NpgsqlDataSource dataSource, [FromKeyedServices(AuthDataSource.Key)] NpgsqlDataSource authSource,
    ILogger<DbRoleGuard> log, IConfiguration config, IHostEnvironment env) : IHostedService
{
    // The EXACT definer functions each login role may execute are NOT listed here: the single list is the pin that
    // db/migrations/990_role_grants.sql records in role_execute_pin (the same list sessions_010 [E2]/[E3] compare
    // against). Any drift, in either direction, between a role's real EXECUTE and the pin stops the host.

    /// <summary>Tables the request-path role may only read (every write is a definer function, executed by portico_auth).</summary>
    /// <summary>export_job columns the request-path role may not read (migration 012).</summary>
    internal static readonly string[] ExportColumnsHiddenFromApp = ["storage_key", "attempts", "lease_until", "opens"];

    internal static readonly string[] WriteRevokedFromApp = ["app_session", "auth_token", "login_attempt", "claim_token", "business_account", "staff_user", "export_job"];

    public async Task StartAsync(CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);

        var role = await conn.ExecuteScalarAsync<string>("select current_user");
        var privileged = (await conn.QueryAsync<string>("""
            select r.rolname from pg_roles r
            where (r.rolsuper or r.rolbypassrls)
              and pg_has_role(current_user, r.oid, 'MEMBER')
            order by r.rolname
            """)).ToList();

        if (privileged.Count > 0)
        {
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:App role '{role}' is SUPERUSER or BYPASSRLS, " +
                $"or a member of such a role ({string.Join(", ", privileged)}). Row-level security would not apply. " +
                "Connect as portico_app. Migrations run separately over a privileged connection (setup.sh, PG* env).");
        }

        var roleExists = await conn.ExecuteScalarAsync<bool>("select exists (select 1 from pg_roles where rolname = 'portico_definer')");
        if (roleExists)
        {
            // Membership of portico_definer would let this connection SET ROLE into the owner of every
            // security-definer function. Both the role in effect and the role that logged in count: a
            // connection that logs in as a member and then runs as portico_app can SET ROLE back.
            var definerMember = await conn.ExecuteScalarAsync<bool>(
                "select pg_has_role(current_user, 'portico_definer', 'MEMBER') or pg_has_role(session_user, 'portico_definer', 'MEMBER')");
            if (definerMember)
            {
                throw new InvalidOperationException(
                    $"Refusing to start: the ConnectionStrings:App role '{role}' (or the role it logged in as) is a member of " +
                    "portico_definer, the NOLOGIN owner of the security-definer functions. Connect as portico_app, which is not.");
            }
        }

        // Is migration 008 applied in THIS database? By function ownership, not by the cluster-wide role.
        var deployed = await conn.ExecuteScalarAsync<bool>("""
            select exists (select 1 from pg_proc p join pg_namespace n on n.oid = p.pronamespace
                           where n.nspname = 'public' and p.prosecdef and pg_get_userbyid(p.proowner) = 'portico_definer')
            """);
        // Required everywhere. A database without 008 is allowed only with Database:AllowMissingDefinerRole=true AND a
        // Development or Testing environment: the flag alone, or the environment name alone, relaxes nothing.
        var required = !(config.GetValue("Database:AllowMissingDefinerRole", false) && (env.IsDevelopment() || env.IsEnvironment("Testing")));

        if (!deployed)
        {
            if (required)
                throw new InvalidOperationException(
                    "Refusing to start: migration 008 is not applied in this database (no security-definer function is owned by " +
                    "portico_definer), so the sign-in functions still run as whoever owns them, usually a superuser. " +
                    "Apply db/migrations through 008, or set Database:AllowMissingDefinerRole=true in Development or Testing for a throwaway database.");
            log.LogWarning("Migration 008 is not applied in this database; the security-definer functions are not hardened. Allowed in {Environment}.", env.EnvironmentName);
        }
        else
        {
            await AssertDefinerHardenedAsync(conn);

            // Migration 010: the login-only role. Sign-in runs on ConnectionStrings:Auth, so a database without 010 cannot
            // serve a single login. Refused everywhere unless the same explicit Development/Testing opt-in is set.
            var has010 = await conn.ExecuteScalarAsync<bool>(
                "select to_regprocedure('session_create(uuid,text,inet,text,text)') is not null");
            if (!has010)
            {
                if (required)
                    throw new InvalidOperationException(
                        "Refusing to start: migration 010 is not applied in this database (no session_create), so nobody can sign in " +
                        "and the portico_auth role does not exist. Apply db/migrations through 010.");
                log.LogWarning("Migration 010 is not applied; sign-in is unavailable. Allowed in {Environment}.", env.EnvironmentName);
            }
            else
            {
                await using var authConn = await authSource.OpenConnectionAsync(ct);
                // The web process holds NO scanner connection (Program refuses to start with one). The scanner ROLE is still checked from here, by name, through the catalogs:
                // a deploy whose scanner role has drifted (a table privilege, an extra EXECUTE, a membership) is refused by the web process too, not only by the scanner's own.
                await AssertRoleSplitAsync(conn, authConn);
            }
        }

        log.LogInformation("Database role check passed: connected as {Role}", role);
    }

    /// <summary>
    /// The two-login contract of migration 010, checked on the two live connections: the Auth connection IS portico_auth
    /// and has no table privilege, the App connection is NOT portico_auth, each executes exactly its pinned definer
    /// functions, and the request path cannot write the session, token or account tables. The third login, portico_scanner, is
    /// not in this process: its role is checked by name (no table privilege, exactly its pinned EXECUTE, no privileged membership).
    /// </summary>
    private static async Task AssertRoleSplitAsync(NpgsqlConnection app, NpgsqlConnection auth)
    {
        var authUser = await auth.ExecuteScalarAsync<string>("select current_user");
        var authLogin = await auth.ExecuteScalarAsync<string>("select session_user");
        if (authUser != "portico_auth" || authLogin != "portico_auth")
            throw new InvalidOperationException(
                $"Refusing to start: ConnectionStrings:Auth must log in as portico_auth (it is '{authLogin}', running as '{authUser}'). " +
                "Sign-in and claim are the only code that may mint sessions and claim links.");

        var appUser = await app.ExecuteScalarAsync<string>("select current_user");
        if (appUser == "portico_auth")
            throw new InvalidOperationException(
                "Refusing to start: ConnectionStrings:App connects as portico_auth. The request path must use portico_app, " +
                "or it can mint sessions.");

        // The verdict function checks that the SESSION user is a member of portico_scanner, so a login that is a member (the request path's, say) would pass that check.
        // None of the logins may be a member of another's role.
        if (appUser == "portico_scanner")
            throw new InvalidOperationException(
                "Refusing to start: ConnectionStrings:App connects as portico_scanner. The request path must use portico_app, " +
                "or it could record a scan verdict.");

        var connections = new List<(NpgsqlConnection, string)> { (auth, "Auth"), (app, "App") };
        foreach (var (conn, label) in connections)
        {
            // Not just "not a superuser": membership of anything privileged, or of the definer, defeats the split. The App and Auth logins may
            // not be members of portico_scanner either, and the Scanner login may not be a member of either of THEM.
            var bad = (await conn.QueryAsync<string>("""
                select r.rolname from pg_roles r
                where (r.rolsuper or r.rolbypassrls or r.rolname = 'portico_definer'
                       or (@label <> 'Scanner' and r.rolname = 'portico_scanner')
                       or (@label = 'Scanner' and r.rolname in ('portico_app', 'portico_auth')))
                  and (pg_has_role(current_user, r.oid, 'MEMBER') or pg_has_role(session_user, r.oid, 'MEMBER'))
                order by 1
                """, new { label })).ToList();
            if (bad.Count > 0)
                throw new InvalidOperationException(
                    $"Refusing to start: the ConnectionStrings:{label} role is SUPERUSER, BYPASSRLS or a member of such a role or of " +
                    $"portico_definer ({string.Join(", ", bad)}). See migration 010.");
        }

        // portico_auth and portico_scanner reach data only through functions: no table, view, column or SEQUENCE privilege of any kind
        // (a sequence privilege would let it advance or read the audit log's id counter).
        await AssertNoTablePrivilegesAsync(auth, "portico_auth");
        var scannerRoleExists = await app.ExecuteScalarAsync<bool>("select exists (select 1 from pg_roles where rolname = 'portico_scanner')");
        if (scannerRoleExists)
        {
            await AssertNoTablePrivilegesAsync(app, "portico_scanner");
            var scannerBad = (await app.QueryAsync<string>("""
                select r.rolname from pg_roles r
                where (r.rolsuper or r.rolbypassrls or r.rolname in ('portico_definer', 'portico_app', 'portico_auth'))
                  and pg_has_role('portico_scanner', r.oid, 'MEMBER')
                order by 1
                """)).ToList();
            if (scannerBad.Count > 0)
                throw new InvalidOperationException(
                    $"Refusing to start: the portico_scanner role is SUPERUSER, BYPASSRLS or a member of such a role, of portico_definer, portico_app or portico_auth ({string.Join(", ", scannerBad)}). See migration 011.");
        }

        // The request path may not write the tables the sign-in functions own.
        var writable = (await app.QueryAsync<string>("""
            select t from unnest(@tables::text[]) as t
            where has_table_privilege(current_user, 'public.' || t, 'insert, update, delete, truncate')
               or has_any_column_privilege(current_user, 'public.' || t, 'insert, update')
            order by 1
            """, new { tables = WriteRevokedFromApp })).ToList();
        if (writable.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:App role can write {string.Join(", ", writable)}. Those tables are written only by " +
                "definer functions (migrations 010 and 012: sign-in tables by portico_auth, export_job by export_request and the export worker).");

        // The worker-only columns of export_job are never readable on the request path: the API learns a storage key only from
        // export_download_open (which checks the caller and audits the download), and the attempt counter and the lease are the
        // worker's (migration 012).
        foreach (var column in ExportColumnsHiddenFromApp)
            if (await app.ExecuteScalarAsync<bool>("select has_column_privilege(current_user, 'public.export_job', @column, 'select')", new { column }))
                throw new InvalidOperationException(
                    $"Refusing to start: the ConnectionStrings:App role can read export_job.{column}. It may reach a storage key only through export_download_open, and the attempt and lease columns belong to the export worker (migration 012).");

        // business.account_id IS the claim: only claim_business (definer) may write it. The rest of business is column-granted
        // (W3's allow-list), so the table is not in the list above; this one column is checked on its own.
        if (await app.ExecuteScalarAsync<bool>(
                "select has_column_privilege(current_user, 'public.business', 'account_id', 'insert, update')"))
            throw new InvalidOperationException(
                "Refusing to start: the ConnectionStrings:App role can write business.account_id, the claim itself. Only claim_business " +
                "(a definer function executed by portico_auth) may write it (migration 010).");

        // The pin is read over the App connection (portico_auth holds no table privilege, not even this one).
        if (!await app.ExecuteScalarAsync<bool>("select to_regclass('public.role_execute_pin') is not null"))
            throw new InvalidOperationException(
                "Refusing to start: the EXECUTE pin (role_execute_pin) does not exist. Migration 990_role_grants.sql, the last migration, is not applied.");
        var pinned = (await app.QueryAsync<(string Role, string Signature)>("select role_name, signature from role_execute_pin")).ToList();
        // The scanner-only functions (pinned to portico_scanner and to nobody else): the App and Auth connections may not execute ANY of them, named
        // one by one so the message says which (the equality checks below would say it too, as "extra"; this states the rule itself and runs first).
        var scannerOnly = pinned.Where(p => p.Role == "portico_scanner").Select(p => p.Signature)
            .Except(pinned.Where(p => p.Role != "portico_scanner").Select(p => p.Signature)).ToArray();
        foreach (var (conn, label) in new[] { (app, "App"), (auth, "Auth") })
        {
            var reachable = (await conn.QueryAsync<string>(
                "select s from unnest(@sigs::text[]) s where has_function_privilege(current_user, to_regprocedure(s), 'execute') order by 1", new { sigs = scannerOnly })).ToList();
            if (reachable.Count > 0)
                throw new InvalidOperationException(
                    $"Refusing to start: the ConnectionStrings:{label} role can EXECUTE scanner-only functions ({string.Join(", ", reachable)}). " +
                    "Only portico_scanner may record a scan verdict or run the sweep (db/migrations/990_role_grants.sql).");
        }

        await AssertExecuteSetAsync(app, "App", pinned.Where(p => p.Role == "portico_app").Select(p => p.Signature).ToArray());
        await AssertExecuteSetAsync(auth, "Auth", pinned.Where(p => p.Role == "portico_auth").Select(p => p.Signature).ToArray());
        if (!scannerRoleExists) return;
        var scannerPinned = pinned.Where(p => p.Role == "portico_scanner").Select(p => p.Signature).ToArray();
        await AssertExecuteSetAsync(app, "Scanner", scannerPinned, principal: "portico_scanner");
    }

    /// <summary>No table, view, column or sequence privilege of any kind for the named role (read through the catalogs, on any connection).</summary>
    internal static async Task AssertNoTablePrivilegesAsync(NpgsqlConnection conn, string role)
    {
        var withPrivilege = (await conn.QueryAsync<string>("""
            select c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where n.nspname = 'public'
              and case when c.relkind = 'S'
                       then has_sequence_privilege(@role, c.oid, 'usage, select, update')
                       when c.relkind in ('r', 'v', 'm', 'p', 'f')
                       then has_table_privilege(@role, c.oid, 'select, insert, update, delete, truncate, references, trigger')
                            or has_any_column_privilege(@role, c.oid, 'select, insert, update, references')
                       else false end
            order by 1
            """, new { role })).ToList();
        if (withPrivilege.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: {role} holds table or sequence privileges ({string.Join(", ", withPrivilege)}). It must hold none (migrations 010 and 011).");
    }

    /// <summary>The definer functions the principal (the connection's own role unless named) may execute must be EXACTLY the expected set, in both directions.</summary>
    internal static async Task AssertExecuteSetAsync(NpgsqlConnection conn, string label, string[] expected, string? principal = null)
    {
        if (expected.Length == 0)
            throw new InvalidOperationException(
                $"Refusing to start: no EXECUTE pin for the ConnectionStrings:{label} role. Migration 990_role_grants.sql (the last migration) is not applied.");
        var actual = (await conn.QueryAsync<string>("""
            select p.oid::regprocedure::text
            from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where n.nspname = 'public' and p.prosecdef and has_function_privilege(coalesce(@principal, current_user), p.oid, 'execute')
            """, new { principal })).ToHashSet();
        var extra = actual.Except(expected).Order().ToList();
        var missing = expected.Except(actual).Order().ToList();
        if (extra.Count > 0 || missing.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:{label} role's EXECUTE on definer functions is not the pinned set (migration 010). " +
                $"Extra: [{string.Join(", ", extra)}]. Missing: [{string.Join(", ", missing)}]. " +
                "session_create and token_issue are executable by portico_auth only; the scan and sweep functions by portico_scanner only.");
    }

    private static async Task AssertDefinerHardenedAsync(NpgsqlConnection conn)
    {
        // The role itself: no way to log in, nothing that bypasses row-level security.
        var attrs = await conn.QuerySingleOrDefaultAsync<(bool Super, bool BypassRls, bool CanLogin)>(
            "select rolsuper, rolbypassrls, rolcanlogin from pg_roles where rolname = 'portico_definer'");
        if (attrs.Super || attrs.BypassRls || attrs.CanLogin)
            throw new InvalidOperationException(
                "Refusing to start: portico_definer must be NOSUPERUSER, NOBYPASSRLS and NOLOGIN " +
                $"(superuser={attrs.Super}, bypassrls={attrs.BypassRls}, login={attrs.CanLogin}). See migration 008.");

        // Every security-definer function must be owned by that role and carry the pinned search_path.
        // A function left under a superuser, or with a search_path an attacker can shadow, is exactly
        // what 008 removed; a later migration that forgets the rule must stop the host, not ship.
        var drifted = (await conn.QueryAsync<string>("""
            select p.oid::regprocedure::text
            from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where n.nspname = 'public' and p.prosecdef
              and (pg_get_userbyid(p.proowner) <> 'portico_definer'
                   or not coalesce('search_path=pg_catalog, public, pg_temp' = any (p.proconfig), false))
            order by 1
            """)).ToList();
        if (drifted.Count > 0)
            throw new InvalidOperationException(
                "Refusing to start: security-definer functions that are not owned by portico_definer or lack " +
                $"search_path = pg_catalog, public, pg_temp: {string.Join(", ", drifted)}. See migration 008.");

        // And none of them may be executable by PUBLIC: a definer function is a privilege the application
        // role was GRANTED, not one everybody holds (a missing REVOKE leaves PUBLIC with the default EXECUTE).
        var open = (await conn.QueryAsync<string>("""
            select p.oid::regprocedure::text
            from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where n.nspname = 'public' and p.prosecdef and has_function_privilege('public', p.oid, 'execute')
            order by 1
            """)).ToList();
        if (open.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: security-definer functions executable by PUBLIC: {string.Join(", ", open)}. " +
                "Revoke EXECUTE from PUBLIC and grant it to portico_app (see migrations 004-010).");
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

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
        // 013, the export worker (the same process, the same login)
        "export_businesses_page(uuid,uuid,integer,uuid,integer)",
        "export_claim(uuid,integer)",
        "export_complete(uuid,uuid,integer,text,bigint)",
        "export_fail(uuid,uuid,integer,text)",
        // 013, the retention sweep (ExportPurger)
        "export_part_purgeable(uuid,text[])",
        "export_purge_candidates(uuid,integer,uuid)",
        "export_purge_mark(uuid,uuid,boolean)",
        "export_purge_tenants()",
        "export_renew_lease(uuid,uuid,integer,integer)",
        "export_submissions_page(uuid,uuid,integer,uuid,integer)",
        "export_tenants_with_work()",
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

        var bad = (await conn.QueryAsync<string>("""
            select r.rolname from pg_roles r
            where (r.rolsuper or r.rolbypassrls or r.rolname in ('portico_definer', 'portico_app', 'portico_auth'))
              and (pg_has_role(current_user, r.oid, 'MEMBER') or pg_has_role(session_user, r.oid, 'MEMBER'))
            order by 1
            """)).ToList();
        if (bad.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:Scanner role is SUPERUSER, BYPASSRLS or a member of such a role or of portico_definer, portico_app or portico_auth ({string.Join(", ", bad)}). See migration 011.");

        if (!await conn.ExecuteScalarAsync<bool>("select to_regprocedure('list_tenants_with_pending()') is not null"))
            throw new InvalidOperationException("Refusing to start: migration 011 (list_tenants_with_pending) and 990 are not applied in this database, so the scanner has nothing to call.");

        await DbRoleGuard.AssertNoTablePrivilegesAsync(conn, "portico_scanner");
        await DbRoleGuard.AssertExecuteSetAsync(conn, "Scanner", ExpectedExecute);
        log.LogInformation("Scanner role check passed: connected as {Role}", user);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

public static class DataSourceRegistration
{
    public static IServiceCollection AddPorticoDataSource(this IServiceCollection services) =>
        services.AddSingleton(sp =>
        {
            var cs = sp.GetRequiredService<IConfiguration>().GetConnectionString("App");
            if (string.IsNullOrWhiteSpace(cs))
                throw new InvalidOperationException("ConnectionStrings:App is not configured.");
            return new NpgsqlDataSourceBuilder(PoolDefaults.Apply(cs, PoolDefaults.AppMaxPoolSize)).Build();
        });
}
