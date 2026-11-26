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
