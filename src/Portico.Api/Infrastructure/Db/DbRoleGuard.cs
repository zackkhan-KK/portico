// Refuses to start the API on a connection that could bypass row-level security.
//
// Tenant isolation lives in Postgres (002_rls.sql). It only holds if the app
// connects as a role without SUPERUSER or BYPASSRLS, directly or through role
// membership. A misconfigured connection string would otherwise disable every
// policy silently, so this fails the boot instead.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api/Infrastructure/Boot/
// TenantOwnershipBootAssertion.cs took the idea of a boot-time assertion that
// stops the host rather than logging a warning. The check itself is new.
using Dapper;
using Npgsql;

namespace Portico.Api.Infrastructure.Db;

public sealed class DbRoleGuard(NpgsqlDataSource dataSource, ILogger<DbRoleGuard> log) : IHostedService
{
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

        log.LogInformation("Database role check passed: connected as {Role}", role);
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
