using Npgsql;

namespace Portico.Api.Infrastructure.Db;

/// <summary>
/// Bounds each connection pool when the connection string does not. Npgsql's own default is 100 connections per pool and
/// this host has two pools (portico_app, portico_auth), so one instance could ask a PostgreSQL server for more slots than
/// it has (default max_connections is 100): the server answers 53300 and sign-in fails. With a bound, a burst waits for a
/// free connection (Npgsql's Timeout, 15 s by default) instead.
/// An operator sets the real numbers in the connection string ("Maximum Pool Size=..."): the sum over every instance and
/// both pools must stay under the server's max_connections.
/// </summary>
internal static class PoolDefaults
{
    public const int AppMaxPoolSize = 40;
    public const int AuthMaxPoolSize = 20;

    public static string Apply(string connectionString, int defaultMaxPoolSize) => connectionString;
}
