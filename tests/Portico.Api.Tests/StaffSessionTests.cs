// Staff sessions are server-side rows now: revocable, tenant-bound, expiring, and re-read on every request.
//
// NOT YET RUN: written while Docker was down (it needs the Testcontainers PostgreSQL).
using System.Net;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffSessionTests(PorticoFixture fx)
{
    private HttpClient Lake() => fx.ClientFor("lakeforest");

    private async Task<StaffSeed> NewStaffAsync(string role = "staff_viewer")
    {
        // A dedicated person per test, so revoking, suspending or ageing a session cannot touch another test.
        var hasher = fx.Factory.Services.GetService(typeof(Portico.Api.Infrastructure.Auth.IPasswordHasher)) as Portico.Api.Infrastructure.Auth.IPasswordHasher;
        var totp = (Portico.Api.Infrastructure.Auth.TotpService)fx.Factory.Services.GetService(typeof(Portico.Api.Infrastructure.Auth.TotpService))!;
        var secret = totp.GenerateSecret();
        var email = $"sess-{Guid.NewGuid():N}@lakeforest.test";
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@t, @email, @hash, 'Session Test', @role, @mfa, now()) returning id
            """, new { t = fx.LakeForestId, email, hash = hasher!.Hash(PorticoFixture.StaffPassword), role, mfa = totp.ProtectSecret(secret) });
        return new StaffSeed(id, fx.LakeForestId, email, secret);
    }

    [Fact]
    public async Task Staff_sign_in_sets_a_host_cookie_and_stores_only_its_hash()
    {
        var staff = await NewStaffAsync();
        var client = Lake();
        var (_, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);

        var verify = await StaffLogin.VerifyStepAsync(client, pending!, StaffLogin.CurrentCode(staff));

        Assert.Equal(HttpStatusCode.NoContent, verify.StatusCode);
        var setCookie = verify.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-portico-session="));
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);
        var cookie = BusinessLogin.SessionCookieName + "=" + setCookie.Split(';')[0][(BusinessLogin.SessionCookieName.Length + 1)..];
        await using var db = await fx.OpenPrivilegedAsync();
        var stored = await db.QuerySingleAsync<string>("select token_hash from app_session where staff_id = @id and revoked_at is null", new { id = staff.Id });
        Assert.Equal(BusinessLogin.HashOf(cookie), stored);
        Assert.DoesNotContain(cookie[(cookie.IndexOf('=') + 1)..], stored);
    }

    [Fact]
    public async Task Me_returns_the_role_read_from_the_database_on_every_request()
    {
        var staff = await NewStaffAsync("staff_viewer");
        var client = Lake();
        var cookie = await StaffLogin.SignInAsync(client, staff);

        var before = await StaffLogin.GetAsync(client, "/api/staff/me", cookie);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update staff_user set role = 'staff_admin' where id = @id", new { id = staff.Id });
        var after = await StaffLogin.GetAsync(client, "/api/staff/me", cookie);

        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using (var doc = JsonDocument.Parse(await before.Content.ReadAsStringAsync()))
        {
            Assert.Equal("staff_viewer", doc.RootElement.GetProperty("role").GetString());
            Assert.Equal("lakeforest", doc.RootElement.GetProperty("tenant").GetString());
            Assert.Equal(staff.Id, doc.RootElement.GetProperty("id").GetGuid());
        }
        using (var doc = JsonDocument.Parse(await after.Content.ReadAsStringAsync()))
            Assert.Equal("staff_admin", doc.RootElement.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Logout_revokes_a_staff_session_so_the_next_request_is_a_401()
    {
        var staff = await NewStaffAsync();
        var client = Lake();
        var cookie = await StaffLogin.SignInAsync(client, staff);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie)).StatusCode);

        var logout = await BusinessLogin.PostAsync(client, "/api/auth/staff/logout", null, cookie);
        var again = await BusinessLogin.PostAsync(client, "/api/auth/staff/logout", null, cookie);

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task A_revoked_session_is_dead_on_the_next_request_even_when_revoked_by_someone_else()
    {
        var staff = await NewStaffAsync();
        var client = Lake();
        var cookie = await StaffLogin.SignInAsync(client, staff);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update app_session set revoked_at = now() where staff_id = @id", new { id = staff.Id });

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie)).StatusCode);
    }

    [Theory]
    [InlineData("update app_session set issued_at = now() - interval '9 hours', expires_at = now() - interval '1 minute' where staff_id = @id")]
    [InlineData("update app_session set last_seen_at = now() - interval '31 minutes' where staff_id = @id")]
    [InlineData("update staff_user set status = 'suspended' where id = @id")]
    public async Task An_expired_idle_or_suspended_session_is_a_401(string change)
    {
        var staff = await NewStaffAsync();
        var client = Lake();
        var cookie = await StaffLogin.SignInAsync(client, staff);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync(change, new { id = staff.Id });

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task A_staff_session_is_valid_only_on_the_tenant_that_issued_it()
    {
        var staff = await NewStaffAsync();
        var cookie = await StaffLogin.SignInAsync(Lake(), staff);

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(fx.ClientFor("othercity"), "/api/staff/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task A_password_change_ends_every_older_staff_session()
    {
        var staff = await NewStaffAsync();
        var client = Lake();
        var cookie = await StaffLogin.SignInAsync(client, staff);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/me", cookie)).StatusCode);

        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update staff_user set password_changed_at = now() where id = @id", new { id = staff.Id });

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task The_pending_mfa_cookie_is_not_a_session()
    {
        var staff = await NewStaffAsync();
        var client = Lake();
        var (_, pending) = await StaffLogin.PasswordStepAsync(client, staff.Email, PorticoFixture.StaffPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/me", pending)).StatusCode);
    }

    [Fact]
    public async Task Sign_in_resets_the_counters_through_session_create_and_audits_the_staff_actor()
    {
        var staff = await NewStaffAsync();
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update staff_user set failed_logins = 4 where id = @id", new { id = staff.Id });
        await StaffLogin.SignInAsync(Lake(), staff);

        await using var check = await fx.OpenPrivilegedAsync();
        var (failed, last) = await check.QuerySingleAsync<(int, DateTime?)>("select failed_logins, last_login_at from staff_user where id = @id", new { id = staff.Id });
        Assert.Equal(0, failed);
        Assert.NotNull(last);
        Assert.Equal(1, await BusinessLogin.AuditCountAsync(fx, "auth.login_succeeded", staff.Id));
    }
}
