// PILOT-READINESS gap 25: a business owner who forgot the password, staff-assisted (docs/design/gap25-business-password-reset.md,
// docs/design/surface-password-reset.md).
//
//   POST /api/staff/businesses/{id}/password-resets   staff_admin only; 202 { expires_at } and NOTHING else; the link goes to the
//                                                     account's SIGN-IN address through the mailer; 404 for every "cannot" case;
//                                                     429 retry_later for the 10 minute cooldown.
//   GET  /api/staff/businesses/{id}/password-resets   staff_admin only; { reset_last_sent_at } so the page can show the cooldown.
//   POST /api/auth/business/password-reset/verify     { token } -> 200, or 410 reset_token_invalid (one answer for every dead link).
//   POST /api/auth/business/password-reset/complete   { token, password } -> 204 (no session is issued), 400, or 410.
//
// Every test here is over HTTP and the database: the raw token exists only in the outbox file, and these tests read it from there.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Staff;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PasswordResetTests(PorticoFixture fx)
{
    private const string NewPassword = "a brand new passphrase 77";

    private static string StaffPath(Guid businessId) => $"/api/staff/businesses/{businessId}/password-resets";
    private const string VerifyPath = "/api/auth/business/password-reset/verify";
    private const string CompletePath = "/api/auth/business/password-reset/complete";

    private static HttpClient Client(PorticoApiFactory factory, string host = "lakeforest.portico.test") =>
        factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"https://{host}"), HandleCookies = false, AllowAutoRedirect = false,
        });

    private PorticoApiFactory Host(IReadOnlyDictionary<string, string>? settings = null) => new(fx.AppConnectionString, settings);

    private static string TokenFrom(JsonElement message)
    {
        var link = message.GetProperty("text").GetString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(l => l.StartsWith("https://", StringComparison.Ordinal));
        return System.Web.HttpUtility.ParseQueryString(new Uri(link).Query)["token"]!;
    }

    /// <summary>
    /// These tests create about forty Lake Forest businesses. Other classes read the first page of the tenant's list (newest first, 50 rows) and expect the
    /// fixture's own businesses on it (StaffBusinessesTests: "Alpha Coffee LLC"), so a class that runs earlier must not crowd them off it: every business made
    /// here is back-dated, and sorts behind everything else. (Found by the reverse-order run: this class ran first and pushed the fixture to page two.)
    /// </summary>
    private async Task BackdateAsync(params Guid?[] businessIds)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("update business set created_at = timestamptz '2000-01-01 00:00:00+00' where id = any(@ids)", new { ids = businessIds.Where(i => i is not null).Select(i => i!.Value).ToArray() });
    }

    /// <summary>An owner with a verified account and a business, the sign-in address different from the contact address.</summary>
    private async Task<BusinessSeed> OwnerAsync(string legalName)
    {
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("owner"), legalName: legalName);
        await BackdateAsync(account.BusinessId);
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("select set_config('app.tenant_id', @t, false)", new { t = fx.LakeForestId.ToString() });   // the email-change trigger needs it
        await db.ExecuteAsync("update business set contact_email = @c where id = @id", new { c = BusinessLogin.NewEmail("contact-only"), id = account.BusinessId });
        return account;
    }

    /// <summary>Signs in as the admin, asks for a reset link for the business, and returns the raw token the mailer was handed.</summary>
    private async Task<string> IssueAsync(PorticoApiFactory host, HttpClient client, BusinessSeed owner)
    {
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var response = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return TokenFrom(host.Outbox().Last(m => m.GetProperty("to").GetString() == owner.Email));
    }

    private static Task<HttpResponseMessage> VerifyAsync(HttpClient client, string? token) =>
        BusinessLogin.PostAsync(client, VerifyPath, new { token });

    private static Task<HttpResponseMessage> CompleteAsync(HttpClient client, string? token, string? password) =>
        BusinessLogin.PostAsync(client, CompletePath, new { token, password });

    // ------------------------------------------------------------------------------------------------------------ staff: who may

    [Fact]
    public async Task An_admin_gets_202_with_only_an_expiry_and_the_mail_goes_to_the_SIGN_IN_address_not_the_contact_address()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Reset Me Bakery");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var response = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(["expires_at"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.InRange(doc.RootElement.GetProperty("expires_at").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        var message = Assert.Single(host.Outbox());
        Assert.Equal(owner.Email, message.GetProperty("to").GetString());                 // the sign-in address
        var token = TokenFrom(message);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.NotEqual(owner.Email, await db.ExecuteScalarAsync<string>("select contact_email::text from business where id = @id", new { id = owner.BusinessId }));
        Assert.Equal(TokenHash.Of(token), await db.ExecuteScalarAsync<string>(
            "select token_hash from auth_token where account_id = @a and purpose = 'password_reset' and consumed_at is null", new { a = owner.Id }));
        Assert.DoesNotContain(token, body);                                                // never in the response
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from auth_token where token_hash = @token", new { token }));   // and never stored raw
    }

    [Theory]
    [InlineData("reviewer")]
    [InlineData("viewer")]
    public async Task A_reviewer_or_a_viewer_is_403_and_nothing_is_made_or_sent(string who)
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync($"Not For {who} Co");
        var cookie = await StaffLogin.SignInAsync(client, who == "reviewer" ? fx.LakeReviewer : fx.LakeViewer);

        var response = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("forbidden", await BusinessLogin.ErrorCodeAsync(response));
        Assert.Empty(host.Outbox());
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from auth_token where account_id = @a and purpose = 'password_reset'", new { a = owner.Id }));
    }

    [Fact]
    public async Task An_anonymous_caller_the_owner_and_a_pending_MFA_cookie_are_401_and_nothing_is_made_or_sent()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Nobody Resets Me Co");
        var ownerCookie = await BusinessLogin.SignInAsync(client, owner);
        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, fx.LakeAdmin.Email, PorticoFixture.StaffPassword);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, ownerCookie)).StatusCode);   // the owner cannot reset itself
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, pending)).StatusCode);       // password alone is not MFA

        Assert.Empty(host.Outbox());
    }

    [Fact]
    public async Task An_admin_of_another_tenant_gets_the_same_404_as_for_an_unknown_id_and_nothing_is_made_or_sent()
    {
        using var host = Host();
        var lake = Client(host);
        var other = Client(host, "othercity.portico.test");
        var elsewhere = await fx.SeedBusinessAccountAsync(fx.OtherCityId, BusinessLogin.NewEmail("elsewhere"), legalName: "Elsewhere Co");
        var adminCookie = await StaffLogin.SignInAsync(lake, fx.LakeAdmin);
        var otherAdminCookie = await StaffLogin.SignInAsync(other, fx.OtherAdmin);

        var crossTenant = await BusinessLogin.PostAsync(lake, StaffPath(elsewhere.BusinessId!.Value), null, adminCookie);    // a Lake Forest admin, Other City's business
        var unknown = await BusinessLogin.PostAsync(lake, StaffPath(Guid.NewGuid()), null, adminCookie);
        var replayed = await BusinessLogin.PostAsync(lake, StaffPath(elsewhere.BusinessId!.Value), null, otherAdminCookie);   // Other City's cookie on the Lake Forest host

        Assert.Equal(HttpStatusCode.NotFound, crossTenant.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await crossTenant.Content.ReadAsStringAsync());              // not distinguishable
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);                                                       // another tenant's session means nothing here
        Assert.Empty(host.Outbox());
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from auth_token where account_id = @a and purpose = 'password_reset'", new { a = elsewhere.Id }));
    }

    [Fact]
    public async Task Every_cannot_send_case_is_the_same_404_unclaimed_pending_suspended_unknown_and_a_malformed_id()
    {
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var unclaimed = await fx.SeedBusinessAsync(fx.LakeForestId, "Unclaimed Reset Co", BusinessLogin.NewEmail("unclaimed"));
        var pending = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("pending"), status: "pending", verified: false, legalName: "Pending Reset Co");
        var suspended = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("suspended"), status: "suspended", legalName: "Suspended Reset Co");
        await BackdateAsync(unclaimed, pending.BusinessId, suspended.BusinessId);

        var bodies = new List<string>();
        foreach (var path in new[] { StaffPath(unclaimed), StaffPath(pending.BusinessId!.Value), StaffPath(suspended.BusinessId!.Value), StaffPath(Guid.NewGuid()), "/api/staff/businesses/not-a-guid/password-resets" })
        {
            var response = await BusinessLogin.PostAsync(client, path, null, cookie);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("not_found", await BusinessLogin.ErrorCodeAsync(response));
            bodies.Add(await response.Content.ReadAsStringAsync());
        }

        Assert.Single(bodies.Distinct());
        Assert.Empty(host.Outbox());
    }

    // ------------------------------------------------------------------------------------------------------------ staff: the cooldown, the mailer, the file

    [Fact]
    public async Task A_second_link_inside_ten_minutes_is_429_retry_later_with_Retry_After_and_the_first_link_still_works()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Cooldown Co");
        var first = await IssueAsync(host, client, owner);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var again = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);

        Assert.Equal((HttpStatusCode)429, again.StatusCode);
        Assert.Equal("retry_later", await BusinessLogin.ErrorCodeAsync(again));
        var wait = int.Parse(again.Headers.GetValues("Retry-After").Single());
        Assert.InRange(wait, 1, 600);
        Assert.Single(host.Outbox());                                                                 // no second message
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(Client(host), first)).StatusCode);          // the link already out was not retired
    }

    [Fact]
    public async Task The_cooldown_is_per_business_so_another_business_is_not_held_up()
    {
        using var host = Host();
        var client = Client(host);
        var one = await OwnerAsync("Cooldown One Co");
        var two = await OwnerAsync("Cooldown Two Co");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, StaffPath(one.BusinessId!.Value), null, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, StaffPath(two.BusinessId!.Value), null, cookie)).StatusCode);
        Assert.Equal(2, host.Outbox().Count);
    }

    [Fact]
    public async Task A_new_link_after_the_cooldown_replaces_the_old_one()
    {
        using var host = Host(new Dictionary<string, string> { ["PasswordResets:PerBusinessCooldownSeconds"] = "0" });
        var client = Client(host);
        var owner = await OwnerAsync("Replace Link Co");
        var first = await IssueAsync(host, client, owner);

        var second = await IssueAsync(host, client, owner);

        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.Gone, (await VerifyAsync(Client(host), first)).StatusCode);       // replaced
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(Client(host), second)).StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from auth_token where account_id = @a and purpose = 'password_reset' and consumed_at is null", new { a = owner.Id }));
    }

    [Fact]
    public async Task If_the_mailer_fails_the_request_is_a_500_nothing_is_stored_nothing_is_audited_and_the_slot_is_given_back()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Mailer Down Co");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        if (Directory.Exists(host.OutboxPath)) Directory.Delete(host.OutboxPath, true);           // (the host may have made the empty directory at startup)
        File.WriteAllText(host.OutboxPath, "a file where the outbox directory should be");         // the file mailer cannot create its directory: it throws

        var failed = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from auth_token where account_id = @a and purpose = 'password_reset'", new { a = owner.Id }));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'auth.password_reset_requested' and entity_id = @a", new { t = fx.LakeForestId, a = owner.Id }));

        File.Delete(host.OutboxPath);                                                              // the mailer recovers
        var retry = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);
        Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);                                   // and the failed attempt did not use up the cooldown
        Assert.Single(host.Outbox());
    }

    [Fact]
    public async Task The_outbox_file_for_a_reset_link_is_mode_0600_in_a_0700_directory_owned_by_the_app_user()
    {
        if (OperatingSystem.IsWindows()) return;   // Unix modes do not exist there (OutboxLocation says so)
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Mode Check Co");
        await IssueAsync(host, client, owner);

        var file = Assert.Single(Directory.GetFiles(host.OutboxPath, "*.json"));

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(host.OutboxPath));
        Assert.Equal(CurrentUserId(), OwnerId(file));
        Assert.Equal(CurrentUserId(), OwnerId(host.OutboxPath));
    }

    private static string CurrentUserId() => Run("id", "-u");

    private static string OwnerId(string path) => OperatingSystem.IsMacOS() ? Run("stat", "-f", "%u", path) : Run("stat", "-c", "%u", path);

    private static string Run(string program, params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo(program) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return output;
    }

    [Fact]
    public async Task The_message_says_what_the_design_says_and_nothing_it_must_not()
    {
        using var host = Host();
        var client = Client(host, "othercity.portico.test");
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update tenant set branding = '{\"support_email\":\"help@othercity.test\",\"support_phone\":\"(555) 010-0199\"}'::jsonb where id = @id", new { id = fx.OtherCityId });
        var owner = await fx.SeedBusinessAccountAsync(fx.OtherCityId, BusinessLogin.NewEmail("elsewhere"), legalName: "Confidential Name Bakery");
        var cookie = await StaffLogin.SignInAsync(client, fx.OtherAdmin);

        var response = await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, cookie);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = Assert.Single(host.Outbox());
        Assert.Equal(["to", "subject", "text", "tenant", "business_id", "expires_at", "queued_at", "kind"],
            message.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("password_reset", message.GetProperty("kind").GetString());
        Assert.Equal("Reset your password for City of Elsewhere", message.GetProperty("subject").GetString());
        var text = message.GetProperty("text").GetString()!;
        Assert.Contains("City of Elsewhere", text);
        Assert.Single(Regex.Matches(text, "https://"));
        Assert.Matches(@"https://othercity\.portico\.test/account/reset\?token=[A-Za-z0-9_-]{43}", text);
        Assert.Contains("expires in 1 hour", text);
        Assert.Contains("If you did not ask for this", text);
        Assert.Contains("Do not forward this email", text);
        Assert.Contains("Questions? Email help@othercity.test. Call (555) 010-0199.", text);
        Assert.Contains("UTC", text);
        Assert.DoesNotContain("Confidential Name Bakery", text);                         // the business's name
        Assert.DoesNotContain(owner.Email, text);                                        // the owner's address
        Assert.DoesNotContain("the City", text);
        var withoutLink = string.Join('\n', text.Split('\n').Where(l => !l.StartsWith("https://", StringComparison.Ordinal)));
        Assert.DoesNotMatch(@"\d{4}-\d{2}-\d{2}T|\d{2}:\d{2}:\d{2}Z", withoutLink);      // no ISO timestamp
    }

    [Fact]
    public async Task With_no_support_contact_set_the_questions_line_is_dropped()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("No Contact Co");
        await IssueAsync(host, client, owner);

        var text = Assert.Single(host.Outbox()).GetProperty("text").GetString()!;

        Assert.DoesNotContain("Questions?", text);
        Assert.EndsWith("City of Lake Forest", text.TrimEnd());
    }

    // ------------------------------------------------------------------------------------------------------------ staff: the status read

    [Fact]
    public async Task The_status_read_gives_when_the_last_link_was_sent_and_the_address_it_would_go_to_and_only_to_an_admin()
    {
        // W1.3b (surface-password-reset A4): the confirmation names the address BEFORE anything is sent, so the read that tells the page about the cooldown also
        // returns the account's SIGN-IN address (the one the mail goes to), never the business's contact address. Same gate, same 404 rules as the POST.
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Status Co");
        var admin = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        await using (var db = await fx.OpenPrivilegedAsync())
            Assert.NotEqual(owner.Email, await db.ExecuteScalarAsync<string>("select contact_email::text from business where id = @id", new { id = owner.BusinessId }));

        var before = await StaffLogin.GetAsync(client, StaffPath(owner.BusinessId!.Value), admin);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        using (var doc = JsonDocument.Parse(await before.Content.ReadAsStringAsync()))
        {
            Assert.Equal(["reset_last_sent_at", "address"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("reset_last_sent_at").ValueKind);
            Assert.Equal(owner.Email, doc.RootElement.GetProperty("address").GetString());          // the sign-in address, not the contact address
        }
        Assert.Equal("no-store", before.Headers.CacheControl?.ToString());

        await IssueAsync(host, client, owner);
        var after = await StaffLogin.GetAsync(client, StaffPath(owner.BusinessId!.Value), admin);
        using (var doc = JsonDocument.Parse(await after.Content.ReadAsStringAsync()))
        {
            Assert.InRange(doc.RootElement.GetProperty("reset_last_sent_at").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddSeconds(5));
            Assert.Equal(owner.Email, doc.RootElement.GetProperty("address").GetString());
        }
        Assert.Equal(owner.Email, Assert.Single(host.Outbox()).GetProperty("to").GetString());       // the address the page printed is the address the mail went to

        // the address is the admin's alone: a reviewer, a viewer, a signed-out caller and the owner see no body that holds it
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var ownerCookie = await BusinessLogin.SignInAsync(client, owner);
        foreach (var (who, cookie, expected) in new (string, string?, HttpStatusCode)[]
                 { ("reviewer", reviewer, HttpStatusCode.Forbidden), ("viewer", viewer, HttpStatusCode.Forbidden), ("nobody", null, HttpStatusCode.Unauthorized), ("the owner", ownerCookie, HttpStatusCode.Unauthorized) })
        {
            var refused = await StaffLogin.GetAsync(client, StaffPath(owner.BusinessId!.Value), cookie);
            Assert.True(expected == refused.StatusCode, $"{who}: expected {expected}, got {refused.StatusCode}");
            Assert.DoesNotContain(owner.Email, await refused.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_status_read_has_the_same_single_404_as_the_send_and_never_an_address_for_a_business_that_cannot_be_sent_to()
    {
        // No account yet, an account that never verified, a suspended one, another tenant's business, an unknown id and a malformed id: ONE answer, no address.
        using var host = Host();
        var lake = Client(host);
        var admin = await StaffLogin.SignInAsync(lake, fx.LakeAdmin);
        var unclaimed = await fx.SeedBusinessAsync(fx.LakeForestId, "Status Unclaimed Co", BusinessLogin.NewEmail("status-unclaimed"));
        var pending = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("status-pending"), status: "pending", verified: false, legalName: "Status Pending Co");
        var suspended = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("status-suspended"), status: "suspended", legalName: "Status Suspended Co");
        var elsewhere = await fx.SeedBusinessAccountAsync(fx.OtherCityId, BusinessLogin.NewEmail("status-elsewhere"), legalName: "Status Elsewhere Co");
        await BackdateAsync(unclaimed, pending.BusinessId, suspended.BusinessId);

        var bodies = new List<string>();
        foreach (var path in new[] { StaffPath(unclaimed), StaffPath(pending.BusinessId!.Value), StaffPath(suspended.BusinessId!.Value), StaffPath(elsewhere.BusinessId!.Value), StaffPath(Guid.NewGuid()), "/api/staff/businesses/not-a-guid/password-resets" })
        {
            var response = await StaffLogin.GetAsync(lake, path, admin);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("not_found", JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetString());
            foreach (var address in new[] { pending.Email, suspended.Email, elsewhere.Email }) Assert.DoesNotContain(address, body, StringComparison.OrdinalIgnoreCase);
            bodies.Add(body);
        }
        Assert.Single(bodies.Distinct());
        var post = await BusinessLogin.PostAsync(lake, StaffPath(suspended.BusinessId!.Value), null, admin);      // the POST answers the same body: the page words one refusal for both
        Assert.Equal(bodies[0], await post.Content.ReadAsStringAsync());
        Assert.Empty(host.Outbox());
    }

    // ------------------------------------------------------------------------------------------------------------ audit, logs

    [Fact]
    public async Task The_audit_rows_name_the_admin_and_hold_no_token_no_address_and_no_password_and_nothing_logs_the_token()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Audit Reset Co");
        var token = await IssueAsync(host, client, owner);

        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(Client(host), token, NewPassword)).StatusCode);

        await using var db = await fx.OpenPrivilegedAsync();
        var rows = (await db.QueryAsync<(string Action, string After, string Actor)>(
            "select action, after::text, actor_type from audit_event where tenant_id = @t and entity_id = @a and action in ('auth.password_reset_requested', 'auth.password_reset', 'auth.session_revoked') order by id",
            new { t = fx.LakeForestId, a = owner.Id })).ToList();
        Assert.Equal(["auth.password_reset_requested", "auth.password_reset"], rows.Select(r => r.Action).ToArray());
        using (var requested = JsonDocument.Parse(rows[0].After))
        {
            Assert.Equal("staff", requested.RootElement.GetProperty("via").GetString());
            Assert.Equal(fx.LakeAdmin.Id.ToString(), requested.RootElement.GetProperty("staff_id").GetString());
            Assert.Equal(owner.BusinessId.ToString(), requested.RootElement.GetProperty("business_id").GetString());
        }
        foreach (var row in rows)
        {
            Assert.DoesNotContain(token, row.After);
            Assert.DoesNotContain(TokenHash.Of(token), row.After);
            Assert.DoesNotContain(owner.Email, row.After, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(NewPassword, row.After);
            Assert.DoesNotContain("argon2", row.After, StringComparison.OrdinalIgnoreCase);
        }
        Assert.All(host.CapturedLogs(), line =>
        {
            Assert.DoesNotContain(token, line);
            Assert.DoesNotContain(NewPassword, line);
        });
    }

    [Fact]
    public async Task The_reset_audit_rows_carry_the_owners_address_and_browser_and_the_request_row_is_written_as_the_admin()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Forensics Co");
        var token = await IssueAsync(host, client, owner);
        await BusinessLogin.SignInAsync(client, owner);                                     // a live session, so the session_revoked row exists too
        using var request = new HttpRequestMessage(HttpMethod.Post, CompletePath) { Content = JsonContent.Create(new { token, password = NewPassword }) };
        request.Headers.Add("X-Test-Remote-Ip", "198.51.100.7");
        request.Headers.TryAddWithoutValidation("User-Agent", "ForensicsBrowser/2.0 (test)");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);

        await using var db = await fx.OpenPrivilegedAsync();
        var rows = (await db.QueryAsync<(string Action, string? Ip, string? UserAgent)>("""
            select action, host(ip), user_agent from audit_event
            where tenant_id = @t and ((action = 'auth.password_reset' and entity_id = @account)
                                   or (action = 'auth.session_revoked' and after->>'reason' = 'password_reset' and after->>'account_id' = @accountText))
            """, new { t = fx.LakeForestId, account = owner.Id, accountText = owner.Id.ToString() })).ToList();
        Assert.Equal(["auth.password_reset", "auth.session_revoked"], rows.Select(r => r.Action).Order().ToArray());
        Assert.All(rows, r =>
        {
            Assert.Equal("198.51.100.7", r.Ip);
            Assert.Equal("ForensicsBrowser/2.0 (test)", r.UserAgent);
        });
        var requested = await db.QuerySingleAsync<(string ActorType, Guid? ActorId)>(
            "select actor_type, actor_id from audit_event where tenant_id = @t and action = 'auth.password_reset_requested' and entity_id = @account", new { t = fx.LakeForestId, account = owner.Id });
        Assert.Equal(("staff", (Guid?)fx.LakeAdmin.Id), requested);                          // who made the link is the actor column's answer, not only the payload's
    }

    /// <summary>Counts how often the route reaches the throttle: a refusal at the gate must never get this far.</summary>
    private sealed class CountingThrottle(IConfiguration config, TimeProvider clock) : PasswordResetThrottle(config, clock)
    {
        public int Acquisitions;
        public override Acquisition TryAcquire(Guid tenant, Guid staff, Guid business)
        {
            Interlocked.Increment(ref Acquisitions);
            return base.TryAcquire(tenant, staff, business);
        }
    }

    [Fact]
    public async Task A_reviewer_is_refused_by_the_route_itself_before_the_throttle_is_asked_and_an_admin_is_not()
    {
        // The database refuses a reviewer too (insufficient_role), so the status code alone cannot tell the route's own gate from the function's. What only the gate
        // does is refuse BEFORE a portico_auth connection and a throttle slot are spent; this counts the throttle.
        CountingThrottle? throttle = null;
        using var host = new PorticoApiFactory(fx.AppConnectionString)
        {
            ExtraServices = services =>
            {
                foreach (var d in services.Where(d => d.ServiceType == typeof(PasswordResetThrottle)).ToList()) services.Remove(d);
                services.AddSingleton<PasswordResetThrottle>(sp => throttle = new CountingThrottle(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
            },
        };
        var client = Client(host);
        var owner = await OwnerAsync("Gate Count Co");
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        Assert.Equal(HttpStatusCode.Forbidden, (await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, viewer)).StatusCode);
        Assert.Equal(0, throttle?.Acquisitions ?? 0);

        var admin = await StaffLogin.SignInAsync(client, fx.LakeAdmin);                          // the control: an admin does reach it, so the counter is not vacuous
        Assert.Equal(HttpStatusCode.Accepted, (await BusinessLogin.PostAsync(client, StaffPath(owner.BusinessId!.Value), null, admin)).StatusCode);
        Assert.Equal(1, throttle!.Acquisitions);
    }

    // ------------------------------------------------------------------------------------------------------------ owner: the page's look-up

    [Fact]
    public async Task A_good_link_verifies_every_time_it_consumes_nothing_names_nothing_and_is_never_cached()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Look Twice Co");
        var token = await IssueAsync(host, client, owner);

        var first = await VerifyAsync(client, token);
        var second = await VerifyAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var body = await first.Content.ReadAsStringAsync();
        Assert.DoesNotContain(owner.Email, body, StringComparison.OrdinalIgnoreCase);       // the holder of the link is not yet proven
        Assert.DoesNotContain("Look Twice Co", body);
        Assert.DoesNotContain(token, body);
        Assert.Equal("no-store", first.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", first.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(client, token, NewPassword)).StatusCode);   // still unused after two looks
    }

    [Fact]
    public async Task Unknown_malformed_empty_used_replaced_and_expired_links_are_the_same_410()
    {
        using var host = Host(new Dictionary<string, string> { ["PasswordResets:PerBusinessCooldownSeconds"] = "0" });
        var client = Client(host);
        var owner = await OwnerAsync("Dead Links Co");
        var replaced = await IssueAsync(host, client, owner);
        var used = await IssueAsync(host, client, owner);
        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(client, used, NewPassword)).StatusCode);
        var late = await OwnerAsync("Dead Links Expired Co");                    // its own account: the first one's password change would kill an older link by itself
        var expired = await IssueAsync(host, client, late);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update auth_token set created_at = now() - interval '3 hours', expires_at = now() - interval '2 hours' where token_hash = @h", new { h = TokenHash.Of(expired) });

        var answers = new List<string>();
        foreach (var token in new string?[] { "no-such-token", replaced, used, expired, "", null, new string('x', 300) })
        {
            var verify = await VerifyAsync(client, token);
            var complete = await CompleteAsync(client, token, NewPassword);
            if (token is null or "" or { Length: > 256 })
            {
                Assert.Equal(HttpStatusCode.BadRequest, verify.StatusCode);                 // not a token at all
                continue;
            }
            Assert.Equal(HttpStatusCode.Gone, verify.StatusCode);
            Assert.Equal(HttpStatusCode.Gone, complete.StatusCode);
            Assert.Equal("reset_token_invalid", await BusinessLogin.ErrorCodeAsync(verify));
            answers.Add(await verify.Content.ReadAsStringAsync());
            answers.Add(await complete.Content.ReadAsStringAsync());
        }
        Assert.Single(answers.Distinct());                                                  // one answer: it does not say which
    }

    // ------------------------------------------------------------------------------------------------------------ owner: choosing the new password

    [Fact]
    public async Task Completing_sets_the_new_password_issues_no_session_burns_the_link_and_the_old_password_stops_working()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Complete Co");
        var token = await IssueAsync(host, client, owner);

        var done = await CompleteAsync(client, token, NewPassword);

        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        Assert.False(done.Headers.Contains("Set-Cookie"));                                   // the owner signs in with the new password
        Assert.Equal("no-store", done.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.LoginAsync(client, owner.Email, PorticoFixture.BusinessPassword)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.LoginAsync(client, owner.Email, NewPassword)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await VerifyAsync(client, token)).StatusCode);    // reload of the link: the dead-link answer
        Assert.Equal(HttpStatusCode.Gone, (await CompleteAsync(client, token, "another passphrase 88")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.LoginAsync(client, owner.Email, NewPassword)).Response.StatusCode);   // the second use changed nothing
    }

    [Fact]
    public async Task Every_session_of_the_account_ends_the_one_in_this_browser_included_and_nobody_elses_does()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Sessions End Co");
        var bystander = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("bystander"), legalName: "Bystander Co");
        await BackdateAsync(bystander.BusinessId);
        var laptop = await BusinessLogin.SignInAsync(client, owner);
        var phone = await BusinessLogin.SignInAsync(client, owner);
        var bystanderCookie = await BusinessLogin.SignInAsync(client, bystander);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", laptop)).StatusCode);
        var token = await IssueAsync(host, client, owner);

        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(client, token, NewPassword)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", laptop)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, "/api/business/me", phone)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/business/me", bystanderCookie)).StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from app_session where account_id = @a and revoked_at is null", new { a = owner.Id }));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = 'auth.session_revoked' and after->>'reason' = 'password_reset' and after->>'account_id' = @a and (after->>'count')::int = 2",
            new { t = fx.LakeForestId, a = owner.Id.ToString() }));
    }

    [Fact]
    public async Task A_reset_clears_the_lockout_so_the_owner_can_sign_in_at_once()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Locked Out Co");
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update business_account set failed_logins = 10, locked_until = now() + interval '15 minutes' where id = @id", new { id = owner.Id });
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.LoginAsync(client, owner.Email, PorticoFixture.BusinessPassword)).Response.StatusCode);   // locked: even the right password
        var token = await IssueAsync(host, client, owner);

        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(client, token, NewPassword)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.LoginAsync(client, owner.Email, NewPassword)).Response.StatusCode);
    }

    [Theory]
    [InlineData("elevenchars", "11 characters")]
    [InlineData("", "empty")]
    [InlineData(null, "absent")]
    public async Task A_password_that_is_too_short_or_missing_is_400_on_the_password_field_and_the_link_still_works(string? password, string why)
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync($"Short Password Co {why}");
        var token = await IssueAsync(host, client, owner);

        var response = await CompleteAsync(client, token, password);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("validation_failed", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(doc.RootElement.GetProperty("error").GetProperty("fields").TryGetProperty("password", out _));
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(client, token)).StatusCode);                                 // nothing was spent
        Assert.Equal(HttpStatusCode.Unauthorized, (await BusinessLogin.LoginAsync(client, owner.Email, password ?? "")).Response.StatusCode);   // and the rejected password did not become the password
    }

    [Fact]
    public async Task The_length_limits_are_the_accounts_own_twelve_to_1024_characters_and_the_edges_are_accepted()
    {
        using var host = Host(new Dictionary<string, string> { ["PasswordResets:PerBusinessCooldownSeconds"] = "0" });
        var client = Client(host);
        var owner = await OwnerAsync("Edges Co");
        var token = await IssueAsync(host, client, owner);

        Assert.Equal(HttpStatusCode.BadRequest, (await CompleteAsync(client, token, new string('p', 11))).StatusCode);
        var tooLong = await CompleteAsync(client, token, new string('p', 1025));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("1,024", await tooLong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(client, token, new string('p', 12))).StatusCode);

        var again = await IssueAsync(host, client, owner);
        Assert.Equal(HttpStatusCode.NoContent, (await CompleteAsync(client, again, new string('q', 1024))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await BusinessLogin.LoginAsync(client, owner.Email, new string('q', 1024))).Response.StatusCode);
    }

    [Fact]
    public async Task A_dead_link_is_410_before_the_password_is_looked_at()
    {
        using var host = Host();
        var client = Client(host);

        var response = await CompleteAsync(client, "no-such-token-at-all", "short");

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    [Fact]
    public async Task Eight_parallel_uses_of_one_link_change_the_password_exactly_once()
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync("Race Co");
        var token = await IssueAsync(host, client, owner);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => CompleteAsync(Client(host), token, $"parallel passphrase number {i}")));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.Equal(7, results.Count(r => r.StatusCode == HttpStatusCode.Gone));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'auth.password_reset' and entity_id = @a", new { t = fx.LakeForestId, a = owner.Id }));
    }

    // ------------------------------------------------------------------------------------------------------------ owner: a link stops working when the account changes

    [Theory]
    [InlineData("password changed")]
    [InlineData("email changed")]
    [InlineData("suspended")]
    public async Task A_link_is_dead_once_the_password_or_the_address_changed_or_the_account_was_suspended(string change)
    {
        using var host = Host();
        var client = Client(host);
        var owner = await OwnerAsync($"Account Changed Co {change}");
        var token = await IssueAsync(host, client, owner);
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            var sql = change switch
            {
                "password changed" => "update business_account set password_hash = password_hash, password_changed_at = clock_timestamp() where id = @id",
                "email changed" => "update business_account set email = 'changed-' || email where id = @id",
                _ => "update business_account set status = 'suspended' where id = @id",
            };
            await db.ExecuteAsync(sql, new { id = owner.Id });
        }

        Assert.Equal(HttpStatusCode.Gone, (await VerifyAsync(client, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await CompleteAsync(client, token, NewPassword)).StatusCode);
        await using var check = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await check.ExecuteScalarAsync<long>("select count(*) from auth_token where account_id = @a and purpose = 'password_reset' and consumed_at is null", new { a = owner.Id }));   // left as it was
        Assert.Equal(0, await check.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'auth.password_reset' and entity_id = @a", new { t = fx.LakeForestId, a = owner.Id }));
    }

    [Fact]
    public async Task A_link_made_for_one_tenant_means_nothing_on_another_tenants_host()
    {
        using var host = Host();
        var lake = Client(host);
        var other = Client(host, "othercity.portico.test");
        var owner = await OwnerAsync("Cross Host Co");
        var token = await IssueAsync(host, lake, owner);

        Assert.Equal(HttpStatusCode.Gone, (await VerifyAsync(other, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await CompleteAsync(other, token, NewPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await VerifyAsync(lake, token)).StatusCode);
    }

    // ------------------------------------------------------------------------------------------------------------ the limiter

    [Fact]
    public async Task The_owners_endpoints_share_the_per_IP_limit_of_every_auth_endpoint()
    {
        using var host = Host(new Dictionary<string, string>
        {
            ["RateLimit:Auth:Enabled"] = "true", ["RateLimit:Auth:PerIpPerMinute"] = "4",
        });
        var client = Client(host);
        Func<HttpRequestMessage> request = () => new HttpRequestMessage(HttpMethod.Post, CompletePath)
        {
            Content = JsonContent.Create(new { token = "guess", password = NewPassword }),
            Headers = { { "X-Test-Remote-Ip", "203.0.113.50" } },
        };

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++) statuses.Add((await client.SendAsync(request())).StatusCode);

        Assert.Equal([HttpStatusCode.Gone, HttpStatusCode.Gone, HttpStatusCode.Gone, HttpStatusCode.Gone, (HttpStatusCode)429, (HttpStatusCode)429], statuses);
    }

    // ------------------------------------------------------------------------------------------------------------ which database errors are the one Gone answer (W1.3.1)

    [Theory]
    [InlineData("22023", "token_invalid", true)]                                          // the link died between the look-up and the reset
    [InlineData("40P01", "deadlock detected", true)]                                      // the reset lost a race with another use of the account
    [InlineData("55P03", "canceling statement due to lock timeout", true)]               // the reset could not get the account's sign-in lock in time (lock_timeout)
    [InlineData("57014", "canceling statement due to statement timeout", true)]          // cancelled (statement_timeout, if one is ever set)
    [InlineData("22023", "password_hash_invalid", false)]                                  // a bug in the caller is not "the link is gone"
    [InlineData("42501", "not_authenticated", false)]
    [InlineData("23505", "duplicate key value violates unique constraint", false)]
    public void A_database_error_gets_the_one_Gone_answer_only_when_the_link_cannot_be_used_now(string sqlState, string message, bool gone) =>
        Assert.Equal(gone, Portico.Api.Features.Auth.BusinessPasswordResetEndpoints.TheLinkIsGone(new Npgsql.PostgresException(message, "ERROR", "ERROR", sqlState)));
}
