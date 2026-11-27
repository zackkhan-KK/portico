// Business sign-in, sessions and their revocation, over HTTP, against the real migrations.
//
// NOT YET RUN: written while Docker was down (it needs the Testcontainers PostgreSQL).
using System.Net;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class BusinessAuthTests(PorticoFixture fx)
{
    private HttpClient Lake() => fx.ClientFor("lakeforest");

    [Fact]
    public async Task Sign_in_sets_a_host_cookie_and_me_returns_the_account_and_its_businesses()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail(), legalName: "Me Test Coffee LLC");
        var client = Lake();

        var (response, cookie) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-portico-session=", setCookie);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);

        var me = await StaffLogin.GetAsync(client, "/api/business/me", cookie);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        using var doc = JsonDocument.Parse(await me.Content.ReadAsStringAsync());
        Assert.Equal(account.Email, doc.RootElement.GetProperty("account").GetProperty("email").GetString());
        Assert.Equal(account.Id, doc.RootElement.GetProperty("account").GetProperty("id").GetGuid());
        Assert.Equal("Me Test Coffee LLC", doc.RootElement.GetProperty("businesses")[0].GetProperty("legal_name").GetString());
    }

    [Fact]
    public async Task The_cookie_value_is_not_what_the_database_stores()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var cookie = await BusinessLogin.SignInAsync(Lake(), account);

        await using var db = await fx.OpenPrivilegedAsync();
        var stored = await db.QuerySingleAsync<string>("select token_hash from app_session where account_id = @id and revoked_at is null", new { id = account.Id });

        Assert.Matches("^[0-9a-f]{64}$", stored);
        Assert.DoesNotContain(cookie[(cookie.IndexOf('=') + 1)..], stored);
        Assert.Equal(BusinessLogin.HashOf(cookie), stored);
    }

    [Fact]
    public async Task Unknown_account_and_wrong_password_get_identical_responses_and_no_cookie()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var client = Lake();

        var (unknown, unknownCookie) = await BusinessLogin.LoginAsync(client, BusinessLogin.NewEmail("nobody"), "whatever password 1");
        var (wrong, wrongCookie) = await BusinessLogin.LoginAsync(client, account.Email, "wrong password entirely");

        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(unknown.StatusCode, wrong.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await wrong.Content.ReadAsStringAsync());
        Assert.Null(unknownCookie);
        Assert.Null(wrongCookie);
        Assert.False(wrong.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task A_suspended_account_gets_the_wrong_password_response_even_with_the_right_password()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail(), status: "suspended");
        var client = Lake();
        var (reference, _) = await BusinessLogin.LoginAsync(client, BusinessLogin.NewEmail("nobody"), "x");

        var (response, cookie) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(await reference.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        Assert.Null(cookie);
    }

    [Fact]
    public async Task An_unverified_account_gets_403_only_after_the_correct_password()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail(), status: "pending", verified: false);
        var client = Lake();

        var (wrong, _) = await BusinessLogin.LoginAsync(client, account.Email, "wrong password entirely");
        var (right, cookie) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, right.StatusCode);
        Assert.Equal("email_not_verified", await BusinessLogin.ErrorCodeAsync(right));
        Assert.Null(cookie);
    }

    [Fact]
    public async Task Ten_wrong_passwords_lock_the_account_even_against_the_right_password()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("lock"));
        var client = Lake();
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.LoginAsync(client, account.Email, $"wrong {i}")).Response.StatusCode);

        var (response, cookie) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(cookie);
        await using var db = await fx.OpenPrivilegedAsync();
        var (failed, lockedUntil) = await db.QuerySingleAsync<(int, DateTime?)>("select failed_logins, locked_until from business_account where id = @id", new { id = account.Id });
        Assert.Equal(10, failed);
        Assert.NotNull(lockedUntil);
    }

    [Fact]
    public async Task A_parallel_burst_of_wrong_passwords_gets_exactly_ten_guesses_then_the_account_is_locked()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("burst"));
        var client = Lake();
        const int burst = 30;

        var statuses = await Task.WhenAll(Enumerable.Range(0, burst).Select(async i =>
            (await BusinessLogin.LoginAsync(client, account.Email, $"wrong {i}")).Response.StatusCode));
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Unauthorized, s));

        await using var db = await fx.OpenPrivilegedAsync();
        var failed = await db.ExecuteScalarAsync<int>("select failed_logins from business_account where id = @id", new { id = account.Id });
        var hash = AuthAuditQueries.EmailHash(account.Email);
        long Count(string reason) => db.ExecuteScalar<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'auth.login_failed' and after->>'email_hash' = @h and after->>'reason' = @r",
            new { t = fx.LakeForestId, h = hash, r = reason });
        Assert.Equal(10, failed);
        // The argon2 hash runs OUTSIDE the lock, so every queued attempt waits only for short database work and none
        // times out: ten guesses are evaluated, the other twenty meet an already-locked account. Exactly.
        Assert.Equal(10, Count("wrong_password"));
        Assert.Equal(20, Count("locked"));
        Assert.Equal(0, Count("lock_timeout"));
        // auth.locked is written by record_business_login_failure itself (migration 010), keyed by the account, exactly once.
        Assert.Equal(1, db.ExecuteScalar<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'auth.locked' and entity_type = 'business_account' and entity_id = @id",
            new { t = fx.LakeForestId, id = account.Id }));
    }

    [Fact]
    public async Task Logout_revokes_the_session_at_once_and_is_idempotent()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, account);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", cookie)).StatusCode);

        var out1 = await BusinessLogin.PostAsync(client, "/api/auth/business/logout", null, cookie);
        var out2 = await BusinessLogin.PostAsync(client, "/api/auth/business/logout", null, cookie);
        var out3 = await BusinessLogin.PostAsync(client, "/api/auth/business/logout", null);   // no cookie at all

        Assert.Equal(HttpStatusCode.NoContent, out1.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, out2.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, out3.StatusCode);
        // The replayed cookie is dead, on the very next request.
        var replay = await StaffLogin.GetAsync(client, "/api/business/me", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.NotNull(await db.ExecuteScalarAsync<DateTime?>("select revoked_at from app_session where token_hash = @h", new { h = BusinessLogin.HashOf(cookie) }));
    }

    [Fact]
    public async Task Forged_junk_and_foreign_cookies_never_reach_a_business_or_staff_endpoint()
    {
        var client = Lake();
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var businessCookie = await BusinessLogin.SignInAsync(client, account);
        var staffCookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        // Made-up values, including ones that look like a real token's shape.
        foreach (var junk in new[] { "x", new string('a', 43), account.Id.ToString("N"), new string('a', 500) })
            Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", $"{BusinessLogin.SessionCookieName}={junk}")).StatusCode);

        // The identity settings are not inputs: a header, a query string and a cookie cannot name an actor.
        using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/business/me?account_id={account.Id}&app.account_id={account.Id}&actor_type=business"))
        {
            request.Headers.Add("X-Account-Id", account.Id.ToString());
            request.Headers.Add("X-Actor-Type", "business");
            request.Headers.Add("Cookie", $"app.account_id={account.Id}; app.actor_type=business");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
        }

        // One audience per cookie: a staff session is not a business session, and the reverse.
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", staffCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/businesses", businessCookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/staff/me", businessCookie)).StatusCode);
    }

    [Fact]
    public async Task A_session_is_valid_only_on_the_tenant_that_issued_it()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var cookie = await BusinessLogin.SignInAsync(Lake(), account);

        var elsewhere = await StaffLogin.GetAsync(fx.ClientFor("othercity"), "/api/business/me", cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, elsewhere.StatusCode);
    }

    [Theory]
    [InlineData("update app_session set issued_at = now() - interval '9 hours', expires_at = now() - interval '1 minute' where token_hash = @h")]
    [InlineData("update app_session set last_seen_at = now() - interval '31 minutes' where token_hash = @h")]
    [InlineData("update app_session set revoked_at = now() where token_hash = @h")]
    [InlineData("update business_account set status = 'suspended' where id = (select account_id from app_session where token_hash = @h)")]
    public async Task A_session_that_expired_idled_was_revoked_or_whose_owner_is_suspended_is_a_401_on_the_next_request(string age)
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, account);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", cookie)).StatusCode);

        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync(age, new { h = BusinessLogin.HashOf(cookie) });

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", cookie)).StatusCode);
    }

    [Fact]
    public async Task Sign_in_and_logout_are_audited_under_the_business_actor()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, account);
        await BusinessLogin.PostAsync(client, "/api/auth/business/logout", null, cookie);

        Assert.Equal(1, await BusinessLogin.AuditCountAsync(fx, "auth.login_succeeded", account.Id));
        await using var db = await fx.OpenPrivilegedAsync();
        var actorType = await db.ExecuteScalarAsync<string>(
            "select actor_type from audit_event where tenant_id = @t and action = 'auth.login_succeeded' and actor_id = @id", new { t = fx.LakeForestId, id = account.Id });
        Assert.Equal("business", actorType);
    }

    [Fact]
    public async Task A_fresh_sign_in_revokes_the_session_the_browser_presented()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var client = Lake();
        var first = await BusinessLogin.SignInAsync(client, account);

        var response = await BusinessLogin.PostAsync(client, "/api/auth/business/login",
            new { email = account.Email, password = PorticoFixture.BusinessPassword }, first);
        var second = StaffLogin.CookieHeader(response);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", second)).StatusCode);
    }

    [Fact]
    public async Task A_password_change_ends_every_older_session()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail());
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, account);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", cookie)).StatusCode);

        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update business_account set password_changed_at = now() where id = @id", new { id = account.Id });

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", cookie)).StatusCode);
        var fresh = await BusinessLogin.SignInAsync(client, account);   // a session issued after the change is fine
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", fresh)).StatusCode);
    }

    [Fact]
    public async Task A_sign_in_that_waits_more_than_three_seconds_behind_another_attempt_is_the_ordinary_401_and_is_audited()
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("contended"));
        var client = Lake();
        var (reference, _) = await BusinessLogin.LoginAsync(client, account.Email, "not the password");
        var referenceBody = await reference.Content.ReadAsStringAsync();
        var timeoutsBefore = await AuthAuditQueries.CountAsync(fx, "auth.login_failed", account.Email, "lock_timeout");

        // Hold the per-account advisory lock (begin_business_login's key) from another connection.
        await using var blocker = await fx.OpenPrivilegedAsync();
        await using var tx = await blocker.BeginTransactionAsync();
        await blocker.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended(@key, 0))",
            new { key = $"business:{fx.LakeForestId}:{account.Email.ToLowerInvariant()}" }, tx);
        System.Diagnostics.Stopwatch clock;
        HttpResponseMessage response;
        try
        {
            clock = System.Diagnostics.Stopwatch.StartNew();
            response = (await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword)).Response;
            clock.Stop();
        }
        finally { await tx.RollbackAsync(); }

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(referenceBody, await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(9));
        // Unlike staff sign-in (a later slice), the business sign-in audits the timeout.
        Assert.Equal(timeoutsBefore + 1, await AuthAuditQueries.CountAsync(fx, "auth.login_failed", account.Email, "lock_timeout"));
    }

    [Fact]
    public async Task The_sign_in_body_must_be_json_with_only_the_known_members()
    {
        var client = Lake();

        var extra = await client.PostAsync("/api/auth/business/login", new StringContent("{\"email\":\"a@b.test\",\"password\":\"x\",\"account_id\":\"" + Guid.NewGuid() + "\"}", System.Text.Encoding.UTF8, "application/json"));
        var plain = await client.PostAsync("/api/auth/business/login", new StringContent("not json", System.Text.Encoding.UTF8, "text/plain"));
        var (reference, _) = await BusinessLogin.LoginAsync(client, BusinessLogin.NewEmail("nobody"), "x");

        // Sign-in treats every unusable body like a bad credential: the same 401, never a 500.
        Assert.Equal(HttpStatusCode.Unauthorized, extra.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, plain.StatusCode);
        Assert.Equal(await reference.Content.ReadAsStringAsync(), await plain.Content.ReadAsStringAsync());
    }
}
