// Provisioning hands every staff account a FRESH TOTP secret on each run. A TOTP code is one-time (staff_user.mfa_last_used_step), and the step left
// over from a previous run belongs to a secret that no longer exists: kept, it can refuse the new secret's first code (a freshTotp that spent the NEXT
// step, then a re-provision inside the same 30 s, leaves a stored step above the new account's current one). So a re-run clears it, with the secret.
// tests/E2eProvision/Program.cs (the e2e accounts) does the same in its own upsert; artifacts/w4/totp-replay.1/scripts/e2e-run.sh proves that one against a served app.
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;
using Portico.E2eProvision;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class DemoProfileStepResetTests(PorticoFixture fx)
{
    [Fact]
    public async Task Provisioning_again_clears_the_spent_totp_step_with_the_old_secret()
    {
        var cs = await DemoDb.CreateAsync(fx, "portico_demo_step_t");
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        var keys = Directory.CreateTempSubdirectory("portico-demo-step-keys-");
        var totp = new TotpService(DataProtectionProvider.Create(keys, o => o.SetApplicationName("portico")));
        var hasher = new Argon2idPasswordHasher();

        await DemoProfile.RunAsync(conn, hasher, totp);
        var staff = await conn.ExecuteScalarAsync<long>("select count(*) from staff_user");
        Assert.True(staff > 0);
        await conn.ExecuteAsync("update staff_user set mfa_last_used_step = 99999999999");   // a step far ahead of any real clock: spent under the OLD secret
        Assert.Equal(staff, await conn.ExecuteScalarAsync<long>("select count(*) from staff_user where mfa_last_used_step = 99999999999"));

        await DemoProfile.RunAsync(conn, hasher, totp);                                       // re-run: every account gets a new secret

        Assert.Equal(0, await conn.ExecuteScalarAsync<long>("select count(*) from staff_user where mfa_last_used_step is not null"));
    }
}
