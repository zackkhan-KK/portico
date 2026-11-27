// The app must refuse to run on a connection, or a database, that can bypass RLS or that left the
// security-definer functions unhardened.
//
// NOT YET RUN (the cases that need the Testcontainers PostgreSQL): written while Docker was down.
//
// Cleanup note: the throwaway roles are neutralised in a finally block (membership revoked, login
// removed) rather than dropped: the whole cluster is a disposable container, and the permission layer
// refused a test that issues DROP ROLE. Each role has a unique name, so a leftover cannot collide.
using Dapper;
using Npgsql;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StartupGuardTests(PorticoFixture fx)
{
    [Fact]
    public void App_refuses_to_start_when_connected_as_a_superuser()
    {
        using var factory = new PorticoApiFactory(fx.PrivilegedConnectionString);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("BYPASSRLS", Flatten(ex));
    }

    [Fact]
    public async Task App_refuses_to_start_when_connected_as_a_member_of_the_definer_role()
    {
        // Not a superuser and not BYPASSRLS, so the first guard let it through. But membership of
        // portico_definer lets a session SET ROLE into the role that owns every definer function.
        var role = $"guard_member_{Guid.NewGuid():N}";
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync($"create role {role} login password 'guard_pw'");
        try
        {
            await db.ExecuteAsync($"grant portico_definer to {role}");
            var asMember = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Username = role, Password = "guard_pw" }.ConnectionString;
            using var factory = new PorticoApiFactory(asMember);

            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

            Assert.Contains("member of", Flatten(ex));
            Assert.Contains("portico_definer", Flatten(ex));
        }
        finally
        {
            await db.ExecuteAsync($"revoke portico_definer from {role}");
            await db.ExecuteAsync($"alter role {role} nologin");
        }
    }

    [Fact]
    public async Task App_refuses_to_start_when_the_login_role_is_a_definer_member_even_if_it_runs_as_portico_app()
    {
        // current_user is portico_app (the connection sets role), which is NOT a member of the definer role;
        // but session_user, the role that logged in, is, and can SET ROLE back.
        var role = $"guard_session_{Guid.NewGuid():N}";
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync($"create role {role} login password 'guard_pw'");
        try
        {
            await db.ExecuteAsync($"grant portico_definer to {role}");
            await db.ExecuteAsync($"grant portico_app to {role}");
            var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString)
            {
                Username = role, Password = "guard_pw", Options = "-c role=portico_app",
            }.ConnectionString;
            using var factory = new PorticoApiFactory(cs);

            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

            Assert.Contains("member of", Flatten(ex));
            Assert.Contains("portico_definer", Flatten(ex));
        }
        finally
        {
            await db.ExecuteAsync($"revoke portico_definer from {role}");
            await db.ExecuteAsync($"revoke portico_app from {role}");
            await db.ExecuteAsync($"alter role {role} nologin");
        }
    }

    [Theory]
    [InlineData("alter function begin_staff_login(uuid, citext) owner to postgres", "alter function begin_staff_login(uuid, citext) owner to portico_definer", "begin_staff_login")]
    [InlineData("alter function resolve_tenant(text) set search_path = public", "alter function resolve_tenant(text) set search_path = pg_catalog, public, pg_temp", "resolve_tenant")]
    [InlineData("alter function session_validate(uuid, text) owner to postgres", "alter function session_validate(uuid, text) owner to portico_definer", "session_validate")]
    [InlineData("grant execute on function resolve_tenant(text) to public", "revoke all on function resolve_tenant(text) from public; grant execute on function resolve_tenant(text) to portico_app", "executable by PUBLIC")]
    [InlineData("alter role portico_definer login", "alter role portico_definer nologin", "NOLOGIN")]
    [InlineData("alter role portico_definer bypassrls", "alter role portico_definer nobypassrls", "NOBYPASSRLS")]
    [InlineData("alter role portico_definer superuser", "alter role portico_definer nosuperuser", "NOSUPERUSER")]
    public async Task App_refuses_to_start_when_the_definer_setup_is_not_what_migration_008_left(
        string breakIt, string repair, string expectedInMessage)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync(breakIt);
        try
        {
            using var factory = new PorticoApiFactory(fx.AppConnectionString);
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains(expectedInMessage, Flatten(ex));
        }
        finally
        {
            await db.ExecuteAsync(repair);
        }

        // Repaired: it boots again.
        using var healthy = new PorticoApiFactory(fx.AppConnectionString);
        using var client = healthy.CreateClient();
    }

    // The two-login contract of migration 010. Each break is the SMALLEST drift that defeats the split; the guard
    // must name it, and the host must boot again once it is repaired.
    [Theory]
    [InlineData("grant execute on function session_create(uuid, text, inet, text, text) to portico_app",
                "revoke execute on function session_create(uuid, text, inet, text, text) from portico_app", "session_create")]
    [InlineData("grant execute on function token_issue(uuid, text, text, uuid, citext) to portico_app",
                "revoke execute on function token_issue(uuid, text, text, uuid, citext) from portico_app", "token_issue")]
    [InlineData("grant execute on function register_business_account(uuid, text, text) to portico_app",
                "revoke execute on function register_business_account(uuid, text, text) from portico_app", "register_business_account")]
    [InlineData("grant execute on function resolve_session(uuid, text) to portico_app",
                "revoke execute on function resolve_session(uuid, text) from portico_app", "resolve_session")]
    [InlineData("revoke execute on function session_validate(uuid, text) from portico_auth",
                "grant execute on function session_validate(uuid, text) to portico_auth", "session_validate")]
    [InlineData("grant execute on function session_revoke(uuid, text) to portico_auth",
                "revoke execute on function session_revoke(uuid, text) from portico_auth", "session_revoke")]
    [InlineData("grant select on app_session to portico_auth", "revoke select on app_session from portico_auth", "app_session")]
    [InlineData("grant update (revoked_at) on app_session to portico_auth", "revoke update (revoked_at) on app_session from portico_auth", "app_session")]
    [InlineData("grant insert on claim_token to portico_app", "revoke insert on claim_token from portico_app", "claim_token")]
    [InlineData("grant insert on app_session to portico_app", "revoke insert on app_session from portico_app", "app_session")]
    [InlineData("grant update on business_account to portico_app", "revoke update on business_account from portico_app", "business_account")]
    [InlineData("grant usage on sequence audit_event_id_seq to portico_auth", "revoke usage on sequence audit_event_id_seq from portico_auth", "audit_event_id_seq")]
    [InlineData("grant update on sequence audit_event_id_seq to portico_auth", "revoke update on sequence audit_event_id_seq from portico_auth", "audit_event_id_seq")]
    [InlineData("grant update (account_id) on business to portico_app", "revoke update (account_id) on business from portico_app", "business.account_id")]
    [InlineData("grant insert (account_id) on business to portico_app", "revoke insert (account_id) on business from portico_app", "business.account_id")]
    [InlineData("grant truncate on staff_user to portico_app", "revoke truncate on staff_user from portico_app", "staff_user")]
    [InlineData("grant truncate on app_session to portico_app", "revoke truncate on app_session from portico_app", "app_session")]
    [InlineData("grant update on staff_user to portico_app", "revoke update on staff_user from portico_app", "staff_user")]
    [InlineData("grant insert on staff_user to portico_app", "revoke insert on staff_user from portico_app", "staff_user")]
    [InlineData("grant insert on export_job to portico_app", "revoke insert on export_job from portico_app", "export_job")]
    [InlineData("grant update on export_job to portico_app", "revoke update on export_job from portico_app", "export_job")]
    [InlineData("grant delete on export_job to portico_app", "revoke delete on export_job from portico_app", "export_job")]
    [InlineData("grant select (storage_key) on export_job to portico_app", "revoke select (storage_key) on export_job from portico_app", "storage_key")]
    [InlineData("grant select (attempts) on export_job to portico_app", "revoke select (attempts) on export_job from portico_app", "attempts")]
    [InlineData("grant select (lease_until) on export_job to portico_app", "revoke select (lease_until) on export_job from portico_app", "lease_until")]
    [InlineData("grant select (opens) on export_job to portico_app", "revoke select (opens) on export_job from portico_app", "opens")]
    [InlineData("grant update on export_job to public", "revoke update on export_job from public", "export_job")]
    [InlineData("grant insert on export_job to public", "revoke insert on export_job from public", "export_job")]
    [InlineData("grant update (status) on export_job to portico_app", "revoke update (status) on export_job from portico_app", "export_job")]
    [InlineData("alter role portico_auth bypassrls", "alter role portico_auth nobypassrls", "BYPASSRLS")]
    [InlineData("grant portico_definer to portico_auth", "revoke portico_definer from portico_auth", "portico_definer")]
    public async Task App_refuses_to_start_when_the_two_login_split_of_migration_010_has_drifted(
        string breakIt, string repair, string expectedInMessage)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync(breakIt);
        try
        {
            using var factory = new PorticoApiFactory(fx.AppConnectionString);
            var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains(expectedInMessage, Flatten(ex));
        }
        finally
        {
            await db.ExecuteAsync(repair);
        }

        using var healthy = new PorticoApiFactory(fx.AppConnectionString);
        using var client = healthy.CreateClient();
    }

    [Fact]
    public void App_refuses_to_start_when_the_request_path_connects_as_portico_auth()
    {
        using var factory = new PorticoApiFactory(fx.AuthConnectionString);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:App connects as portico_auth", Flatten(ex));
    }

    [Fact]
    public void App_refuses_to_start_when_the_sign_in_connection_is_not_portico_auth()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString,
            new Dictionary<string, string> { ["ConnectionStrings:Auth"] = fx.AppConnectionString });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:Auth must log in as portico_auth", Flatten(ex));
    }

    [Fact]
    public void App_refuses_to_start_without_a_sign_in_connection_string()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["ConnectionStrings:Auth"] = "" });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:Auth", Flatten(ex));
    }

    [Fact]
    public async Task A_database_without_migration_008_is_refused_when_the_definer_role_is_required_and_allowed_when_it_is_not()
    {
        // portico_definer exists in this cluster (the fixture applied 008 to portico_it), but THIS database never
        // got 008: no definer function is owned by it. Presence of the cluster-wide role must not satisfy the guard.
        var name = $"guard_no008_{Guid.NewGuid():N}";
        await using (var admin = await fx.OpenPrivilegedAsync())
            await admin.ExecuteAsync($"create database {name}");
        var own = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Database = name };
        await using (var db = new NpgsqlConnection(own.ConnectionString))
        {
            await db.OpenAsync();
            foreach (var file in Directory.GetFiles(Path.Combine(RepoRoot(), "db", "migrations"), "*.sql").Order()
                         .Where(f => string.CompareOrdinal(Path.GetFileName(f)[..3], "008") < 0))
                await db.ExecuteAsync(await File.ReadAllTextAsync(file));
        }
        var appCs = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { Database = name }.ConnectionString;

        // Required by default, even in the Testing environment: the environment name alone relaxes nothing.
        using (var required = new PorticoApiFactory(appCs))
        {
            var ex = Assert.ThrowsAny<Exception>(() => required.CreateClient());
            Assert.Contains("migration 008 is not applied", Flatten(ex));
        }
        // The relaxation is an explicit opt-in flag (and only honoured in Development and Testing).
        using (var optedOut = new PorticoApiFactory(appCs, new Dictionary<string, string> { ["Database:AllowMissingDefinerRole"] = "true" }))
        using (optedOut.CreateClient()) { }
        // The flag set to false is the default, not an override.
        using (var flagOff = new PorticoApiFactory(appCs, new Dictionary<string, string> { ["Database:AllowMissingDefinerRole"] = "false" }))
            Assert.ThrowsAny<Exception>(() => flagOff.CreateClient());
    }

    [Fact]
    public void App_refuses_to_start_without_an_app_connection_string()
    {
        using var factory = new PorticoApiFactory("");

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:App", Flatten(ex));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) parts.Add(e.Message);
        return string.Join(" | ", parts);
    }
}
