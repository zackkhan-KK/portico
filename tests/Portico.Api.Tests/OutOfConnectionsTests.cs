// Which failures mean "no database connection was available" (503, try again) and which are real faults (500).
using Npgsql;
using Portico.Api.Infrastructure.Http;
using Xunit;

namespace Portico.Api.Tests;

public sealed class OutOfConnectionsTests
{
    private static PostgresException Pg(string sqlState) => new("message", "ERROR", "ERROR", sqlState);

    [Fact]
    public void The_servers_too_many_connections_error_is_out_of_connections_even_when_wrapped()
    {
        Assert.True(ApiErrors.IsOutOfConnections(Pg("53300")));
        Assert.True(ApiErrors.IsOutOfConnections(new InvalidOperationException("outer", new AggregateException(Pg("53300")))));
    }

    [Fact]
    public void Other_database_errors_and_ordinary_exceptions_are_not()
    {
        Assert.False(ApiErrors.IsOutOfConnections(null));
        Assert.False(ApiErrors.IsOutOfConnections(Pg("42501")));   // insufficient_privilege
        Assert.False(ApiErrors.IsOutOfConnections(Pg("23505")));   // unique_violation
        Assert.False(ApiErrors.IsOutOfConnections(Pg("53200")));   // out_of_memory is a fault, not a queue
        Assert.False(ApiErrors.IsOutOfConnections(new NpgsqlException("The connection is broken")));
        Assert.False(ApiErrors.IsOutOfConnections(new InvalidOperationException("The connection pool has been exhausted")));   // wrong type: not Npgsql's
    }
}
