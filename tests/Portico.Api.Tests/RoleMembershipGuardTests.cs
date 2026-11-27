// W2.7: the membership check of the startup guards refuses more than SUPERUSER and BYPASSRLS. A login that is a member of a role that can create roles, create databases or
// replicate, or of a built-in pg_* server role (pg_read_all_data, pg_monitor, pg_write_server_files and the rest), holds those powers through the membership, so it is refused just
// as a member of a superuser is. Three places check it and each has its own test per kind of role: the web process on its App login, the web process on the scanner ROLE (by name,
// through the catalogs), and the scanner process on its own login.
using Dapper;
using Npgsql;
using Portico.Api.Features.Scanning;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class RoleMembershipGuardTests(PorticoFixture fx)
{
    private static string Flatten(Exception e) { var parts = new List<string>(); for (; e is not null; e = e.InnerException!) parts.Add(e.Message); return string.Join(" | ", parts); }

    /// <summary>Each row: what to call it, the attribute a helper role is created with (null: the role granted is a built-in one), and the role to grant.</summary>
    public static TheoryData<string, string?, string?> Powers => new()
    {
        { "createrole", "createrole", null },
        { "createdb", "createdb", null },
        { "replication", "replication", null },
        { "pg_read_all_data", null, "pg_read_all_data" },
        { "pg_write_all_data", null, "pg_write_all_data" },
        { "pg_monitor", null, "pg_monitor" },
        { "pg_execute_server_program", null, "pg_execute_server_program" },
    };

    /// <summary>
    /// The same list without the two roles that give the scanner ROLE table privileges: the web process refuses those first, on the table-privilege check ("portico_scanner holds ..."),
    /// before the membership check by name is reached, so its message does not name the role. They are refused all the same, by the test that already pins that check.
    /// </summary>
    public static TheoryData<string, string?, string?> PowersWithoutTablePrivileges
    {
        get
        {
            var data = new TheoryData<string, string?, string?>();
            foreach (var row in Powers.Select(r => (object[])r).Where(r => (string)r[0] is not ("pg_read_all_data" or "pg_write_all_data")))
                data.Add((string)row[0], (string?)row[1], (string?)row[2]);
            return data;
        }
    }

    /// <summary>Makes the role to be a member of (a helper with the attribute, or the built-in one), runs the body with its name, and removes what it made.</summary>
    private async Task WithPowerAsync(string? attribute, string? builtin, Func<string, Task> body)
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        var helper = builtin ?? $"w27_power_{Guid.NewGuid():N}";
        if (builtin is null) await admin.ExecuteAsync($"create role {helper} nologin {attribute}");
        try { await body(helper); }
        finally { if (builtin is null) await admin.ExecuteAsync($"drop role if exists {helper}"); }
    }

    [Theory]
    [MemberData(nameof(Powers))]
    public async Task The_scanner_process_refuses_a_scanner_login_that_is_a_member_of_such_a_role(string what, string? attribute, string? builtin)
    {
        await WithPowerAsync(attribute, builtin, async helper =>
        {
            await using var admin = await fx.OpenPrivilegedAsync();
            await admin.ExecuteAsync($"grant {helper} to portico_scanner");
            try
            {
                using var host = ScannerHost.Build([], new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = fx.ScannerConnectionString, ["Scanner:Worker:Enabled"] = "false" }, "Testing");

                var ex = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());

                Assert.Contains("member of", Flatten(ex));
                Assert.Contains(helper, Flatten(ex));
            }
            finally { await admin.ExecuteAsync($"revoke {helper} from portico_scanner"); }
        });
        _ = what;
    }

    [Theory]
    [MemberData(nameof(PowersWithoutTablePrivileges))]
    public async Task The_web_process_refuses_to_start_when_the_scanner_role_is_a_member_of_such_a_role(string what, string? attribute, string? builtin)
    {
        await WithPowerAsync(attribute, builtin, async helper =>
        {
            await using var admin = await fx.OpenPrivilegedAsync();
            await admin.ExecuteAsync($"grant {helper} to portico_scanner");
            try
            {
                using var factory = new PorticoApiFactory(fx.AppConnectionString);

                var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

                Assert.Contains("portico_scanner", Flatten(ex));
                Assert.Contains(helper, Flatten(ex));
            }
            finally { await admin.ExecuteAsync($"revoke {helper} from portico_scanner"); }
        });
        _ = what;
    }

    [Theory]
    [MemberData(nameof(Powers))]
    public async Task The_web_process_refuses_an_App_login_that_is_a_member_of_such_a_role_whether_or_not_it_runs_as_portico_app(string what, string? attribute, string? builtin)
    {
        foreach (var runAsApp in new[] { false, true })
        {
            await WithPowerAsync(attribute, builtin, async helper =>
            {
                var login = $"w27_login_{Guid.NewGuid():N}";
                await using var admin = await fx.OpenPrivilegedAsync();
                await admin.ExecuteAsync($"create role {login} login password 'guard_pw'");
                try
                {
                    await admin.ExecuteAsync($"grant {helper} to {login}");
                    await admin.ExecuteAsync($"grant portico_app to {login}");
                    var cs = new NpgsqlConnectionStringBuilder(fx.PrivilegedConnectionString) { Username = login, Password = "guard_pw", Options = runAsApp ? "-c role=portico_app" : null }.ConnectionString;
                    using var factory = new PorticoApiFactory(cs);

                    var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

                    Assert.Contains("member of", Flatten(ex));
                    Assert.Contains(helper, Flatten(ex));
                }
                finally
                {
                    await admin.ExecuteAsync($"revoke {helper} from {login}");
                    await admin.ExecuteAsync($"revoke portico_app from {login}");
                    await admin.ExecuteAsync($"drop role {login}");
                }
            });
        }
        _ = what;
    }
}
