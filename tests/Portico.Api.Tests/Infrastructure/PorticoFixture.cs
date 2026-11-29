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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Testcontainers.PostgreSql;

namespace Portico.Api.Tests.Infrastructure;

public sealed class PorticoFixture : IAsyncLifetime
{
    public const string AppPassword = "portico_app_test_pw";
    public const string StaffPassword = "correct horse battery staple 1";

    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("portico_it")
        .Build();

    public string PrivilegedConnectionString => _pg.GetConnectionString();

    public string AppConnectionString => new NpgsqlConnectionStringBuilder(PrivilegedConnectionString)
    {
        Username = "portico_app",
        Password = AppPassword,
    }.ConnectionString;

    public PorticoApiFactory Factory { get; private set; } = null!;

    public Guid LakeForestId { get; private set; }
    public Guid OtherCityId { get; private set; }
    public Guid BulkCityId { get; private set; }

    public StaffSeed LakeViewer { get; private set; } = null!;
    public StaffSeed LakeReviewer { get; private set; } = null!;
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
    public StaffSeed LakeSuspended { get; private set; } = null!;
    public StaffSeed LakeNoMfa { get; private set; } = null!;
    public StaffSeed LakeLockedVerify { get; private set; } = null!;
    // W8: one account per replay test, so each test spends its own TOTP step and a fix that
    // consumes steps cannot make one test depend on the other.
    public StaffSeed LakeMfaReplaySameCookie { get; private set; } = null!;
    public StaffSeed LakeMfaReplayFreshLogin { get; private set; } = null!;
    public StaffSeed OtherViewer { get; private set; } = null!;
    public StaffSeed BulkViewer { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        StaffLogin.PrivilegedConnectionString = PrivilegedConnectionString;
        var root = RepoRoot();

        await using (var db = await OpenPrivilegedAsync())
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root, "db", "migrations"), "*.sql").Order())
                await db.ExecuteAsync(await File.ReadAllTextAsync(file));

            await db.ExecuteAsync($"alter role portico_app login password '{AppPassword}'");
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

        var hasher = Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = Factory.Services.GetRequiredService<TotpService>();

        LakeViewer = await SeedStaffAsync(hasher, totp, LakeForestId, "viewer@lakeforest.test", "staff_viewer");
        LakeReviewer = await SeedStaffAsync(hasher, totp, LakeForestId, "reviewer@lakeforest.test", "staff_reviewer");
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
        LakeSuspended = await SeedStaffAsync(hasher, totp, LakeForestId, "suspended@lakeforest.test", "staff_viewer");
        LakeNoMfa = await SeedStaffAsync(hasher, totp, LakeForestId, "nomfa@lakeforest.test", "staff_viewer");
        LakeLockedVerify = await SeedStaffAsync(hasher, totp, LakeForestId, "lockedverify@lakeforest.test", "staff_viewer");
        LakeMfaReplaySameCookie = await SeedStaffAsync(hasher, totp, LakeForestId, "mfareplay1@lakeforest.test", "staff_reviewer");
        LakeMfaReplayFreshLogin = await SeedStaffAsync(hasher, totp, LakeForestId, "mfareplay2@lakeforest.test", "staff_reviewer");
        StaffLogin.MarkReplayAccount(LakeMfaReplaySameCookie);   // W8's two replay accounts: one CurrentCode each, or the test fails loudly
        StaffLogin.MarkReplayAccount(LakeMfaReplayFreshLogin);
        await using (var db = await OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("update staff_user set status = 'suspended' where id = @id", new { id = LakeSuspended.Id });
            await db.ExecuteAsync(
                "update staff_user set mfa_secret = null, mfa_enrolled_at = null where id = @id", new { id = LakeNoMfa.Id });
        }
        OtherViewer = await SeedStaffAsync(hasher, totp, OtherCityId, "viewer@othercity.test", "staff_viewer");
        BulkViewer = await SeedStaffAsync(hasher, totp, BulkCityId, "viewer@bulkcity.test", "staff_viewer");
    }

    public async Task DisposeAsync()
    {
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

    /// <summary>A staff account of its own, for a test that spends or inspects TOTP steps and must not share them.</summary>
    public async Task<StaffSeed> SeedLakeStaffAsync(string localPart, string role, bool replayAccount = false)
    {
        var seed = await SeedStaffAsync(Factory.Services.GetRequiredService<IPasswordHasher>(), Factory.Services.GetRequiredService<TotpService>(),
            LakeForestId, $"{localPart}@lakeforest.test", role);
        if (replayAccount) StaffLogin.MarkReplayAccount(seed);
        return seed;
    }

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

public sealed class PorticoApiFactory(string appConnectionString) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:App", appConnectionString);
        // The staff ceiling (60 a minute per member) is for real use. Hundreds of tests share a handful of staff
        // accounts, so the test host raises it; StaffRateLimitTests sets explicit values, and clears it to prove the default.
        builder.UseSetting("Limits:StaffRequestsPerMinute", "100000");
        builder.ConfigureTestServices(services =>
            services.AddSingleton<IEndpointModule, ProbeEndpoints>());
    }
}

[CollectionDefinition(Name)]
public sealed class PorticoCollection : ICollectionFixture<PorticoFixture>
{
    public const string Name = "portico";
}
