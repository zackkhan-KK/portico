// The claim flow over HTTP: a migrated record is bound to a business account, by a single-use token, with
// the account taken from the verified session (or created from the token) and NEVER named by the caller.
//
// NOT YET RUN: written while Docker was down (it needs the Testcontainers PostgreSQL).
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ClaimTests(PorticoFixture fx)
{
    private HttpClient Lake() => fx.ClientFor("lakeforest");
    private const string Verify = "/api/auth/business/claim/verify";
    private const string Complete = "/api/auth/business/claim/complete";
    private const string GoodPassword = "a brand new password 123";

    private async Task<Guid?> BoundAccountAsync(Guid businessId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid?>("select account_id from business where id = @businessId", new { businessId });
    }

    private async Task<DateTime?> ConsumedAsync(string token)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<DateTime?>("select consumed_at from claim_token where token_hash = @h", new { h = Portico.Api.Infrastructure.Auth.TokenHash.Of(token) });
    }

    [Fact]
    public async Task Verify_returns_the_business_name_and_whether_an_account_already_exists_without_consuming_the_token()
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Verify Me Bakery", BusinessLogin.NewEmail("owner"));

        var response = await BusinessLogin.PostAsync(Lake(), Verify, new { token = claim.Token });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Verify Me Bakery", doc.RootElement.GetProperty("legal_name").GetString());
        Assert.False(doc.RootElement.GetProperty("account_exists").GetBoolean());
        Assert.Null(await ConsumedAsync(claim.Token));
        Assert.Null(await BoundAccountAsync(claim.BusinessId));
    }

    [Fact]
    public async Task An_unknown_expired_and_retired_token_are_the_same_410()
    {
        var client = Lake();
        var expired = await fx.SeedClaimAsync(fx.LakeForestId, "Expired Co", BusinessLogin.NewEmail("owner"), lifetime: TimeSpan.FromHours(-1));
        var used = await fx.SeedClaimAsync(fx.LakeForestId, "Used Co", BusinessLogin.NewEmail("owner"));
        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.PostAsync(client, Complete, new { token = used.Token, password = GoodPassword })).StatusCode);

        var failedBefore = await ClaimFailedAsync("token_invalid");
        var bodies = new List<string>();
        foreach (var token in new[] { "no-such-token-at-all", expired.Token, used.Token })
        {
            var response = await BusinessLogin.PostAsync(client, Verify, new { token });
            Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
            Assert.Equal("claim_token_invalid", await BusinessLogin.ErrorCodeAsync(response));
            bodies.Add(await response.Content.ReadAsStringAsync());
        }
        Assert.Single(bodies.Distinct());
        // Exactly one claim.failed row per rejected token, each with the reason: a delta, not a lower bound.
        Assert.Equal(failedBefore + 3, await ClaimFailedAsync("token_invalid"));
    }

    private async Task<long> ClaimFailedAsync(string reason)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'claim.failed' and after->>'reason' = @reason",
            new { t = fx.LakeForestId, reason });
    }

    [Fact]
    public void The_log_capture_sees_every_level_so_a_secret_in_a_debug_or_trace_line_could_not_hide()
    {
        // The "never logged" assertions are only worth anything if the capture would SEE a line at the lowest levels.
        using var factory = new PorticoApiFactory(fx.AppConnectionString);
        using var client = factory.CreateClient();   // starts the host
        var probe = "probe-" + Guid.NewGuid().ToString("N");
        var logger = factory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("probe");
        logger.LogTrace("trace {Probe}", probe + "-trace");
        logger.LogDebug("debug {Probe}", probe + "-debug");

        var captured = string.Join("\n", factory.CapturedLogs());
        Assert.Contains(probe + "-trace", captured);
        Assert.Contains(probe + "-debug", captured);
    }

    [Fact]
    public async Task The_claim_token_is_never_written_to_the_log_and_the_claim_responses_are_not_cacheable_or_referrable()
    {
        using var factory = new PorticoApiFactory(fx.AppConnectionString);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });
        var good = await fx.SeedClaimAsync(fx.LakeForestId, "Quiet Logs Co", BusinessLogin.NewEmail("owner"));
        var bad = "bad-token-" + Guid.NewGuid().ToString("N");

        var responses = new List<HttpResponseMessage>
        {
            await BusinessLogin.PostAsync(client, Verify, new { token = good.Token }),
            await BusinessLogin.PostAsync(client, Verify, new { token = bad }),
            await BusinessLogin.PostAsync(client, Complete, new { token = bad, password = GoodPassword }),
            await BusinessLogin.PostAsync(client, Complete, new { token = good.Token, password = GoodPassword }),
        };

        foreach (var response in responses)
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.True(response.Headers.TryGetValues("Referrer-Policy", out var policy) && policy.Single() == "no-referrer");
        }
        var log = string.Join("\n", factory.CapturedLogs());
        Assert.NotEmpty(log);   // the capture works: the host did log something
        foreach (var secret in new[] { good.Token, bad, Uri.EscapeDataString(good.Token), Portico.Api.Infrastructure.Auth.TokenHash.Of(good.Token) })
            Assert.DoesNotContain(secret, log);
    }

    [Fact]
    public async Task Complete_without_a_session_creates_the_account_from_the_token_binds_the_business_and_signs_in()
    {
        var email = BusinessLogin.NewEmail("owner");
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Complete Me Co", email);
        var client = Lake();

        var response = await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token, password = GoodPassword });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = StaffLogin.CookieHeader(response);
        Assert.StartsWith(BusinessLogin.SessionCookieName + "=", cookie);
        var accountId = await BoundAccountAsync(claim.BusinessId);
        Assert.NotNull(accountId);
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            var (accountEmail, status, verified) = await db.QuerySingleAsync<(string, string, bool)>(
                "select email::text, status, email_verified_at is not null from business_account where id = @id", new { id = accountId });
            Assert.Equal(email, accountEmail);
            Assert.Equal("active", status);
            Assert.True(verified);
            var actor = await db.QuerySingleAsync<(string, Guid?)>(
                "select actor_type, actor_id from audit_event where tenant_id = @t and action = 'claim.consumed' and entity_id = @b",
                new { t = fx.LakeForestId, b = claim.BusinessId });
            Assert.Equal(("business", accountId), actor);
        }
        Assert.NotNull(await ConsumedAsync(claim.Token));

        // The session it set works, and so does the password.
        var me = await StaffLogin.GetAsync(client, "/api/business/me", cookie);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Contains("Complete Me Co", await me.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.LoginAsync(client, email, GoodPassword)).Response.StatusCode);
    }

    [Fact]
    public async Task The_claim_link_is_single_use()
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Once Only Co", BusinessLogin.NewEmail("owner"));
        var client = Lake();

        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token, password = GoodPassword })).StatusCode);
        var second = await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token, password = GoodPassword });
        var verify = await BusinessLogin.PostAsync(client, Verify, new { token = claim.Token });

        Assert.Equal(HttpStatusCode.Gone, second.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, verify.StatusCode);
    }

    [Fact]
    public async Task The_live_exploit_naming_an_account_in_the_request_is_a_400_and_binds_nothing()
    {
        // 004's claim_business bound whatever account the caller passed and audited it as the actor.
        // Logged in as A, sending B's id must neither bind B nor write an audit row naming B.
        var a = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("a"));
        var b = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("b"));
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Exploit Co", BusinessLogin.NewEmail("owner"));
        var client = Lake();
        var cookieA = await BusinessLogin.SignInAsync(client, a);

        var raw = new StringContent($"{{\"token\":\"{claim.Token}\",\"account_id\":\"{b.Id}\"}}", Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, Complete) { Content = raw };
        request.Headers.Add("Cookie", cookieA);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await BusinessLogin.ErrorCodeAsync(response));
        Assert.Null(await BoundAccountAsync(claim.BusinessId));
        Assert.Null(await ConsumedAsync(claim.Token));
        Assert.Equal(0, await BusinessLogin.AuditCountAsync(fx, "claim.consumed", b.Id));
    }

    [Fact]
    public async Task A_signed_in_business_binds_its_own_account_and_the_audit_row_names_it()
    {
        var email = BusinessLogin.NewEmail("signedin");
        var owner = await fx.SeedBusinessAccountAsync(fx.LakeForestId, email);
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Signed In Co", email);   // invited at the account's own address
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, owner);

        var response = await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token }, cookie);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(owner.Id, await BoundAccountAsync(claim.BusinessId));
        Assert.Equal(1, await BusinessLogin.AuditCountAsync(fx, "claim.consumed", owner.Id));
        Assert.False(response.Headers.Contains("Set-Cookie"));   // it already had a session
    }

    [Fact]
    public async Task A_leaked_link_in_the_hands_of_another_verified_account_is_a_410_and_binds_nothing()
    {
        // The invitation was issued to owner@; the person holding the link is signed in as someone else.
        var thief = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("thief"));
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Leaked Co", BusinessLogin.NewEmail("owner"));
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, thief);

        var response = await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token }, cookie);

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Equal("claim_token_invalid", await BusinessLogin.ErrorCodeAsync(response));
        Assert.Null(await BoundAccountAsync(claim.BusinessId));
        Assert.Null(await ConsumedAsync(claim.Token));
        Assert.Equal(0, await BusinessLogin.AuditCountAsync(fx, "claim.consumed", thief.Id));
    }

    [Fact]
    public async Task An_old_link_after_the_contact_email_changed_is_a_410_for_verify_and_complete_and_the_token_is_burned()
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Moved Address Co", BusinessLogin.NewEmail("owner"));
        var client = Lake();
        Assert.Equal(HttpStatusCode.OK, (await BusinessLogin.PostAsync(client, Verify, new { token = claim.Token })).StatusCode);

        // The record's address changes (with the tenant in the session, as the application always has it, so the
        // trigger's own policy admits the burn).
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await using var tx = await db.BeginTransactionAsync();
            await db.ExecuteAsync("select set_config('app.tenant_id', @t, true)", new { t = fx.LakeForestId.ToString() }, tx);
            await db.ExecuteAsync("update business set contact_email = @e where id = @id",
                new { e = BusinessLogin.NewEmail("new-owner"), id = claim.BusinessId }, tx);
            await tx.CommitAsync();
        }

        var verify = await BusinessLogin.PostAsync(client, Verify, new { token = claim.Token });
        var complete = await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token, password = GoodPassword });

        Assert.Equal(HttpStatusCode.Gone, verify.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, complete.StatusCode);
        Assert.NotNull(await ConsumedAsync(claim.Token));   // burned by the trigger, not merely refused
        Assert.Null(await BoundAccountAsync(claim.BusinessId));
    }

    [Fact]
    public async Task When_an_account_already_exists_for_the_invited_email_the_owner_must_sign_in_first()
    {
        var email = BusinessLogin.NewEmail("existing");
        var existing = await fx.SeedBusinessAccountAsync(fx.LakeForestId, email);
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Existing Account Co", email);
        var client = Lake();

        var verify = await BusinessLogin.PostAsync(client, Verify, new { token = claim.Token });
        var anonymous = await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token, password = GoodPassword });

        using (var doc = JsonDocument.Parse(await verify.Content.ReadAsStringAsync()))
            Assert.True(doc.RootElement.GetProperty("account_exists").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("sign_in_required", await BusinessLogin.ErrorCodeAsync(anonymous));
        Assert.Null(await BoundAccountAsync(claim.BusinessId));

        var cookie = await BusinessLogin.SignInAsync(client, existing);
        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token }, cookie)).StatusCode);
        Assert.Equal(existing.Id, await BoundAccountAsync(claim.BusinessId));
    }

    [Fact]
    public async Task A_bad_token_is_a_410_for_everyone_including_a_signed_in_business()
    {
        var owner = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("signedin"));
        var client = Lake();
        var cookie = await BusinessLogin.SignInAsync(client, owner);

        var anonymous = await BusinessLogin.PostAsync(client, Complete, new { token = "not-a-token", password = GoodPassword });
        var signedIn = await BusinessLogin.PostAsync(client, Complete, new { token = "not-a-token" }, cookie);

        Assert.Equal(HttpStatusCode.Gone, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, signedIn.StatusCode);
        Assert.Equal(await anonymous.Content.ReadAsStringAsync(), await signedIn.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    public async Task A_missing_or_short_password_is_a_400_and_does_not_burn_the_token(string password)
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Weak Password Co", BusinessLogin.NewEmail("owner"));

        var response = await BusinessLogin.PostAsync(Lake(), Complete, new { token = claim.Token, password });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("password", await response.Content.ReadAsStringAsync());
        Assert.Null(await ConsumedAsync(claim.Token));
        Assert.Null(await BoundAccountAsync(claim.BusinessId));
    }

    [Fact]
    public async Task A_token_from_another_tenant_is_a_410()
    {
        var claim = await fx.SeedClaimAsync(fx.OtherCityId, "Other City Co", "owner@othercity-claim.test");

        var response = await BusinessLogin.PostAsync(Lake(), Verify, new { token = claim.Token });

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    [Fact]
    public async Task Parallel_completes_of_one_token_bind_exactly_once()
    {
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Race Co", BusinessLogin.NewEmail("owner"));
        var client = Lake();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            (await BusinessLogin.PostAsync(client, Complete, new { token = claim.Token, password = GoodPassword })).StatusCode));

        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.NoContent));
        Assert.All(statuses.Where(s => s != HttpStatusCode.NoContent), s => Assert.True(s is HttpStatusCode.Gone or HttpStatusCode.Unauthorized));
        Assert.NotNull(await BoundAccountAsync(claim.BusinessId));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from business_account where tenant_id = @t and email = @e::citext", new { t = fx.LakeForestId, e = claim.ContactEmail }));
    }
}
