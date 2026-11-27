// The classification in OutOfConnectionsTests, pinned against what the REAL driver and server raise (review W1.1c round 1,
// item 8). A hand-built exception only proves the classifier agrees with itself, and a driver upgrade that rewords the pool
// message would otherwise turn this back into a 500 with every test green.
using Npgsql;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Tests.Infrastructure;
using Xunit;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class OutOfConnectionsRealDriverTests(PorticoFixture fx)
{
    [Fact]
    public async Task The_exception_Npgsql_raises_when_its_own_pool_is_exhausted_is_out_of_connections()
    {
        var cs = new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 1, Timeout = 1, ApplicationName = "w11c-pool-pin" }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(cs);
        await using var held = await source.OpenConnectionAsync();

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => { await using var second = await source.OpenConnectionAsync(); });

        Assert.True(ApiErrors.IsOutOfConnections(ex), $"{ex.GetType().FullName}: {ex.Message}");
    }

    [Fact]
    public async Task The_error_a_real_server_raises_when_it_has_no_connection_slot_left_is_out_of_connections()
    {
        // A throwaway login allowed ONE connection: the second is refused by the server with SQLSTATE 53300, the same code the
        // server uses when max_connections itself is reached. A new, uniquely named role touches nothing the other tests use.
        var role = "w11c_limit_" + Guid.NewGuid().ToString("N")[..10];
        await using (var admin = await fx.OpenPrivilegedAsync())
            await new NpgsqlCommand($"create role {role} login password 'pw-{role}' connection limit 1", admin).ExecuteNonQueryAsync();
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Username = role, Password = "pw-" + role, Pooling = false }.ConnectionString;
            await using var first = new NpgsqlConnection(cs);
            await first.OpenAsync();

            var ex = await Assert.ThrowsAsync<PostgresException>(async () => { await using var second = new NpgsqlConnection(cs); await second.OpenAsync(); });

            Assert.Equal("53300", ex.SqlState);
            Assert.True(ApiErrors.IsOutOfConnections(ex));
        }
        finally
        {
            await using var admin = await fx.OpenPrivilegedAsync();
            await new NpgsqlCommand($"drop role {role}", admin).ExecuteNonQueryAsync();
        }
    }
}
