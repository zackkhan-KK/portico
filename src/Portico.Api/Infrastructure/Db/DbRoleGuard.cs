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
    // The EXACT definer functions each login role may execute (migration 010, pinned there in sessions_010 [E2], [E3]).
    // Any drift, in either direction, stops the host: a function nobody listed here must not be reachable.
    internal static readonly string[] AppExecute =
    [
        "get_active_form(uuid,text)", "issue_upload_intent(uuid,text,bigint,text)", "list_active_forms(uuid)",
        "public_submit(uuid,text,jsonb,jsonb,text[],text,inet)", "record_auth_event(uuid,text,citext,inet,jsonb)",
        "resolve_tenant(text)", "session_revoke(uuid,text)", "session_revoke_all(uuid,text)", "session_validate(uuid,text)",
    ];

    internal static readonly string[] AuthExecute =
    [
        "begin_business_login(uuid,citext)", "begin_staff_login(uuid,citext)", "claim_business(uuid,text)",
        "record_auth_event(uuid,text,citext,inet,jsonb)", "record_business_login_failure(uuid,uuid)",
        "record_login_attempt(uuid,text,citext,boolean,inet)", "record_staff_login_failure(uuid,uuid)",
        "register_business_account(uuid,text,text)", "resolve_business_login(uuid,citext)", "resolve_staff_login(uuid,citext)",
        "session_create(uuid,text,inet,text,text)", "session_validate(uuid,text)", "token_consume(uuid,text,text,boolean)",
        "token_issue(uuid,text,text,uuid,citext)",
    ];

    /// <summary>Tables the request-path role may only read (every write is a definer function, executed by portico_auth).</summary>
    internal static readonly string[] WriteRevokedFromApp = ["app_session", "auth_token", "login_attempt", "claim_token", "business_account", "staff_user"];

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
                await AssertRoleSplitAsync(conn, authConn);
            }
        }

        log.LogInformation("Database role check passed: connected as {Role}", role);
    }

    /// <summary>
    /// The two-login contract of migration 010, checked on the two live connections: the Auth connection IS portico_auth
    /// and has no table privilege, the App connection is NOT portico_auth, each executes exactly its pinned definer
    /// functions, and the request path cannot write the session, token or account tables.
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

        foreach (var (conn, label) in new[] { (auth, "Auth"), (app, "App") })
        {
            // Not just "not a superuser": membership of anything privileged, or of the definer, defeats the split.
            var bad = (await conn.QueryAsync<string>("""
                select r.rolname from pg_roles r
                where (r.rolsuper or r.rolbypassrls or r.rolname = 'portico_definer')
                  and (pg_has_role(current_user, r.oid, 'MEMBER') or pg_has_role(session_user, r.oid, 'MEMBER'))
                order by 1
                """)).ToList();
            if (bad.Count > 0)
                throw new InvalidOperationException(
                    $"Refusing to start: the ConnectionStrings:{label} role is SUPERUSER, BYPASSRLS or a member of such a role or of " +
                    $"portico_definer ({string.Join(", ", bad)}). See migration 010.");
        }

        // portico_auth reaches data only through functions: no table, view or column privilege of any kind.
        var withPrivilege = (await auth.QueryAsync<string>("""
            select c.relname from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where n.nspname = 'public' and c.relkind in ('r', 'v', 'm', 'p', 'f')
              and (has_table_privilege(current_user, c.oid, 'select, insert, update, delete, truncate, references, trigger')
                   or has_any_column_privilege(current_user, c.oid, 'select, insert, update, references'))
            order by 1
            """)).ToList();
        if (withPrivilege.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: portico_auth holds table privileges ({string.Join(", ", withPrivilege)}). It must hold none (migration 010).");

        // The request path may not write the tables the sign-in functions own.
        var writable = (await app.QueryAsync<string>("""
            select t from unnest(@tables::text[]) as t
            where has_table_privilege(current_user, 'public.' || t, 'insert, update, delete')
               or has_any_column_privilege(current_user, 'public.' || t, 'insert, update')
            order by 1
            """, new { tables = WriteRevokedFromApp })).ToList();
        if (writable.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:App role can write {string.Join(", ", writable)}. Those tables are written only by " +
                "definer functions executed by portico_auth (migration 010).");

        await AssertExecuteSetAsync(app, "App", AppExecute);
        await AssertExecuteSetAsync(auth, "Auth", AuthExecute);
    }

    private static async Task AssertExecuteSetAsync(NpgsqlConnection conn, string label, string[] expected)
    {
        var actual = (await conn.QueryAsync<string>("""
            select p.oid::regprocedure::text
            from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where n.nspname = 'public' and p.prosecdef and has_function_privilege(current_user, p.oid, 'execute')
            """)).ToHashSet();
        var extra = actual.Except(expected).Order().ToList();
        var missing = expected.Except(actual).Order().ToList();
        if (extra.Count > 0 || missing.Count > 0)
            throw new InvalidOperationException(
                $"Refusing to start: the ConnectionStrings:{label} role's EXECUTE on definer functions is not the pinned set (migration 010). " +
                $"Extra: [{string.Join(", ", extra)}]. Missing: [{string.Join(", ", missing)}]. " +
                "session_create and token_issue are executable by portico_auth only.");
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

public static class DataSourceRegistration
{
    public static IServiceCollection AddPorticoDataSource(this IServiceCollection services) =>
        services.AddSingleton(sp =>
        {
            var cs = sp.GetRequiredService<IConfiguration>().GetConnectionString("App");
            if (string.IsNullOrWhiteSpace(cs))
                throw new InvalidOperationException("ConnectionStrings:App is not configured.");
            return new NpgsqlDataSourceBuilder(cs).Build();
        });
}
