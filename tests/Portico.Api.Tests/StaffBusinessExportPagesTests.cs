// Two staff pages whose controls front endpoints built elsewhere (W1.1c's claim invitation, W5.1's exports). Each control is OFFERED
// only when the app serves the endpoint behind it (the surface check), so a page never offers something that would answer 404; the
// pages are tested both ways, with the endpoint absent (as on this branch) and present (a stub that maps the same routes).
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffBusinessExportPagesTests(PorticoFixture fx)
{
    /// <summary>Maps the route W5.1 will map, answering nothing useful: only its EXISTENCE is under test. (W1.1c's claim invitation is the
    /// real endpoint on this tree: "served" leaves it in, "not served" takes its module out of the app.)</summary>
    private sealed class ServedStub : IEndpointModule
    {
        public void Map(IEndpointRouteBuilder app) => app.MapPost("/api/staff/exports", () => Results.StatusCode(202));
    }

    private HttpClient Client(bool served, out WebApplicationFactory<Program> factory)
    {
        factory = fx.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            if (served) s.AddSingleton<IEndpointModule, ServedStub>();
            else
                foreach (var d in s.Where(d => d.ServiceType == typeof(IEndpointModule) && d.ImplementationType == typeof(Portico.Api.Features.Staff.ClaimInvitationEndpoints)).ToList())
                    s.Remove(d);
        }));
        return factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://lakeforest.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
    }

    private async Task<StaffSeed> NewStaffAsync(string role)
    {
        var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = fx.Factory.Services.GetRequiredService<TotpService>();
        var secret = totp.GenerateSecret();
        var email = $"pg-{Guid.NewGuid():N}@lakeforest.test";
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@t, @email, @hash, @email, @role, @mfa, now()) returning id
            """, new { t = fx.LakeForestId, email, hash = hasher.Hash(PorticoFixture.StaffPassword), role, mfa = totp.ProtectSecret(secret) });
        return new StaffSeed(id, fx.LakeForestId, email, secret);
    }

    private async Task<Guid> BusinessAsync(string legalName, string? email, bool claimed = false)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        Guid? account = null;
        if (claimed) account = await db.ExecuteScalarAsync<Guid>("insert into business_account (tenant_id, email, status, email_verified_at) values (@t, @e, 'active', now()) returning id", new { t = fx.LakeForestId, e = BusinessLogin.NewEmail("own") });
        return await db.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, legal_name, contact_email, source, account_id) values (@t, @legalName, @email, 'migration', @account) returning id
            """, new { t = fx.LakeForestId, legalName, email, account });
    }

    private static async Task<(HttpStatusCode Status, string Html, string? Location)> Get(HttpClient c, string path, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        var r = await c.SendAsync(request);
        return (r.StatusCode, await r.Content.ReadAsStringAsync(), r.Headers.Location?.OriginalString);
    }

    // ---- /staff/businesses/{id} -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_business_page_shows_the_record_and_audits_the_read_but_offers_no_invitation_while_the_endpoint_is_not_served()
    {
        var id = await BusinessAsync("Invite Page Bakery", BusinessLogin.NewEmail("owner"));
        using var client = Client(false, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var page = await Get(client, $"/staff/businesses/{id}", admin);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Invite Page Bakery", page.Html);
        Assert.DoesNotContain("Send claim invitation", page.Html);                    // hidden behind the surface check, not shown and failing
        Assert.DoesNotContain("staff-business.js", page.Html);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'business.read' and entity_id = @id and actor_type = 'staff'", new { id }));
    }

    [Fact]
    public async Task With_the_endpoint_served_a_reviewer_is_offered_the_button_a_viewer_or_a_claimed_or_emailless_record_is_told_why_not()
    {
        var open = await BusinessAsync("Open Invite LLC", BusinessLogin.NewEmail("o"));
        var claimed = await BusinessAsync("Claimed Invite LLC", BusinessLogin.NewEmail("c"), claimed: true);
        var emailless = await BusinessAsync("No Email LLC", null);
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var reviewer = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_reviewer"));
        var viewer = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_viewer"));

        var offered = await Get(client, $"/staff/businesses/{open}", reviewer);
        var viewerSees = await Get(client, $"/staff/businesses/{open}", viewer);
        var claimedSees = await Get(client, $"/staff/businesses/{claimed}", reviewer);
        var emaillessSees = await Get(client, $"/staff/businesses/{emailless}", reviewer);

        Assert.Matches(@"<button[^>]*id=""send-invitation""[^>]*>Send claim invitation</button>", offered.Html);
        Assert.Matches(@"<p[^>]*id=""invite-status""[^>]*role=""status""", offered.Html);     // a live region from the first paint
        Assert.Contains("staff-business.js", offered.Html);
        Assert.DoesNotContain("send-invitation", viewerSees.Html);
        Assert.Contains("Reviewers and administrators can send invitations", viewerSees.Html);
        Assert.DoesNotContain("send-invitation", claimedSees.Html);
        Assert.Contains("already claimed", claimedSees.Html);
        Assert.DoesNotContain("send-invitation", emaillessSees.Html);
        Assert.Contains("no contact email", emaillessSees.Html);
    }

    [Fact]
    public async Task The_business_page_sends_a_signed_out_visitor_to_sign_in_and_another_tenants_or_a_missing_record_is_the_same_404()
    {
        var other = await PrivateTenant.EnsureAsync(fx, "bizpagecity");
        Guid foreign;
        await using (var db = await fx.OpenPrivilegedAsync())
            foreign = await db.ExecuteScalarAsync<Guid>("insert into business (tenant_id, legal_name, source) values (@t, 'Foreign Page LLC', 'migration') returning id", new { t = other });
        using var client = Client(false, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_viewer"));

        var signedOut = await Get(client, $"/staff/businesses/{foreign}", null);
        var theirs = await Get(client, $"/staff/businesses/{foreign}", cookie);
        var absent = await Get(client, $"/staff/businesses/{Guid.NewGuid()}", cookie);

        Assert.Equal(HttpStatusCode.Redirect, signedOut.Status);
        Assert.StartsWith("/staff/sign-in?next=", signedOut.Location);
        Assert.Equal(HttpStatusCode.NotFound, theirs.Status);
        Assert.Equal(HttpStatusCode.NotFound, absent.Status);
        Assert.DoesNotContain("Foreign Page LLC", theirs.Html);
    }

    // ---- /staff/exports -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_exports_page_does_not_exist_until_the_export_endpoint_is_served_so_nothing_offers_what_would_fail()
    {
        using var client = Client(false, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));

        var page = await Get(client, "/staff/exports", admin);

        Assert.Equal(HttpStatusCode.NotFound, page.Status);
    }

    [Fact]
    public async Task With_the_endpoint_served_an_admin_gets_the_request_form_and_a_viewer_or_reviewer_only_the_list()
    {
        using var client = Client(true, out var factory);
        await using var _ = factory;
        var admin = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_admin"));
        var reviewer = await StaffLogin.SignInAsync(client, await NewStaffAsync("staff_reviewer"));

        var adminPage = await Get(client, "/staff/exports", admin);
        var reviewerPage = await Get(client, "/staff/exports", reviewer);

        Assert.Equal(HttpStatusCode.OK, adminPage.Status);
        Assert.Matches(@"<label for=""export-scope"">What to export</label>", adminPage.Html);
        Assert.Matches(@"<label for=""export-format"">Format</label>", adminPage.Html);
        Assert.Matches(@"<button[^>]*type=""submit""[^>]*>Request export</button>", adminPage.Html);
        Assert.Matches(@"<p[^>]*id=""export-status""[^>]*role=""status""", adminPage.Html);
        Assert.Matches(@"id=""exports"" aria-busy=""true""", adminPage.Html);                // the loading state is on the page from the first paint
        Assert.Single(Regex.Matches(adminPage.Html, "<h1[ >]"));
        Assert.Equal(HttpStatusCode.OK, reviewerPage.Status);
        Assert.DoesNotContain("Request export", reviewerPage.Html);
        Assert.Contains("Only an administrator can request or download", reviewerPage.Html);
    }

    [Fact]
    public async Task The_exports_page_sends_a_signed_out_visitor_to_sign_in()
    {
        using var client = Client(true, out var factory);
        await using var _ = factory;

        var page = await Get(client, "/staff/exports", null);

        Assert.Equal(HttpStatusCode.Redirect, page.Status);
        Assert.StartsWith("/staff/sign-in?next=", page.Location);
    }
}
