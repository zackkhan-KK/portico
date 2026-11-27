// POST /api/staff/businesses/{id}/claim-invitations
//   reviewer or admin only; runs on the portico_auth connection (token_issue is executable by that role alone);
//   the 202 carries the expiry and NOTHING else: the raw token goes to the mailer's outbox and nowhere else;
//   the message goes to the address token_issue BOUND, never one the endpoint read separately.
using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffClaimInvitationTests(PorticoFixture fx)
{
    private static string Path(Guid businessId) => $"/api/staff/businesses/{businessId}/claim-invitations";

    private static HttpClient Client(PorticoApiFactory factory) =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });

    private static string TokenFrom(JsonElement message)
    {
        var text = message.GetProperty("text").GetString()!;
        var link = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(link).Query);
        return query["token"]!;
    }

    private async Task<(long Open, long Total)> TokensAsync(Guid businessId)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.QuerySingleAsync<(long, long)>(
            "select count(*) filter (where consumed_at is null), count(*) from claim_token where business_id = @businessId", new { businessId });
    }

    [Theory]
    [InlineData("reviewer")]
    [InlineData("admin")]
    public async Task A_reviewer_or_admin_gets_202_with_only_an_expiry_and_the_mail_names_the_bound_address(string who)
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var email = BusinessLogin.NewEmail("owner");
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, $"Invite Me {who} Bakery", email);
        var cookie = await StaffLogin.SignInAsync(client, who == "admin" ? fx.LakeAdmin : fx.LakeReviewer);

        var response = await BusinessLogin.PostAsync(client, Path(business), null, cookie);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(["expires_at"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        var expires = doc.RootElement.GetProperty("expires_at").GetDateTimeOffset();
        Assert.InRange(expires, DateTimeOffset.UtcNow.AddHours(23), DateTimeOffset.UtcNow.AddHours(25));

        var message = Assert.Single(host.Outbox());
        Assert.Equal(email, message.GetProperty("to").GetString());
        Assert.Contains($"Invite Me {who} Bakery", message.GetProperty("subject").GetString());
        var token = TokenFrom(message);
        await using var db = await fx.OpenPrivilegedAsync();
        var (recipient, hash) = await db.QuerySingleAsync<(string, string)>(
            "select recipient_email::text, token_hash from claim_token where business_id = @business and consumed_at is null", new { business });
        Assert.Equal(email, recipient);                       // the mail went to the address the token is bound to
        Assert.Equal(TokenHash.Of(token), hash);              // and the link in it is the token whose hash is stored
        Assert.DoesNotContain(token, body);                   // never in the response
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'claim.invited' and entity_id = @business and (after->>'invited_by_staff_id') = @staff",
            new { t = fx.LakeForestId, business, staff = (who == "admin" ? fx.LakeAdmin : fx.LakeReviewer).Id.ToString() }));
    }

    [Fact]
    public async Task The_outbox_is_one_json_file_per_message_with_exactly_the_documented_fields()
    {
        // The format W6 reads in the F2 e2e (documented in the header of ClaimInvitationEndpoints.cs). Changing it is a contract change.
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var email = BusinessLogin.NewEmail("owner");
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Outbox Format Bakery", email);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await BusinessLogin.PostAsync(client, Path(business), null, cookie);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var accepted = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var file = Assert.Single(Directory.GetFiles(host.OutboxPath));
        Assert.Matches(@"^\d{8}T\d{9}-[0-9a-f]{32}\.json$", System.IO.Path.GetFileName(file));
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        var message = doc.RootElement;
        Assert.Equal(["to", "subject", "text", "tenant", "business_id", "expires_at", "queued_at"],
            message.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.All(message.EnumerateObject(), p => Assert.Equal(JsonValueKind.String, p.Value.ValueKind));
        Assert.Equal(email, message.GetProperty("to").GetString());
        Assert.Equal("Claim your business record: Outbox Format Bakery", message.GetProperty("subject").GetString());
        Assert.Equal("lakeforest", message.GetProperty("tenant").GetString());
        Assert.Equal(business, message.GetProperty("business_id").GetGuid());
        Assert.Equal(accepted.RootElement.GetProperty("expires_at").GetDateTimeOffset(), message.GetProperty("expires_at").GetDateTimeOffset());
        Assert.InRange(message.GetProperty("queued_at").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddSeconds(5));
        var link = message.GetProperty("text").GetString()!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        Assert.Matches(@"^https://lakeforest\.portico\.test/account/claim\?token=[A-Za-z0-9_-]{43}$", link);
    }

    [Fact]
    public async Task A_viewer_is_403_a_stranger_is_401_and_neither_creates_a_token_or_a_message()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Nobody Invited Co", BusinessLogin.NewEmail("owner"));
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("acct"));
        var (_, businessCookie) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.Forbidden, (await BusinessLogin.PostAsync(client, Path(business), null, viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, Path(business), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, Path(business), null, businessCookie)).StatusCode);

        Assert.Equal((0, 0), await TokensAsync(business));
        Assert.Empty(host.Outbox());
    }

    [Fact]
    public async Task A_pending_mfa_cookie_is_401_and_creates_no_token_and_no_message()
    {
        // Review W1.1c round 1, blocker 3. The password step alone mints a pending-MFA cookie: it proves the password, not the person.
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Pending Mfa Co", BusinessLogin.NewEmail("owner"));
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeAdmin.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);

        var response = await BusinessLogin.PostAsync(client, Path(business), null, pending);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal((0, 0), await TokensAsync(business));
        Assert.Empty(host.Outbox());

        // The same admin, fully signed in, is accepted: the 401 above is about the cookie, not the person or the business.
        var full = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, full)).StatusCode);
    }

    [Fact]
    public async Task A_staff_admin_cookie_from_another_tenant_is_401_against_a_lakeforest_business_and_creates_nothing()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var lake = Client(host);
        var other = host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://othercity.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
        });
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Cross Tenant Co", BusinessLogin.NewEmail("owner"));
        var otherAdmin = await StaffLogin.SignInAsync(other, fx.OtherAdmin);   // a real admin, with a real session, in ANOTHER city

        // The role is sufficient (admin) and the session is valid, but not here.
        var replayed = await BusinessLogin.PostAsync(lake, Path(business), null, otherAdmin);

        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        Assert.Equal((0, 0), await TokensAsync(business));
        Assert.Empty(host.Outbox());

        // Control: the same cookie works where it belongs, so the 401 is the tenant, not a dead session.
        var ownBusiness = await fx.SeedBusinessAsync(fx.OtherCityId, "Own City Co", BusinessLogin.NewEmail("owner"));
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(other, Path(ownBusiness), null, otherAdmin)).StatusCode);
    }

    [Fact]
    public async Task Not_found_claimed_without_an_address_and_another_tenants_business_are_the_same_404()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        // The control: a good business IS invitable here, so the 404s below come from the endpoint, not from a missing route.
        var good = await fx.SeedBusinessAsync(fx.LakeForestId, "Control Co", BusinessLogin.NewEmail("owner0"));
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(good), null, cookie)).StatusCode);
        var sentBefore = host.Outbox().Count;
        var claimed = await fx.SeedBusinessAsync(fx.LakeForestId, "Already Claimed Co", BusinessLogin.NewEmail("owner"));
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("owner2"));
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update business set account_id = @a where id = @b", new { a = account.Id, b = claimed });
        var noEmail = await fx.SeedBusinessAsync(fx.LakeForestId, "No Address Co", null);
        var foreign = await fx.SeedBusinessAsync(fx.OtherCityId, "Other City Co", BusinessLogin.NewEmail("owner3"));

        var cases = new (string Name, string Path)[]
        {
            ("an unknown id", Path(Guid.NewGuid())),
            ("an id that is not a guid", "/api/staff/businesses/not-a-guid/claim-invitations"),
            ("an already claimed business", Path(claimed)),
            ("a business with no contact email", Path(noEmail)),
            ("another tenant's business", Path(foreign)),
        };
        var bodies = new List<string>();
        foreach (var (name, path) in cases)
        {
            var response = await BusinessLogin.PostAsync(client, path, null, cookie);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{name}: expected 404, got {(int)response.StatusCode}");
            bodies.Add(await response.Content.ReadAsStringAsync());
        }
        Assert.Single(bodies.Distinct());                 // not an oracle for which of the reasons applied
        Assert.Equal((0, 0), await TokensAsync(claimed)); // the claimed business gained no token (and its owner was not mailed)
        Assert.Equal(sentBefore, host.Outbox().Count);    // none of them sent anything
        Assert.Equal((0, 0), await TokensAsync(foreign));
        Assert.Equal((0, 0), await TokensAsync(noEmail));
    }

    [Fact]
    public async Task A_second_invitation_retires_the_first_and_only_the_newest_link_works()
    {
        // The cooldown (InvitationThrottleTests) is off here: this test is about what a SECOND invitation does when one is allowed.
        using var host = new PorticoApiFactory(fx.AppConnectionString, new Dictionary<string, string> { ["Invitations:PerBusinessCooldownSeconds"] = "0" });
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Twice Invited Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);

        var messages = host.Outbox();
        Assert.Equal(2, messages.Count);
        var first = TokenFrom(messages[0]);
        var second = TokenFrom(messages[1]);
        Assert.NotEqual(first, second);
        Assert.Equal((1, 2), await TokensAsync(business));
        Assert.Equal(HttpStatusCode.Gone, (await BusinessLogin.PostAsync(client, "/api/auth/business/claim/verify", new { token = first })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await BusinessLogin.PostAsync(client, "/api/auth/business/claim/verify", new { token = second })).StatusCode);
    }

    [Fact]
    public async Task The_raw_token_exists_only_in_the_outbox_not_in_the_log_the_audit_trail_or_the_database()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Quiet Invite Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await BusinessLogin.PostAsync(client, Path(business), null, cookie);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var token = TokenFrom(Assert.Single(host.Outbox()));

        var log = string.Join("\n", host.CapturedLogs());
        Assert.NotEmpty(log);
        foreach (var secret in new[] { token, Uri.EscapeDataString(token), TokenHash.Of(token) })
            Assert.DoesNotContain(secret, log);
        Assert.False(response.Headers.TryGetValues("Location", out _));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        await using var db = await fx.OpenPrivilegedAsync();
        // The database holds the HASH only, and no audit row carries the token or its hash.
        Assert.Equal(0, await db.ExecuteScalarAsync<long>(
            "select count(*) from claim_token where token_hash = @token or recipient_email::text = @token", new { token }));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and (coalesce(after::text, '') like '%' || @token || '%' or coalesce(after::text, '') like '%' || @hash || '%' or coalesce(before::text, '') like '%' || @token || '%')",
            new { t = fx.LakeForestId, token, hash = TokenHash.Of(token) }));
    }

    private sealed class FailingMailer : IClaimMailer
    {
        public Task SendAsync(ClaimInvitationMessage message, CancellationToken ct) => throw new IOException("the mail system is down");
    }

    [Fact]
    public async Task A_mailer_that_fails_is_a_500_and_no_invitation_is_left_behind()
    {
        using var host = new PorticoApiFactory(fx.AppConnectionString)
        {
            ExtraServices = services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(IClaimMailer)).ToList()) services.Remove(d);
                services.AddSingleton<IClaimMailer, FailingMailer>();
            },
        };
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Mail Down Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await BusinessLogin.PostAsync(client, Path(business), null, cookie);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal((0, 0), await TokensAsync(business));   // rolled back: nobody was told a link exists that was never sent
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'claim.invited' and entity_id = @business", new { t = fx.LakeForestId, business }));
    }

    [Fact]
    public async Task The_host_resolves_exactly_one_claim_mailer_and_it_is_the_file_outbox()
    {
        // The architecture rules (ArchitectureTests) forbid any other IClaimMailer implementation; this proves the wiring end to end.
        using var host = new PorticoApiFactory(fx.AppConnectionString);
        var mailers = host.Services.GetServices<IClaimMailer>().ToList();
        Assert.Single(mailers);
        Assert.IsType<FileOutboxClaimMailer>(mailers[0]);
        await Task.CompletedTask;
    }

    /// <summary>Between token_issue and the commit (the mail is sent there) it asks the server which login the connection holding that call is.</summary>
    private sealed class WhoIssuedMailer(PorticoFixture fx, string application) : IClaimMailer
    {
        public List<string> Logins { get; } = [];

        public async Task SendAsync(ClaimInvitationMessage message, CancellationToken ct)
        {
            await using var db = await fx.OpenPrivilegedAsync();
            Logins.AddRange(await db.QueryAsync<string>(
                "select usename::text from pg_stat_activity where application_name = @application and pid <> pg_backend_pid() " +
                "and state = 'idle in transaction' and query like '%from token_issue(%'", new { application }));
        }
    }

    [Fact]
    public async Task The_token_is_issued_on_a_portico_auth_connection_and_not_a_portico_app_one()
    {
        // token_issue is executable by portico_auth alone (990's pin), so a portico_app connection could not have issued it; this checks
        // it from the server's side too: at the moment the mail is sent, the one connection sitting on that call logged in as portico_auth.
        var application = "w11c-who-" + Guid.NewGuid().ToString("N")[..12];
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(fx.AppConnectionString) { ApplicationName = application }.ConnectionString;
        var who = new WhoIssuedMailer(fx, application);
        using var host = new PorticoApiFactory(cs)
        {
            ExtraServices = services =>
            {
                services.Remove(services.Single(d => d.ServiceType == typeof(IClaimMailer)));
                services.AddSingleton<IClaimMailer>(who);
            },
        };
        var client = Client(host);
        var business = await fx.SeedBusinessAsync(fx.LakeForestId, "Who Issued Co", BusinessLogin.NewEmail("owner"));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, Path(business), null, cookie)).StatusCode);

        Assert.Equal(["portico_auth"], who.Logins);
    }
}
