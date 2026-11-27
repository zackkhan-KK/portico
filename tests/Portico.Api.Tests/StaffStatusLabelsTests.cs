// W4.2 round 2, blocker 1: the console says what the FORM says. A home-occupancy application that has been accepted is
// "Certified - letter issued", not the generic "Accepted" (AGENTS.md: no generic statuses). So the status labels
// come from the form definition's `statuses`, with a plain default for a form that defines none, and the console
// can list the tenant's forms to filter by.
using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffStatusLabelsTests(PorticoFixture fx)
{
    private const string Slug = "labelcity";

    /// <summary>A private tenant with two forms: one that names its statuses, one that does not, and a reviewer.</summary>
    private sealed record Town(Guid Id, StaffSeed Reviewer, Guid CertifiedSubmission, Guid PlainSubmission, Guid ReceivedSubmission);

    private static Town? _town;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private async Task<Town> TownAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_town is not null) return _town;
            await using var db = await fx.OpenPrivilegedAsync();
            var tenant = await db.ExecuteScalarAsync<Guid>("""
                insert into tenant (slug, name) values (@Slug, 'City of Label') on conflict (slug) do update set name = tenant.name returning id
                """, new { Slug });
            await db.ExecuteAsync("""
                insert into form_definition (tenant_id, key, version, title, schema, is_active) values
                  (@tenant, 'home_occupancy', 1, 'Home Occupancy Certification',
                   '{"sections":[],"statuses":[{"key":"submitted","label":"Received"},{"key":"accepted","label":"Certified — letter issued"},{"key":"declined","label":"Closed"}]}'::jsonb, true),
                  (@tenant, 'plain_form', 1, 'A Plain Form', '{"fields":[]}'::jsonb, true),
                  (@tenant, 'broken_form', 1, 'Broken Statuses', '{"statuses":{"not":"an array"}}'::jsonb, true),
                  (@tenant, 'old_form', 1, 'Retired Form', '{"statuses":[]}'::jsonb, false)
                on conflict do nothing
                """, new { tenant });

            var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
            var totp = fx.Factory.Services.GetRequiredService<TotpService>();
            var secret = totp.GenerateSecret();
            var staffId = await db.ExecuteScalarAsync<Guid>("""
                insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
                values (@tenant, 'reviewer@labelcity.test', @hash, 'Rae Reviewer', 'staff_reviewer', @mfa, now())
                on conflict (tenant_id, email) do update set display_name = excluded.display_name returning id
                """, new { tenant, hash = hasher.Hash(PorticoFixture.StaffPassword), mfa = totp.ProtectSecret(secret) });

            async Task<Guid> Submission(string form, string status) => await db.ExecuteScalarAsync<Guid>("""
                insert into submission (tenant_id, form_definition_id, form_version, data, status)
                select f.tenant_id, f.id, f.version, '{}'::jsonb, @status from form_definition f
                where f.tenant_id = @tenant and f.key = @form and f.is_active returning id
                """, new { tenant, form, status });

            _town = new Town(tenant, new StaffSeed(staffId, tenant, "reviewer@labelcity.test", secret),
                await Submission("home_occupancy", "accepted"), await Submission("plain_form", "accepted"), await Submission("home_occupancy", "submitted"));
            return _town;
        }
        finally { Gate.Release(); }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    [Fact]
    public async Task The_list_says_what_the_form_says_and_falls_back_to_plain_words_for_a_form_that_says_nothing()
    {
        var town = await TownAsync();
        var client = fx.ClientFor(Slug);
        var cookie = await StaffLogin.SignInAsync(client, town.Reviewer);

        var items = (await Json(await StaffLogin.GetAsync(client, "/api/staff/submissions?limit=100", cookie))).GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("status_label").GetString());

        Assert.Equal("Certified — letter issued", items[town.CertifiedSubmission]);
        Assert.Equal("Received", items[town.ReceivedSubmission]);
        Assert.Equal("Accepted", items[town.PlainSubmission]);   // plain_form defines no statuses
    }

    [Fact]
    public async Task The_detail_carries_the_label_the_form_title_and_every_status_the_form_names()
    {
        var town = await TownAsync();
        var client = fx.ClientFor(Slug);
        var cookie = await StaffLogin.SignInAsync(client, town.Reviewer);

        var body = await Json(await StaffLogin.GetAsync(client, $"/api/staff/submissions/{town.CertifiedSubmission}", cookie));

        Assert.Equal("Certified — letter issued", body.GetProperty("status_label").GetString());
        Assert.Equal("Home Occupancy Certification", body.GetProperty("form_title").GetString());
        var statuses = body.GetProperty("form_statuses").EnumerateArray().ToDictionary(s => s.GetProperty("key").GetString()!, s => s.GetProperty("label").GetString());
        Assert.Equal(["submitted", "in_review", "needs_info", "accepted", "declined"], statuses.Keys.ToArray());   // always all five, in work order
        Assert.Equal("Received", statuses["submitted"]);
        Assert.Equal("Certified — letter issued", statuses["accepted"]);
        Assert.Equal("Closed", statuses["declined"]);
        Assert.Equal("In review", statuses["in_review"]);        // the form did not name it: the plain word
    }

    [Fact]
    public async Task A_form_whose_statuses_are_malformed_never_breaks_the_list_or_the_detail()
    {
        var town = await TownAsync();
        await using var db = await fx.OpenPrivilegedAsync();
        var broken = await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status)
            select f.tenant_id, f.id, f.version, '{}'::jsonb, 'accepted' from form_definition f
            where f.tenant_id = @tenant and f.key = 'broken_form' returning id
            """, new { tenant = town.Id });
        var client = fx.ClientFor(Slug);
        var cookie = await StaffLogin.SignInAsync(client, town.Reviewer);

        var list = await Json(await StaffLogin.GetAsync(client, "/api/staff/submissions?limit=100&form=broken_form", cookie));
        var detail = await Json(await StaffLogin.GetAsync(client, $"/api/staff/submissions/{broken}", cookie));

        Assert.Equal("Accepted", list.GetProperty("items")[0].GetProperty("status_label").GetString());
        Assert.Equal("Accepted", detail.GetProperty("status_label").GetString());
        Assert.Equal(5, detail.GetProperty("form_statuses").GetArrayLength());
    }

    [Fact]
    public async Task The_forms_the_tenant_has_are_listed_with_their_titles_and_status_words_active_ones_only()
    {
        var town = await TownAsync();
        var client = fx.ClientFor(Slug);
        var cookie = await StaffLogin.SignInAsync(client, town.Reviewer);

        var forms = (await Json(await StaffLogin.GetAsync(client, "/api/staff/forms", cookie))).GetProperty("items").EnumerateArray().ToList();

        Assert.DoesNotContain(forms, f => f.GetProperty("key").GetString() == "old_form");   // retired
        var home = forms.Single(f => f.GetProperty("key").GetString() == "home_occupancy");
        Assert.Equal("Home Occupancy Certification", home.GetProperty("title").GetString());
        Assert.Equal("Certified — letter issued",
            home.GetProperty("statuses").EnumerateArray().Single(s => s.GetProperty("key").GetString() == "accepted").GetProperty("label").GetString());
        Assert.Equal(5, home.GetProperty("statuses").GetArrayLength());
    }

    [Fact]
    public async Task The_forms_list_is_this_tenants_alone_needs_a_session_and_writes_one_nothing()
    {
        var town = await TownAsync();
        var lake = fx.ClientFor("lakeforest");
        var lakeCookie = await StaffLogin.SignInAsync(lake, fx.LakeViewer);

        var forms = (await Json(await StaffLogin.GetAsync(lake, "/api/staff/forms", lakeCookie))).GetProperty("items").EnumerateArray()
            .Select(f => f.GetProperty("key").GetString()).ToList();

        Assert.DoesNotContain("plain_form", forms);      // labelcity's, never visible from lakeforest
        Assert.DoesNotContain("broken_form", forms);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(lake, "/api/staff/forms", null)).StatusCode);
        _ = town;
    }
}
