// Integration fixture: a real PostgreSQL 16 container, the real migrations applied
// over a PRIVILEGED connection, and the API booted against a SEPARATE connection
// as portico_app. Nothing here touches RLS or rewrites a migration; the only
// role change is enabling login for portico_app, which is environment
// provisioning (see setup.sh), not schema.
//
// Adapted from KynexOne: backend-dotnet/Zayra.Api.Tests uses Testcontainers
// Postgres + WebApplicationFactory as its integration harness. Pattern only;
// no code or package reference shared.
using System.Net;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Testcontainers.PostgreSql;

namespace Portico.Api.Tests.Infrastructure;

public sealed class PorticoFixture : IAsyncLifetime
{
    public const string AppPassword = "portico_app_test_pw";
    public const string AuthPassword = "portico_auth_test_pw";   // a DIFFERENT login from portico_app, as in production
    public const string ScannerPassword = "portico_scanner_test_pw";   // and a third: the scan and sweep worker
    public const string StaffPassword = "correct horse battery staple 1";

    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("portico_it")
        // Every test host holds an idle pooled connection for each of its three logins (App, Auth, Scanner), and a host a test derives with WithWebHostBuilder is never
        // disposed: 100 connections (the default) are not enough for the whole suite. A disposable container, so the limit is the test harness's to raise.
        .WithCommand("-c", "max_connections=400")
        .Build();

    public string PrivilegedConnectionString => _pg.GetConnectionString();

    public string AppConnectionString => new NpgsqlConnectionStringBuilder(PrivilegedConnectionString)
    {
        Username = "portico_app",
        Password = AppPassword,
    }.ConnectionString;

    /// <summary>The sign-in login (portico_auth), same database. Sign-in and claim run on this connection.</summary>
    public string AuthConnectionString => new NpgsqlConnectionStringBuilder(PrivilegedConnectionString)
    {
        Username = "portico_auth",
        Password = AuthPassword,
    }.ConnectionString;

    /// <summary>The scan and sweep login (portico_scanner), same database. Only the background worker runs on it.</summary>
    public string ScannerConnectionString => new NpgsqlConnectionStringBuilder(PrivilegedConnectionString)
    {
        Username = "portico_scanner",
        Password = ScannerPassword,
    }.ConnectionString;

    public PorticoApiFactory Factory { get; private set; } = null!;

    /// <summary>The scanner process's host, built (not started) in this process: the services of the scan worker, on the scanner login.</summary>
    public Microsoft.Extensions.Hosting.IHost Scanner { get; private set; } = null!;

    public Guid LakeForestId { get; private set; }
    public Guid OtherCityId { get; private set; }
    public Guid BulkCityId { get; private set; }

    public StaffSeed LakeViewer { get; private set; } = null!;
    public StaffSeed LakeReviewer { get; private set; } = null!;
    public StaffSeed LakeAdmin { get; private set; } = null!;
    public StaffSeed LakeLockout { get; private set; } = null!;
    // Dedicated users, so no test can lock, count against, or reset another test's account.
    public StaffSeed LakeWrongPassword { get; private set; } = null!;
    public StaffSeed LakeNine { get; private set; } = null!;
    public StaffSeed LakeBurstLogin { get; private set; } = null!;
    public StaffSeed LakeBurstVerify { get; private set; } = null!;
    public StaffSeed LakeProbeLogin { get; private set; } = null!;
    public StaffSeed LakeProbeVerify { get; private set; } = null!;
    public StaffSeed LakeTimeoutLogin { get; private set; } = null!;
    public StaffSeed LakeTimeoutVerify { get; private set; } = null!;
    public StaffSeed LakeTimeoutStatement { get; private set; } = null!;
    public StaffSeed LakeTimeoutLocked { get; private set; } = null!;
    public StaffSeed LakeWrongCode { get; private set; } = null!;
    public StaffSeed LakeSuspendedVerify { get; private set; } = null!;
    public StaffSeed LakeSlowHash { get; private set; } = null!;
    public StaffSeed LakeSlowHashDefaults { get; private set; } = null!;
    public StaffSeed LakeSuspended { get; private set; } = null!;
    public StaffSeed LakeNoMfa { get; private set; } = null!;
    public StaffSeed LakeLockedVerify { get; private set; } = null!;
    public StaffSeed OtherViewer { get; private set; } = null!;
    public StaffSeed OtherAdmin { get; private set; } = null!;
    public StaffSeed BulkViewer { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        var root = RepoRoot();

        await using (var db = await OpenPrivilegedAsync())
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root, "db", "migrations"), "*.sql").Order())
                await db.ExecuteAsync(await File.ReadAllTextAsync(file));

            // Throwaway login roles a killed earlier run may have left in this cluster (OutOfConnectionsRealDriverTests).
            await db.ExecuteAsync("do $$ declare r record; begin for r in select rolname from pg_roles where rolname like 'w11c\\_limit\\_%' loop "
                                  + "execute format('drop role %I', r.rolname); end loop; end $$");
            await db.ExecuteAsync($"alter role portico_app login password '{AppPassword}'");
            await db.ExecuteAsync($"alter role portico_auth login password '{AuthPassword}'");
            await db.ExecuteAsync($"alter role portico_scanner login password '{ScannerPassword}'");
            await db.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(root, "db", "seed", "000_test_fixture.sql")));

            // A third tenant with enough rows to exercise the server-side limit cap and cursor walk.
            BulkCityId = await db.ExecuteScalarAsync<Guid>(
                "insert into tenant (slug, name) values ('bulkcity', 'City of Bulk') returning id");
            await db.ExecuteAsync("""
                insert into business (tenant_id, legal_name, source, created_at)
                select @t, 'Bulk Business ' || lpad(g::text, 3, '0'), 'staff',
                       now() - (g || ' minutes')::interval
                from generate_series(1, 130) g
                """, new { t = BulkCityId });

            LakeForestId = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = 'lakeforest'");
            OtherCityId = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = 'othercity'");
        }

        Factory = new PorticoApiFactory(AppConnectionString);
        // The scanner is a process of its own in production (Features/Scanning/ScannerHost.cs); here the SAME composition is built in this process, not started (its worker is off in Testing),
        // so tests can drive ScanRunner, UploadSweep and clamd directly. The web host above holds no scanner login at all.
        Scanner = Portico.Api.Features.Scanning.ScannerHost.Build([], new Dictionary<string, string?> { ["ConnectionStrings:Scanner"] = ScannerConnectionString }, "Testing");

        var hasher = Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = Factory.Services.GetRequiredService<TotpService>();

        LakeViewer = await SeedStaffAsync(hasher, totp, LakeForestId, "viewer@lakeforest.test", "staff_viewer");
        LakeReviewer = await SeedStaffAsync(hasher, totp, LakeForestId, "reviewer@lakeforest.test", "staff_reviewer");
        LakeAdmin = await SeedStaffAsync(hasher, totp, LakeForestId, "admin@lakeforest.test", "staff_admin");
        LakeLockout = await SeedStaffAsync(hasher, totp, LakeForestId, "lockout@lakeforest.test", "staff_viewer");
        LakeWrongPassword = await SeedStaffAsync(hasher, totp, LakeForestId, "wrongpw@lakeforest.test", "staff_viewer");
        LakeNine = await SeedStaffAsync(hasher, totp, LakeForestId, "nine@lakeforest.test", "staff_viewer");
        LakeBurstLogin = await SeedStaffAsync(hasher, totp, LakeForestId, "burstlogin@lakeforest.test", "staff_viewer");
        LakeBurstVerify = await SeedStaffAsync(hasher, totp, LakeForestId, "burstverify@lakeforest.test", "staff_viewer");
        LakeProbeLogin = await SeedStaffAsync(hasher, totp, LakeForestId, "probelogin@lakeforest.test", "staff_viewer");
        LakeProbeVerify = await SeedStaffAsync(hasher, totp, LakeForestId, "probeverify@lakeforest.test", "staff_viewer");
        LakeTimeoutLogin = await SeedStaffAsync(hasher, totp, LakeForestId, "timeoutlogin@lakeforest.test", "staff_viewer");
        LakeTimeoutVerify = await SeedStaffAsync(hasher, totp, LakeForestId, "timeoutverify@lakeforest.test", "staff_viewer");
        LakeTimeoutStatement = await SeedStaffAsync(hasher, totp, LakeForestId, "timeoutstatement@lakeforest.test", "staff_viewer");
        LakeTimeoutLocked = await SeedStaffAsync(hasher, totp, LakeForestId, "timeoutlocked@lakeforest.test", "staff_viewer");
        LakeWrongCode = await SeedStaffAsync(hasher, totp, LakeForestId, "wrongcode@lakeforest.test", "staff_viewer");
        LakeSuspendedVerify = await SeedStaffAsync(hasher, totp, LakeForestId, "suspendedverify@lakeforest.test", "staff_viewer");
        LakeSlowHash = await SeedStaffAsync(hasher, totp, LakeForestId, "slowhash@lakeforest.test", "staff_viewer");
        LakeSlowHashDefaults = await SeedStaffAsync(hasher, totp, LakeForestId, "slowhash-defaults@lakeforest.test", "staff_viewer");
        LakeSuspended = await SeedStaffAsync(hasher, totp, LakeForestId, "suspended@lakeforest.test", "staff_viewer");
        LakeNoMfa = await SeedStaffAsync(hasher, totp, LakeForestId, "nomfa@lakeforest.test", "staff_viewer");
        LakeLockedVerify = await SeedStaffAsync(hasher, totp, LakeForestId, "lockedverify@lakeforest.test", "staff_viewer");
        await using (var db = await OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("update staff_user set status = 'suspended' where id = @id", new { id = LakeSuspended.Id });
            await db.ExecuteAsync(
                "update staff_user set mfa_secret = null, mfa_enrolled_at = null where id = @id", new { id = LakeNoMfa.Id });
        }
        OtherViewer = await SeedStaffAsync(hasher, totp, OtherCityId, "viewer@othercity.test", "staff_viewer");
        OtherAdmin = await SeedStaffAsync(hasher, totp, OtherCityId, "admin@othercity.test", "staff_admin");
        BulkViewer = await SeedStaffAsync(hasher, totp, BulkCityId, "viewer@bulkcity.test", "staff_viewer");
    }

    public const string BusinessPassword = "correct horse battery staple 2";

    /// <summary>A business account with an Argon2id password, seeded by the privileged role.</summary>
    public async Task<BusinessSeed> SeedBusinessAccountAsync(
        Guid tenantId, string email, string status = "active", bool verified = true, string? legalName = null)
    {
        var hasher = Factory.Services.GetRequiredService<IPasswordHasher>();
        await using var db = await OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into business_account (tenant_id, email, password_hash, status, email_verified_at)
            values (@tenantId, @email, @hash, @status, case when @verified then now() end)
            returning id
            """, new { tenantId, email, hash = hasher.Hash(BusinessPassword), status, verified });
        Guid? businessId = null;
        if (legalName is not null)
            businessId = await db.ExecuteScalarAsync<Guid>("""
                insert into business (tenant_id, account_id, legal_name, contact_email, source)
                values (@tenantId, @id, @legalName, @email, 'portal') returning id
                """, new { tenantId, id, legalName, email });
        return new BusinessSeed(id, tenantId, email, businessId);
    }

    /// <summary>A migrated, unclaimed business with a claim invitation. Returns the RAW token (only its hash is stored).</summary>
    public async Task<ClaimSeed> SeedClaimAsync(Guid tenantId, string legalName, string contactEmail, TimeSpan? lifetime = null)
    {
        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        await using var db = await OpenPrivilegedAsync();
        var businessId = await db.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, legal_name, contact_email, source)
            values (@tenantId, @legalName, @contactEmail, 'migration') returning id
            """, new { tenantId, legalName, contactEmail });
        // The invitation is bound to the address it was issued for (recipient_email), and an expired one is
        // created in the past: the table requires expires_at > created_at.
        var life = lifetime ?? TimeSpan.FromHours(24);
        await db.ExecuteAsync("""
            insert into claim_token (tenant_id, business_id, token_hash, recipient_email, created_at, expires_at)
            values (@tenantId, @businessId, @hash, @contactEmail, least(now(), now() + @life - interval '1 minute'), now() + @life)
            """, new { tenantId, businessId, hash = TokenHash.Of(token), contactEmail, life });
        return new ClaimSeed(businessId, token, legalName, contactEmail);
    }

    /// <summary>
    /// The active form definition of this key in this tenant, created if the seed gave the tenant none. Idempotent, and the
    /// ONE helper for it (W4.2 uses it too): a test must never build a submission on a definition that is not there.
    /// </summary>
    public async Task<Guid> EnsureFormDefinitionAsync(Guid tenantId, string key)
    {
        await using var db = await OpenPrivilegedAsync();
        await db.ExecuteAsync("""
            insert into form_definition (tenant_id, key, version, title, schema, is_active)
            select @tenantId, @key, 1, 'Test form', '{"fields":[]}'::jsonb, true
            where not exists (select 1 from form_definition where tenant_id = @tenantId and key = @key and is_active)
            """, new { tenantId, key });
        return await db.ExecuteScalarAsync<Guid>(
            "select id from form_definition where tenant_id = @tenantId and key = @key and is_active order by version desc limit 1", new { tenantId, key });
    }

    /// <summary>A migrated, unclaimed business with a contact address (or none) and NO invitation.</summary>
    public async Task<Guid> SeedBusinessAsync(Guid tenantId, string legalName, string? contactEmail)
    {
        await using var db = await OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, legal_name, contact_email, source)
            values (@tenantId, @legalName, @contactEmail, 'migration') returning id
            """, new { tenantId, legalName, contactEmail });
    }

    /// <summary>The most connections the collection may hold open at its end: 3/4 of max_connections. Hosts that tests derive and never dispose hold idle pooled connections; a count that
    /// creeps up is the 53300 that broke the suite twice, caught here as a number before it is a failure somewhere else.</summary>
    public const int MaxOpenConnections = 300;

    public async Task DisposeAsync()
    {
        if (Factory is not null)
        {
            await using var db = await OpenPrivilegedAsync();
            var open = await db.ExecuteScalarAsync<long>("select count(*) from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid()");
            if (open > MaxOpenConnections)
                throw new InvalidOperationException($"The collection ended with {open} open connections (limit {MaxOpenConnections} of 400): a test is leaking hosts or data sources.");
        }
        Scanner?.Dispose();
        if (Factory is not null) await Factory.DisposeAsync();
        await _pg.DisposeAsync();
    }

    public async Task<NpgsqlConnection> OpenPrivilegedAsync()
    {
        var conn = new NpgsqlConnection(PrivilegedConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    /// <summary>A client for one tenant host. Cookies are handled explicitly so a test
    /// can replay a session against another tenant's host.</summary>
    public HttpClient ClientFor(string slug) => Factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri($"https://{slug}.portico.test"),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    private async Task<StaffSeed> SeedStaffAsync(IPasswordHasher hasher, TotpService totp, Guid tenantId, string email, string role)
    {
        var secret = totp.GenerateSecret();
        await using var db = await OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@tenantId, @email, @hash, @email, @role, @mfa, now())
            returning id
            """, new { tenantId, email, hash = hasher.Hash(StaffPassword), role, mfa = totp.ProtectSecret(secret) });
        return new StaffSeed(id, tenantId, email, secret);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }
}

public sealed record StaffSeed(Guid Id, Guid TenantId, string Email, string TotpSecret);
public sealed record BusinessSeed(Guid Id, Guid TenantId, string Email, Guid? BusinessId);
public sealed record ClaimSeed(Guid BusinessId, string Token, string LegalName, string ContactEmail);

public sealed class PorticoApiFactory(string appConnectionString, IReadOnlyDictionary<string, string>? settings = null)
    : WebApplicationFactory<Program>
{
    private readonly List<string> _logs = [];

    /// <summary>Where this host's file mailer writes (one JSON file per message).</summary>
    public string OutboxPath { get; } = Path.Combine(Path.GetTempPath(), "portico-outbox-" + Guid.NewGuid().ToString("N"));

    /// <summary>Lets a test replace a service (for example a mailer that fails) before the host starts.</summary>
    public Action<IServiceCollection>? ExtraServices { get; init; }

    public IReadOnlyList<System.Text.Json.JsonElement> Outbox() =>
        !Directory.Exists(OutboxPath) ? [] :
        [.. Directory.GetFiles(OutboxPath, "*.json").Order().Select(f => System.Text.Json.JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone())];

    /// <summary>Every log line the host wrote (category, level, message, exception), for tests about what must never be logged.</summary>
    public IReadOnlyList<string> CapturedLogs() { lock (_logs) return [.. _logs]; }

    private sealed class CapturingProvider(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capturing(categoryName, sink);
        public void Dispose() { }

        private sealed class Capturing(string category, List<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (sink) sink.Add($"{category} {logLevel}: {formatter(state, exception)} {exception}");
            }
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // Capture EVERY level: a "the token is never logged" assertion means nothing if Debug and Trace lines were filtered
        // out before the capture saw them (the host's own defaults drop them).
        builder.ConfigureLogging(l =>
        {
            l.ClearProviders();
            l.SetMinimumLevel(LogLevel.Trace);
            l.AddFilter(null, LogLevel.Trace);
            l.AddProvider(new CapturingProvider(_logs));
        });
        builder.UseSetting("ConnectionStrings:App", appConnectionString);
        // Claim links and the accepted Host values come from this template, never from the request. Tests use *.portico.test.
        builder.UseSetting("Public:BaseUrlTemplate", "https://{tenant}.portico.test");
        // The sign-in login: same server and database as whatever app connection the test uses, as portico_auth.
        // A test about the Auth connection overrides ConnectionStrings:Auth through `settings`.
        builder.UseSetting("ConnectionStrings:Auth", string.IsNullOrWhiteSpace(appConnectionString)
            ? ""
            : new NpgsqlConnectionStringBuilder(appConnectionString) { Username = "portico_auth", Password = PorticoFixture.AuthPassword, Options = null }.ConnectionString);
        // No scanner login: the web process holds none (it refuses to start with one). The scan worker is built separately (PorticoFixture.Scanner).
        // The sign-in rate limiter is OFF for the test host (the burst tests send 30 parallel attempts from
        // one address); a test that is about the limiter turns it back on through `settings`. The switch is
        // honoured only in Development and Testing: AuthRateLimiter refuses to start with it off elsewhere.
        builder.UseSetting("RateLimit:Auth:Enabled", "false");
        builder.UseSetting("RateLimit:Auth:AllowDisable", "true");        // needed IN ADDITION to the Testing environment
        builder.UseSetting("DataProtection:AllowEphemeralKeys", "true");  // ditto: no key ring in a test host
        // Every factory writes its mail to its OWN directory, so a test reads exactly what its host sent.
        builder.UseSetting("Mail:OutboxPath", OutboxPath);
        foreach (var (key, value) in settings ?? new Dictionary<string, string>()) builder.UseSetting(key, value);
        builder.ConfigureTestServices(services =>
        {
            ExtraServices?.Invoke(services);
            services.AddSingleton<IEndpointModule, ProbeEndpoints>();
            services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, TestRemoteIpStartupFilter>();
        });
    }
}

/// <summary>
/// Lets a test choose the client address of a request (the in-memory server has none): the X-Test-Remote-Ip header
/// becomes Connection.RemoteIpAddress, first thing in the pipeline. Only the TEST host registers this.
/// </summary>
internal sealed class TestRemoteIpStartupFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
{
    public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
    {
        app.Use(async (ctx, nxt) =>
        {
            // The in-memory server has no client address. A request that does not say otherwise comes from a fresh address of its own (10.x.x.x), as real visitors do, so the
            // per-source upload cap (and the shared "unknown" source of a request with no address at all) is never used up by the rest of the suite. "none" really means none.
            if (ctx.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var value))
            {
                if (value.ToString() == "none") ctx.Connection.RemoteIpAddress = null;
                else if (System.Net.IPAddress.TryParse(value.ToString(), out var ip)) ctx.Connection.RemoteIpAddress = ip;
            }
            else
            {
                var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(3);
                ctx.Connection.RemoteIpAddress = new System.Net.IPAddress([10, b[0], b[1], b[2]]);
            }
            await nxt();
        });
        next(app);
    };
}

[CollectionDefinition(Name)]
public sealed class PorticoCollection : ICollectionFixture<PorticoFixture>
{
    public const string Name = "portico";
}
