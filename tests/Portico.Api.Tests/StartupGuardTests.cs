// The app must refuse to run on a connection that can bypass RLS.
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
