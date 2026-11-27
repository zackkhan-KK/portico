// Source-level guards for the rules the database cannot enforce by itself. No database needed.
using System.Text.RegularExpressions;

namespace Portico.Api.Tests;

public sealed partial class ArchitectureTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }

    private static IEnumerable<string> Sources() =>
        Directory.EnumerateFiles(Path.Combine(Root(), "src", "Portico.Api"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    // The only two files that may set an app.* setting: the one request transaction (which remembers them so a
    // restarted transaction gets them back, and holds the Promote* methods) and the middleware that establishes
    // them from a VALIDATED app_session row.
    private static readonly string[] MayName = ["RequestDb.cs", "SessionContextMiddleware.cs"];

    [GeneratedRegex("""set_config\s*\(""")]
    private static partial Regex SetConfig();

    [GeneratedRegex("""["']app\.(tenant_id|actor_type|account_id|staff_id)["']""")]
    private static partial Regex AppSetting();

    [Fact]
    public void No_source_file_but_the_request_db_and_the_session_middleware_sets_an_identity_setting()
    {
        var offenders = new List<string>();
        foreach (var file in Sources().Where(f => !MayName.Contains(Path.GetFileName(f))))
        {
            var text = File.ReadAllText(file);
            if (SetConfig().IsMatch(text)) offenders.Add($"{Path.GetFileName(file)}: set_config(");
            if (AppSetting().IsMatch(text)) offenders.Add($"{Path.GetFileName(file)}: names an app.* identity setting");
        }

        Assert.True(offenders.Count == 0,
            "Identity settings (app.tenant_id, app.actor_type, app.account_id, app.staff_id) are set only by RequestDb " +
            "(Promote* after a verification) and SessionContextMiddleware (from a validated session). Offenders: " + string.Join("; ", offenders));
    }

    [Fact]
    public void The_promote_methods_are_internal_and_called_only_from_the_auth_endpoints()
    {
        var callers = Sources()
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"PromoteToVerified(Staff|Business)Async\("))
            .Select(Path.GetFileName)
            .Where(n => n != "RequestDb.cs")
            .Order()
            .ToList();

        Assert.Equal(["BusinessAuthEndpoints.cs", "StaffAuthEndpoints.cs"], callers);
        var requestDb = File.ReadAllText(Path.Combine(Root(), "src", "Portico.Api", "Infrastructure", "Db", "RequestDb.cs"));
        Assert.DoesNotContain("public Task PromoteToVerified", requestDb);
        Assert.DoesNotContain("public async Task PromoteToVerified", requestDb);
    }

    [Fact]
    public void Every_function_the_endpoints_call_on_the_session_path_is_named_in_a_migration()
    {
        // The endpoints may only reach sign-in state through the definer functions of 005-010.
        var migrations = string.Join("\n", Directory.GetFiles(Path.Combine(Root(), "db", "migrations"), "*.sql").Select(File.ReadAllText));
        foreach (var fn in new[]
        {
            "session_create", "session_validate", "session_revoke", "begin_business_login", "record_business_login_failure",
            "token_consume", "register_business_account", "claim_business", "resolve_business_login", "record_login_attempt",
        })
            Assert.Contains($"function {fn}(", migrations);
    }
}
