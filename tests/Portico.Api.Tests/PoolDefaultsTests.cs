// Each connection pool is bounded unless the operator says otherwise: an unbounded pool (Npgsql's default is 100) lets a
// burst ask the server for more slots than it has, and sign-in dies with 53300 (see SignInConnectionUseTests).
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Infrastructure.Db;
using Xunit;

namespace Portico.Api.Tests;

public sealed class PoolDefaultsTests
{
    private static int MaxPool(string cs) => new NpgsqlConnectionStringBuilder(cs).MaxPoolSize;

    [Fact]
    public void A_connection_string_without_a_pool_bound_gets_the_default()
    {
        Assert.Equal(40, MaxPool(PoolDefaults.Apply("Host=db;Database=portico;Username=portico_app", PoolDefaults.AppMaxPoolSize)));
        Assert.Equal(20, MaxPool(PoolDefaults.Apply("Host=db;Database=portico;Username=portico_auth", PoolDefaults.AuthMaxPoolSize)));
    }

    [Theory]
    [InlineData("Maximum Pool Size=7")]
    [InlineData("MaxPoolSize=7")]
    [InlineData("maximum pool size=7")]
    public void An_operator_set_bound_is_never_overridden(string keyword)
    {
        Assert.Equal(7, MaxPool(PoolDefaults.Apply($"Host=db;Database=portico;Username=portico_app;{keyword}", PoolDefaults.AppMaxPoolSize)));
    }

    [Fact]
    public void The_two_default_pools_together_are_at_most_sixty_so_ONE_instance_fits_a_default_server()
    {
        // max_connections is 100 by default (3 reserved for superusers). 40 + 20 = 60 leaves room for operators, migrations and the
        // worker. It does NOT leave room for a second instance: two instances need smaller pools in the connection strings
        // (PILOT-READINESS gap 9). The throttle is also per instance, so one instance is the deployment requirement for now.
        Assert.True(PoolDefaults.AppMaxPoolSize + PoolDefaults.AuthMaxPoolSize <= 60);
    }

    [Fact]
    public async Task The_hosts_data_sources_are_built_with_the_default_bounds()
    {
        // Through the real registration, not the helper: a host given plain connection strings ends up with bounded pools.
        // (Start-up checks are off for this one; it only inspects the registered sources.)
        var plainApp = "Host=127.0.0.1;Port=1;Database=x;Username=portico_app;Password=x";
        var plainAuth = "Host=127.0.0.1;Port=1;Database=x;Username=portico_auth;Password=x";
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:App"] = plainApp, ["ConnectionStrings:Auth"] = plainAuth,
        }).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(cfg)
            .AddPorticoDataSource().AddPorticoAuthDataSource();
        await using var sp = services.BuildServiceProvider();

        Assert.Equal(40, MaxPool(sp.GetRequiredService<NpgsqlDataSource>().ConnectionString));
        Assert.Equal(20, MaxPool(sp.GetRequiredKeyedService<NpgsqlDataSource>(AuthDataSource.Key).ConnectionString));
    }
}
