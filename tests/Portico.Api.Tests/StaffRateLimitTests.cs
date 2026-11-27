// W4.2 round 2, item 8: a per-staff-id limiter on /api/staff/**. Every read there writes an audit row (submission.read,
// business.read, a refused or a successful download), so an unbounded caller could flood the audit log. The ceiling
// is per staff member per minute, 60 by default (Limits:StaffRequestsPerMinute), 429 rate_limited with Retry-After.
using System.Net;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffRateLimitTests(PorticoFixture fx)
{
    /// <summary>A staff member of this test alone, so nobody else's requests count against its ceiling.</summary>
    private async Task<StaffSeed> NewStaffAsync(string role = "staff_viewer")
    {
        var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = fx.Factory.Services.GetRequiredService<TotpService>();
        var secret = totp.GenerateSecret();
        var email = $"limit-{Guid.NewGuid():N}@lakeforest.test";
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@t, @email, @hash, @email, @role, @mfa, now()) returning id
            """, new { t = fx.LakeForestId, email, hash = hasher.Hash(PorticoFixture.StaffPassword), role, mfa = totp.ProtectSecret(secret) });
        return new StaffSeed(id, fx.LakeForestId, email, secret);
    }

    private HttpClient ClientWithLimit(int? perMinute, out WebApplicationFactory<Program> factory)
    {
        factory = fx.Factory.WithWebHostBuilder(b => b.UseSetting("Limits:StaffRequestsPerMinute", perMinute?.ToString() ?? ""));
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://lakeforest.portico.test"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
    }

    [Fact]
    public async Task The_request_after_the_ceiling_gets_429_with_Retry_After_and_writes_no_audit_row()
    {
        using var client = ClientWithLimit(5, out var factory);
        await using var _ = factory;
        var me = await NewStaffAsync();
        var cookie = await StaffLogin.SignInAsync(client, me);
        await using var db = await fx.OpenPrivilegedAsync();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) statuses.Add((await StaffLogin.GetAsync(client, "/api/staff/submissions?limit=1", cookie)).StatusCode);
        var audited = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'submission.read' and actor_id = @a", new { a = me.Id });
        var refused = await StaffLogin.GetAsync(client, "/api/staff/submissions?limit=1", cookie);
        var auditedAfter = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'submission.read' and actor_id = @a", new { a = me.Id });

        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("rate_limited", await StaffBusinessesTests.ErrorCode(refused));
        Assert.True(int.Parse(refused.Headers.GetValues("Retry-After").Single()) is > 0 and <= 60);
        Assert.Equal("no-store", string.Join(",", refused.Headers.GetValues("Cache-Control")));
        Assert.Equal(auditedAfter, audited);   // a refused request floods nothing
    }

    private static Task<HttpResponseMessage> GetWith(HttpClient client, string path, string cookie, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        return client.SendAsync(request);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]      // a sibling tenant's page: the cookie is sent, the request is not ours
    [InlineData("Origin", "https://othercity.portico.test")]
    public async Task A_read_that_does_not_come_from_this_origin_is_refused_and_never_counts_toward_the_ceiling(string header, string value)
    {
        using var client = ClientWithLimit(3, out var factory);
        await using var _ = factory;
        var me = await NewStaffAsync();
        var cookie = await StaffLogin.SignInAsync(client, me);
        await using var db = await fx.OpenPrivilegedAsync();
        var audited = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where actor_id = @a and action = 'submission.read'", new { a = me.Id });

        // Ten of them: far above the ceiling of three. If they counted, the reads below would be 429.
        for (var i = 0; i < 10; i++)
        {
            var refused = await GetWith(client, "/api/staff/submissions?limit=1", cookie, (header, value));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(refused));
        }

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await GetWith(client, "/api/staff/submissions?limit=1", cookie, ("Sec-Fetch-Site", i == 0 ? "same-origin" : "none"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetWith(client, "/api/staff/submissions?limit=1", cookie)).StatusCode);
        // and the refused ones read, and audited, nothing
        Assert.Equal(audited + 3, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where actor_id = @a and action = 'submission.read'", new { a = me.Id }));
    }

    // A prefetch is not a click (W1.2): it is refused BEFORE the ceiling counts it.
    [Theory]
    [InlineData("Sec-Purpose", "prefetch")]
    [InlineData("Sec-Purpose", "prefetch;prerender")]
    [InlineData("Sec-Purpose", "prerender;prefetch")]     // either token, either position
    [InlineData("Sec-Purpose", "  PREFETCH  ")]           // case and padding
    [InlineData("Purpose", "prefetch")]                   // the older spelling
    [InlineData("Purpose", "Prefetch")]
    [InlineData("X-Moz", "prefetch")]                     // Firefox's own
    [InlineData("X-Moz", "PREFETCH")]
    public async Task A_prefetch_read_is_refused_and_never_counts_toward_the_ceiling_so_the_plain_reads_after_it_are_200_not_429(string header, string value)
    {
        using var client = ClientWithLimit(3, out var factory);
        await using var _ = factory;
        var me = await NewStaffAsync();
        var cookie = await StaffLogin.SignInAsync(client, me);
        await using var db = await fx.OpenPrivilegedAsync();
        var audited = await db.ExecuteScalarAsync<int>("select count(*) from audit_event where actor_id = @a and action = 'submission.read'", new { a = me.Id });

        // Ceiling N = 3; send N + 1 and then some. Were the refusal after the limiter these would spend the budget and the reads below would be 429.
        for (var i = 0; i < 10; i++)
        {
            var refused = await GetWith(client, "/api/staff/submissions?limit=1", cookie, (header, value));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(refused));
        }

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await GetWith(client, "/api/staff/submissions?limit=1", cookie)).StatusCode);   // the budget is whole
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetWith(client, "/api/staff/submissions?limit=1", cookie)).StatusCode);
        Assert.Equal(audited + 3, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where actor_id = @a and action = 'submission.read'", new { a = me.Id }));   // the prefetches audited nothing
    }

    [Theory]
    [InlineData("Sec-Purpose", "navigate")]
    [InlineData("Sec-Purpose", "prefetching")]            // a token is matched whole: this is not "prefetch"
    [InlineData("Purpose", "preview")]
    [InlineData("X-Moz", "mozilla")]
    public async Task Anything_that_is_not_the_token_prefetch_is_an_ordinary_read(string header, string value)
    {
        using var client = ClientWithLimit(50, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync());

        Assert.Equal(HttpStatusCode.OK, (await GetWith(client, "/api/staff/submissions?limit=1", cookie, (header, value))).StatusCode);
    }

    [Fact]
    public async Task A_prefetch_of_one_submission_is_refused_and_writes_no_submission_read_row()
    {
        using var client = ClientWithLimit(50, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync());
        await using var db = await fx.OpenPrivilegedAsync();
        var submission = await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status)
            select f.tenant_id, f.id, f.version, '{}'::jsonb, 'submitted'
            from form_definition f where f.tenant_id = @t and f.key = 'commercial_registration' and f.is_active
            returning id
            """, new { t = fx.LakeForestId });
        const string reads = "select count(*) from audit_event where action = 'submission.read' and entity_id = @s";

        var refused = await GetWith(client, $"/api/staff/submissions/{submission}", cookie, ("Sec-Purpose", "prefetch"));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(refused));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(reads, new { s = submission }));   // nothing was read, so nothing is audited
        Assert.Equal(HttpStatusCode.OK, (await GetWith(client, $"/api/staff/submissions/{submission}", cookie)).StatusCode);   // the same read, plain, works
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(reads, new { s = submission }));   // and writes its one row
    }

    [Fact]
    public async Task The_ceiling_is_per_staff_member_not_shared()
    {
        using var client = ClientWithLimit(3, out var factory);
        await using var _ = factory;
        var a = await StaffLogin.SignInAsync(client, await NewStaffAsync());
        var b = await StaffLogin.SignInAsync(client, await NewStaffAsync());

        for (var i = 0; i < 3; i++) await StaffLogin.GetAsync(client, "/api/staff/businesses", a);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await StaffLogin.GetAsync(client, "/api/staff/businesses", a)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/businesses", b)).StatusCode);   // someone else is untouched
    }

    [Fact]
    public async Task Every_staff_route_counts_including_downloads_and_the_forms_list_but_sign_in_does_not()
    {
        using var client = ClientWithLimit(4, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync());   // sign-in and verify are /api/auth: not counted

        await StaffLogin.GetAsync(client, "/api/staff/submissions", cookie);
        await StaffLogin.GetAsync(client, "/api/staff/businesses", cookie);
        await StaffLogin.GetAsync(client, "/api/staff/forms", cookie);
        await StaffLogin.GetAsync(client, "/api/staff/submissions/00000000-0000-4000-8000-000000000000/documents/00000000-0000-4000-8000-000000000000/download", cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await StaffLogin.GetAsync(client, "/api/staff/forms", cookie)).StatusCode);
    }

    [Fact]
    public async Task The_default_is_sixty_a_minute()
    {
        using var client = ClientWithLimit(null, out var factory);   // the test host raises the ceiling; clear that to see the default
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync());

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 61; i++) codes.Add((await StaffLogin.GetAsync(client, "/api/staff/forms", cookie)).StatusCode);

        Assert.True(codes.Count(c => c == HttpStatusCode.OK) == 60, $"first codes: {string.Join(",", codes.Take(4))}; ok={codes.Count(c => c == HttpStatusCode.OK)}");
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[^1]);
    }
}
