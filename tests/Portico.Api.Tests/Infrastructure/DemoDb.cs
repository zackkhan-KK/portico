// A database of its own, inside the fixture's container, built from the real migrations and the real db/seed/001_lakeforest.sql: what
// `setup.sh` and `bin/serve-app.sh` give the provisioner. (The fixture's own 'lakeforest' is a test fixture with an empty form schema.)
using Dapper;
using Npgsql;

namespace Portico.Api.Tests.Infrastructure;

public static class DemoDb
{
    /// <summary>Drops (if present) and builds database <paramref name="name"/>; returns its privileged connection string.</summary>
    public static async Task<string> CreateAsync(PorticoFixture fx, string name)
    {
        var root = RepoRoot();
        await using (var admin = await fx.OpenPrivilegedAsync())
        {
            await admin.ExecuteAsync($"drop database if exists {name} with (force)");
            await admin.ExecuteAsync($"create database {name}");
        }
        var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Database = name }.ConnectionString;
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "db", "migrations"), "*.sql").Order())
            await conn.ExecuteAsync(await File.ReadAllTextAsync(file));
        await conn.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(root, "db", "seed", "001_lakeforest.sql")));
        return cs;
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }
}
