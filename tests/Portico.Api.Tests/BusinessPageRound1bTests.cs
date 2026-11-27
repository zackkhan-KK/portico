// W3.2 round 1, the three items the W8 audit added (docs/reviews/W8-cycle1-triage.md), each written red first:
//  28  "Invitation sent" must be true: the only mailer writes a file, and the page says so, named per mailer
//  29  the account pages hand portico_app's connection back before the password is checked (a pool of one still lets another request in)
//  30  /api/business/** and the record page's post have a per-account ceiling, so business.updated rows cannot be flooded
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using System.Web;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class BusinessPageRound1bTests(PorticoFixture fx)
{
    private static readonly Uri LakeBase = new("https://lakeforest.portico.test");

    private HttpClient ClientOf(PorticoApiFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = LakeBase, HandleCookies = false, AllowAutoRedirect = false });

    private PorticoApiFactory Factory(string? appConnectionString = null, Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null) =>
        new(appConnectionString ?? fx.AppConnectionString, settings) { ExtraServices = services };

    // ---- 28: what the invitation page says happened ----------------------------------------------------------------------------

    private sealed class StubMailer(ClaimDelivery delivery) : IClaimMailer
    {
        public ClaimDelivery Delivery { get; } = delivery;
        public Task SendAsync(ClaimInvitationMessage message, CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<(StaffSeed Staff, Guid Business)> StaffAndBusinessAsync()
    {
        var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = fx.Factory.Services.GetRequiredService<TotpService>();
        var secret = totp.GenerateSecret();
        var email = $"r1b-{Guid.NewGuid():N}@lakeforest.test";
        await using var db = await fx.OpenPrivilegedAsync();
        var staffId = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@t, @email, @hash, @email, 'staff_reviewer', @mfa, now()) returning id
            """, new { t = fx.LakeForestId, email, hash = hasher.Hash(PorticoFixture.StaffPassword), mfa = totp.ProtectSecret(secret) });
        var business = await db.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, legal_name, contact_email, source) values (@t, 'Delivery Words LLC', @e, 'migration') returning id
            """, new { t = fx.LakeForestId, e = BusinessLogin.NewEmail("dw") });
        return (new StaffSeed(staffId, fx.LakeForestId, email, secret), business);
    }

    private async Task<string> BusinessPageAsync(PorticoApiFactory factory)
    {
        var (staff, business) = await StaffAndBusinessAsync();
        using var client = ClientOf(factory);
        var cookie = await StaffLogin.SignInAsync(client, staff);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/staff/businesses/{business}");
        request.Headers.Add("Cookie", cookie);
        return await (await client.SendAsync(request)).Content.ReadAsStringAsync();
    }

    [Theory]
    [InlineData(ClaimDelivery.Outbox, "outbox")]
    [InlineData(ClaimDelivery.Email, "email")]
    [InlineData(ClaimDelivery.Unknown, "unknown")]
    public async Task The_invite_page_names_how_the_registered_mailer_delivers(ClaimDelivery delivery, string expected)
    {
        await using var factory = Factory(services: s => { s.RemoveAll<IClaimMailer>(); s.AddSingleton<IClaimMailer>(new StubMailer(delivery)); });

        var html = await BusinessPageAsync(factory);

        Assert.Contains($"data-delivery=\"{expected}\"", html);
    }

    [Fact]
    public async Task The_real_file_mailer_says_outbox_and_the_script_never_says_an_email_was_sent_for_it()
    {
        await using var factory = Factory();

        var html = await BusinessPageAsync(factory);
        using var client = ClientOf(factory);
        var script = await client.GetStringAsync("/assets/staff-business.js");

        Assert.Contains("data-delivery=\"outbox\"", html);
        Assert.Contains("ready in the outbox", script);
        Assert.DoesNotContain("Invitation sent to", script);                       // the old words: an email "sent" that was only written to a file
    }

    // ---- 29: a pool of one -----------------------------------------------------------------------------------------------------

    /// <summary>Checks, while the password is being hashed or verified, whether ANOTHER request could get a portico_app connection.</summary>
    private sealed class ProbingHasher(IPasswordHasher inner, IServiceProvider services, List<bool> results) : IPasswordHasher
    {
        public string Hash(string password) { Probe(); return inner.Hash(password); }
        public bool Verify(string password, string storedHash) { Probe(); return inner.Verify(password, storedHash); }

        private void Probe()
        {
            try { using var connection = services.GetRequiredService<NpgsqlDataSource>().OpenConnection(); lock (results) results.Add(true); }
            catch { lock (results) results.Add(false); }
        }
    }

    private PorticoApiFactory PoolOfOne(List<bool> probes) =>
        Factory(new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString,
            services: s => { s.RemoveAll<IPasswordHasher>(); s.AddSingleton<IPasswordHasher>(sp => new ProbingHasher(new Argon2idPasswordHasher(), sp, probes)); });

    private static string TokenOf(string html) => HttpUtility.HtmlDecode(Regex.Match(html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""").Groups[1].Value);

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string path, Dictionary<string, string> form, HttpResponseMessage tokenPage)
    {
        var token = TokenOf(await tokenPage.Content.ReadAsStringAsync());
        var cookie = tokenPage.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).First(c => c.StartsWith("__Host-portico-antiforgery", StringComparison.Ordinal));
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(new Dictionary<string, string>(form) { ["__RequestVerificationToken"] = token }) };
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task While_the_sign_in_page_checks_a_password_its_app_connection_is_back_in_the_pool()
    {
        var probes = new List<bool>();
        await using var factory = PoolOfOne(probes);
        using var client = ClientOf(factory);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("pool"), legalName: "Pool Of One LLC");

        var page = await client.GetAsync("/account/sign-in");
        var response = await PostFormAsync(client, "/account/sign-in", new() { ["email"] = account.Email, ["password"] = PorticoFixture.BusinessPassword }, page);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);                 // sign-in succeeds with a pool of one
        Assert.NotEmpty(probes);
        Assert.All(probes, ok => Assert.True(ok, "the page still held portico_app's only connection while the password was checked"));
    }

    [Fact]
    public async Task While_the_claim_page_hashes_a_new_password_its_app_connection_is_back_in_the_pool()
    {
        var probes = new List<bool>();
        await using var factory = PoolOfOne(probes);
        using var client = ClientOf(factory);
        var claim = await fx.SeedClaimAsync(fx.LakeForestId, "Pool Claim LLC", BusinessLogin.NewEmail("pc"));

        var page = await client.GetAsync($"/account/claim?token={Uri.EscapeDataString(claim.Token)}");
        var response = await PostFormAsync(client, "/account/claim", new() { ["token"] = claim.Token, ["password"] = "a-long-new-password-1", ["password_confirm"] = "a-long-new-password-1" }, page);

        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.NotEmpty(probes);
        Assert.All(probes, ok => Assert.True(ok, "the page still held portico_app's only connection while the password was hashed"));
    }

    // ---- 30: a ceiling per business account --------------------------------------------------------------------------------------

    [Fact]
    public async Task The_business_API_answers_429_with_Retry_After_once_an_account_passes_its_ceiling()
    {
        await using var factory = Factory(settings: new() { ["Limits:BusinessRequestsPerMinute"] = "2" });
        using var client = ClientOf(factory);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("lim"), legalName: "Ceiling LLC");
        var cookie = await BusinessLogin.SignInAsync(client, account);
        async Task<HttpResponseMessage> Get() { using var r = new HttpRequestMessage(HttpMethod.Get, "/api/business/submissions"); r.Headers.Add("Cookie", cookie); return await client.SendAsync(r); }

        var first = await Get();
        var second = await Get();
        var third = await Get();

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.Contains("Retry-After"));
        Assert.Equal("rate_limited", (await third.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_record_page_post_has_the_same_ceiling_and_a_refused_post_writes_no_audit_row()
    {
        await using var factory = Factory(settings: new() { ["Limits:BusinessRequestsPerMinute"] = "2" });
        using var client = ClientOf(factory);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("lim2"), legalName: "Ceiling Page LLC");
        var cookie = await BusinessLogin.SignInAsync(client, account);
        var path = $"/account/records/{account.BusinessId}";
        // Each save opens the form first (a page read is not counted: the ceiling is on what writes) and posts what it shows.
        async Task<HttpResponseMessage> Save(string city)
        {
            using var open = new HttpRequestMessage(HttpMethod.Get, path); open.Headers.Add("Cookie", cookie);
            var page = await client.SendAsync(open);
            var html = await page.Content.ReadAsStringAsync();
            var version = Regex.Match(html, @"name=""version"" value=""([^""]*)""").Groups[1].Value;
            var af = page.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).First(c => c.StartsWith("__Host-portico-antiforgery", StringComparison.Ordinal));
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["city"] = city, ["version"] = version, ["__RequestVerificationToken"] = TokenOf(html) }) };
            request.Headers.Add("Cookie", $"{cookie}; {af}");
            return await client.SendAsync(request);
        }
        async Task<int> Updates() { await using var db = await fx.OpenPrivilegedAsync(); return await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.updated' and entity_id = @id", new { id = account.BusinessId }); }

        var first = await Save("One");
        var second = await Save("Two");
        var refused = await Save("Three");                                          // the third write in the minute: over the ceiling of two

        Assert.Equal(HttpStatusCode.SeeOther, first.StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.True(refused.Headers.Contains("Retry-After"));
        Assert.Equal(2, await Updates());                                           // the refused post wrote nothing
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal("Two", await db.ExecuteScalarAsync<string>("select city from business where id = @id", new { id = account.BusinessId }));
    }
}
