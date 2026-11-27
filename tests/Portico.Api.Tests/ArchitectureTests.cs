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
    public void The_scan_wake_gap_is_measured_on_the_monotonic_clock_not_the_wall_clock()
    {
        // A wall clock steps (NTP, a manual change): a step back would hold every wake for as long as it stepped, and a step forward would drop the coalescing. The gap between two
        // NOTIFYs is an elapsed time, so it is read from Stopwatch.
        var code = Regex.Replace(File.ReadAllText(Path.Combine(Root(), "src", "Portico.Api", "Features", "Scanning", "ScanWake.cs")), @"//.*$", "", RegexOptions.Multiline);

        Assert.DoesNotMatch(@"DateTime(Offset)?\.(Utc)?Now|TimeProvider\.System\.GetUtcNow", code);
        Assert.Contains("Stopwatch.GetTimestamp()", code);
    }

    // The only places that may name AuthDb, AuthDataSource or the keyed service "auth": the portico_auth connection that can
    // mint sessions and claim links. The type and its data source, the route group that opens it, the sign-in endpoints, and
    // the startup guard that checks the connection is what it claims to be. (The staff claim-invitation endpoint joins this
    // list in the commit that adds the file, W1.1c, not before.)
    private static readonly string[] MayNameAuthDb =
        ["AuthDb.cs", "ApiRouting.cs", "StaffAuthEndpoints.cs", "BusinessAuthEndpoints.cs", "DbRoleGuard.cs"];

    [GeneratedRegex(@"\b(AuthDb|AuthDataSource)\b|FromKeyedServices\s*\(\s*""auth""|GetRequiredKeyedService<[^>]*>\s*\(\s*""auth""")]
    private static partial Regex NamesTheAuthConnection();

    [Fact]
    public void Only_the_sign_in_endpoints_the_route_group_and_the_guard_may_name_the_auth_connection()
    {
        // Comments may talk about it (RequestDb and the middleware explain why AuthDb exists); code may not use it.
        var offenders = Sources()
            .Where(f => NamesTheAuthConnection().IsMatch(Regex.Replace(File.ReadAllText(f), @"//.*$", "", RegexOptions.Multiline)))
            .Select(Path.GetFileName)
            .Where(n => !MayNameAuthDb.Contains(n))
            .ToList();

        Assert.True(offenders.Count == 0,
            "AuthDb is the portico_auth connection: the only role that can execute session_create and token_issue. " +
            "Only Features/Auth/**, the route group and the startup guard may use it (or its data source, or the keyed service \"auth\"). Offenders: " + string.Join(", ", offenders));
    }

    [Fact]
    public void No_migration_sorts_after_990_the_role_grants_which_must_run_last()
    {
        // 990 pins who may execute every definer function and refuses a function nobody decided about. It only means anything if
        // it sees the FINAL schema, so it is the last file in lexical order, setup.sh's and CI's migration order.
        var names = Directory.GetFiles(Path.Combine(Root(), "db", "migrations"), "*.sql")
            .Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal("990_role_grants.sql", names[^1]);
    }

    [Fact]
    public void An_endpoint_on_an_auth_group_is_a_named_method_never_a_lambda()
    {
        // A lambda can capture RequestDb (or any request-path service) from its closure without naming it in a signature
        // this test reads, which is exactly how an auth endpoint would end up using two connections. Named methods only.
        var lambdas = new List<string>();
        foreach (var file in Sources().Where(f => File.ReadAllText(f).Contains("MapAuthApiGroup(") && !f.EndsWith("ApiRouting.cs")))
        {
            var text = File.ReadAllText(file);
            foreach (var group in AuthGroupDeclaration().Matches(text).Select(m => m.Groups["group"].Value))
                foreach (Match map in Regex.Matches(text, $@"\b{group}\s*\.Map(?:Post|Get|Put|Patch|Delete|Methods)\(\s*""[^""]*""\s*,\s*(?:async\s*)?(?:static\s*)?(?:\(|delegate\b|[A-Za-z_]\w*\s*=>)"))
                    lambdas.Add($"{Path.GetFileName(file)}: {map.Value.Trim()}");
        }
        Assert.True(lambdas.Count == 0, "Auth-group handlers must be named methods: " + string.Join("; ", lambdas));
    }

    [Fact]
    public void The_scanner_that_matches_lambda_handlers_does_match_one()
    {
        // The control for the rule above: it must be able to see the shape it forbids.
        var sample = "var g = app.MapAuthApiGroup(\"/x\"); g.MapGet(\"\", async (AuthDb db) => Results.Ok());";
        var group = AuthGroupDeclaration().Match(sample).Groups["group"].Value;
        Assert.Equal("g", group);
        Assert.True(Regex.IsMatch(sample, $@"\b{group}\s*\.Map(?:Post|Get|Put|Patch|Delete|Methods)\(\s*""[^""]*""\s*,\s*(?:async\s*)?(?:static\s*)?(?:\(|delegate\b|[A-Za-z_]\w*\s*=>)"));
        Assert.True(NamesTheAuthConnection().IsMatch("[FromKeyedServices(\"auth\")] NpgsqlDataSource s"));
        Assert.True(NamesTheAuthConnection().IsMatch("x = AuthDataSource.Key;"));
        Assert.False(NamesTheAuthConnection().IsMatch("services.AddPorticoAuthDataSource();"));
    }

    [GeneratedRegex("""(?<group>\w+)\s*=\s*\w+\.MapAuthApiGroup\(""")]
    private static partial Regex AuthGroupDeclaration();

    [Fact]
    public void An_endpoint_on_an_auth_group_resolves_AuthDb_and_never_RequestDb()
    {
        // One connection and one commit per request: an auth endpoint must not ALSO take the request-path
        // connection, or atomicity across the two would be assumed somewhere.
        var checkedHandlers = 0;
        foreach (var file in Sources().Where(f => File.ReadAllText(f).Contains("MapAuthApiGroup(") && !f.EndsWith("ApiRouting.cs")))
        {
            var text = File.ReadAllText(file);
            var groups = AuthGroupDeclaration().Matches(text).Select(m => m.Groups["group"].Value).ToList();
            Assert.NotEmpty(groups);
            foreach (var group in groups)
            foreach (Match map in Regex.Matches(text, $@"\b{group}\.Map(?:Post|Get|Put|Patch|Delete)\(\s*""[^""]*""\s*,\s*([A-Za-z_.]+)\s*\)"))
            {
                var handler = map.Groups[1].Value.Split('.').Last();
                var declaration = Regex.Match(text, $@"static\s+(?:async\s+)?(?:Task<)?[\w<>?]*\s*{handler}\s*\((?<args>[^)]*)\)", RegexOptions.Singleline);
                Assert.True(declaration.Success, $"{Path.GetFileName(file)}: could not find the declaration of {handler}");
                var args = declaration.Groups["args"].Value;
                Assert.Contains("AuthDb", args);
                Assert.DoesNotContain("RequestDb", args);
                Assert.DoesNotContain("AuditWriter", args);   // the app-connection audit writer: use db.Audit
                checkedHandlers++;
            }
        }
        Assert.True(checkedHandlers >= 5, $"expected to check at least login, mfa verify, business login and both claim handlers; checked {checkedHandlers}");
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

    // The scan and sweep connection (portico_scanner): only the worker side may name it. No endpoint, page or request service ever holds it, so a
    // compromised request cannot record a verdict; and the verdict function is called by exactly one file.
    [GeneratedRegex(@"\b(ScannerDb|ScannerDbFactory|ScannerDataSource)\b")]
    private static partial Regex ScannerConnection();

    [Fact]
    public void Only_the_worker_side_names_the_scanner_connection()
    {
        var allowed = Portico.Api.Infrastructure.Db.ScannerDb.MayName;
        var offenders = Sources()
            .Where(f => !allowed.Contains(Path.GetFileName(f)) && ScannerConnection().IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName).Order().ToList();

        Assert.True(offenders.Count == 0, "These files name the scanner connection but may not: " + string.Join(", ", offenders));
        // ... and the list itself is the worker, its work, and the guard that checks the connection: it cannot quietly grow.
        Assert.Equal(["ScanRunner.cs", "ScanWakeListener.cs", "ScanWorker.cs", "ScannerDb.cs", "ScannerRoleGuard.cs", "UploadSweep.cs"], allowed.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void The_scan_verdict_function_is_called_by_the_scan_runner_and_by_nothing_else()
    {
        // Code, not comments: a file may talk about the function (the request path's does, to say it cannot call it).
        var callers = Sources()
            .Where(f => File.ReadAllLines(f).Any(l => !l.TrimStart().StartsWith("//") && l.Contains("set_document_scan_status") && !l.TrimStart().StartsWith("\"set_document_scan_status(")))   // the guard's pinned-signature list names it; it does not call it
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["ScanRunner.cs"], callers);
    }

    // The request transaction can be paused (its connection handed back to the pool while slow work runs) and resumed. That is for the one place that has only read so far,
    // staging an upload: nothing else may call either, so nothing else can lose a transaction's work or replay an identity onto a new connection.
    [Fact]
    public void Pause_and_resume_of_the_request_transaction_are_called_by_the_attachment_service_and_defined_by_the_request_db_and_by_nothing_else()
    {
        var files = Sources()
            .Where(f => File.ReadAllLines(f).Any(l => !l.TrimStart().StartsWith("//") && (l.Contains("PauseAsync(") || l.Contains("ResumeAsync("))))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["AttachmentService.cs", "RequestDb.cs"], files);
    }

    // The web composition (Program.cs, WebServices.cs) names nothing of the scan worker's: not the scanner connection, not the runner, the worker, the sweep or clamd. The only things it
    // knows about scanning are IScanWake (to ask) and DocumentScanService (to read a verdict). A line that registers one of them there puts the credential's work back in the web process.
    [GeneratedRegex(@"\b(ScanRunner|ScanWorker|ScanWakeListener|UploadSweep|ClamdClient|ClamdEndpointProvider|ScanSignal|AddPorticoScannerDataSource|AddPorticoScanner|ScannerHost)\b")]
    private static partial Regex ScannerSide();

    [Fact]
    public void The_web_composition_registers_nothing_that_belongs_to_the_scanner_process()
    {
        var offenders = new[] { "Program.cs", "WebServices.cs" }
            .SelectMany(name => Sources().Where(f => Path.GetFileName(f) == name))
            .Where(f => File.ReadAllLines(f).Any(l => !l.TrimStart().StartsWith("//") && ScannerSide().IsMatch(l) && !l.Contains("ScannerHost.RunAsync")))
            .Select(Path.GetFileName).Order().ToList();

        Assert.True(offenders.Count == 0, "The web composition names scanner-process services in: " + string.Join(", ", offenders));
    }

    // The scanner's CREDENTIAL is read by exactly three files: where the scanner data source is built, where the scanner process refuses what does not belong to it, and where the web
    // process refuses the credential. Anything else reading the scanner connection string is a second place the credential can reach.
    [GeneratedRegex(@"GetConnectionString\(""Scanner""\)|""ConnectionStrings:Scanner""")]
    private static partial Regex ScannerCredentialRead();

    [Fact]
    public void Only_the_scanner_db_the_scanner_host_and_the_role_file_read_the_scanner_connection_string()
    {
        var readers = Sources()
            .Where(f => File.ReadAllLines(f).Any(l => !l.TrimStart().StartsWith("//") && ScannerCredentialRead().IsMatch(l)))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["PorticoRole.cs", "ScannerDb.cs", "ScannerHost.cs"], readers);
    }
}
