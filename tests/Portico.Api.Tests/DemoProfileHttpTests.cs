// The demo, seen through the app: the real HTTP sign-in (password, then a TOTP code computed from the secret the provisioner PRINTS), the real list,
// and the tenant wall. The provisioning code is the tool's (DemoProfile.cs); the app is the product's, booted on the demo database as portico_app.
using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;
using Portico.E2eProvision;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class DemoProfileHttpTests(PorticoFixture fx)
{
    [Fact]
    public async Task The_demo_reviewer_signs_in_with_the_printed_secret_sees_seven_applications_and_cannot_reach_Lake_Forests()
    {
        var cs = await DemoDb.CreateAsync(fx, "portico_demo_http_t");
        var appCs = new NpgsqlConnectionStringBuilder(cs) { Username = "portico_app", Password = PorticoFixture.AppPassword }.ConnectionString;
        await using var factory = new PorticoApiFactory(appCs);

        // The tool's code, with the app's own hasher and TOTP service (the same key ring the app reads the secret back with).
        DemoResult result;
        Guid lakeSubmission;
        await using (var c = new NpgsqlConnection(cs))
        {
            await c.OpenAsync();
            result = await DemoProfile.RunAsync(c, factory.Services.GetRequiredService<IPasswordHasher>(), factory.Services.GetRequiredService<TotpService>());
            // A submission of another tenant, in the same database, to ask for from the demo's session.
            lakeSubmission = await c.ExecuteScalarAsync<Guid>("""
                insert into submission (tenant_id, form_definition_id, form_version, data, status)
                select t.id, f.id, f.version, '{"legal_name":"Not For Larkmoor"}'::jsonb, 'submitted'
                from tenant t join form_definition f on f.tenant_id = t.id and f.key = 'commercial_registration' and f.is_active
                where t.slug = 'lakeforest'
                returning id
                """);
        }
        var reviewer = result.Staff.Single(s => s.Role == "staff_reviewer");

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"https://{result.Slug}.portico.test"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });

        var (step1, pending) = await StaffLogin.PasswordStepAsync(client, reviewer.Email, reviewer.Password);
        Assert.Equal(HttpStatusCode.OK, step1.StatusCode);
        Assert.NotNull(pending);
        var step2 = await StaffLogin.VerifyStepAsync(client, pending!, TotpService.ComputeCode(reviewer.TotpSecret, DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.NoContent, step2.StatusCode);
        var cookie = StaffLogin.CookieHeader(step2);
        Assert.NotNull(cookie);

        // Seven applications, the seven the provisioner wrote.
        var list = await StaffLogin.GetAsync(client, "/api/staff/submissions?limit=100", cookie);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(7, items.Count);
        Assert.Equal(
            result.Records.Where(r => r.SubmissionId is not null).Select(r => r.SubmissionId!.Value).Order(),
            items.Select(i => i.GetProperty("id").GetGuid()).Order());

        // One of them opens (the control for the 404 below), with the form's own statuses from the cloned form.
        var own = await StaffLogin.GetAsync(client, $"/api/staff/submissions/{items[0].GetProperty("id").GetGuid()}", cookie);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);

        // Another tenant's submission, asked for with this tenant's valid session: not found, not forbidden, not a 500.
        var other = await StaffLogin.GetAsync(client, $"/api/staff/submissions/{lakeSubmission}", cookie);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }
}
