// The app must refuse to run on a connection that can bypass RLS.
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
        // Not a superuser and not BYPASSRLS, so the old guard let it through. But membership of
        // portico_definer lets a session SET ROLE into the role that owns every definer function.
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("create role guard_definer_member login password 'guard_pw'");
            await db.ExecuteAsync("grant portico_definer to guard_definer_member");
        }
        var asMember = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString)
        {
            Username = "guard_definer_member",
            Password = "guard_pw",
        }.ConnectionString;
        using var factory = new PorticoApiFactory(asMember);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("portico_definer", Flatten(ex));
    }

    [Fact]
    public async Task App_refuses_to_start_when_the_login_role_is_a_definer_member_even_if_it_runs_as_portico_app()
    {
        // current_user is portico_app (the connection sets role), which is NOT a member of the
        // definer role; but session_user, the role that logged in, is, and can SET ROLE back.
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("create role guard_session_member login password 'guard_pw'");
            await db.ExecuteAsync("grant portico_definer to guard_session_member");
            await db.ExecuteAsync("grant portico_app to guard_session_member");
        }
        var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString)
        {
            Username = "guard_session_member",
            Password = "guard_pw",
            Options = "-c role=portico_app",
        }.ConnectionString;
        using var factory = new PorticoApiFactory(cs);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("portico_definer", Flatten(ex));
    }

    [Theory]
    [InlineData("alter function begin_staff_login(uuid, citext) owner to postgres", "alter function begin_staff_login(uuid, citext) owner to portico_definer", "begin_staff_login")]
    [InlineData("alter function resolve_tenant(text) set search_path = public", "alter function resolve_tenant(text) set search_path = pg_catalog, public, pg_temp", "resolve_tenant")]
    public async Task App_refuses_to_start_when_a_definer_function_is_not_owned_by_the_definer_role_or_has_lost_its_search_path(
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

    [Fact]
    public void App_refuses_to_start_without_an_app_connection_string()
    {
        using var factory = new PorticoApiFactory("");

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:App", Flatten(ex));
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException) parts.Add(e.Message);
        return string.Join(" | ", parts);
    }
}
