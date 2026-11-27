// Round 3 (docs/reviews/W2.1-round3.md), items 1 and 2. DB-backed.
//
// Item 1 restores the real cross-tenant test. Since the fixture gained a second tenant with a form of the same
// key, "a tenant that owns NO such form" proves only "unknown key, 404". These tests use a tenant that owns
// the SAME form key, post sampletown's antiforgery token, cookie, idempotency key and form_version to it, and
// check that nothing of sampletown's is read, written or echoed.
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicRegistrationRound3Tests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";
    private const string OtherSlug = "samekeytown";
    private const string OtherTitle = "Samekey Town Registration";
    private const string OtherDescription = "Samekey Town intake only.";

    // Strings that exist ONLY in sampletown's copy of the seed. Seeing one on samekeytown's page means a read leaked.
    private const string SampletownTitle = "Business Registration Form";
    private const string SampletownDescription = "Registration is voluntary and free";

    private async Task<Guid> EnsureSameKeyTenantAsync()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("insert into tenant (slug, name) values (@OtherSlug, 'Samekey Town') on conflict (slug) do nothing", new { OtherSlug });
        var other = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = @OtherSlug", new { OtherSlug });
        // The SAME fields and the SAME key and version as sampletown's form, with its own title and description.
        await db.ExecuteAsync("""
            insert into form_definition (tenant_id, key, version, title, is_active, schema)
            select @other, f.key, f.version, @OtherTitle, true, jsonb_set(f.schema, '{description}', to_jsonb(@OtherDescription::text))
            from form_definition f
            where f.tenant_id = @sample and f.key = 'commercial_registration'
              and not exists (select 1 from form_definition x where x.tenant_id = @other and x.key = f.key and x.version = f.version)
            """, new { other, sample, OtherTitle, OtherDescription });
        return other;
    }

    private async Task<long> RowsNamedAsync(Guid tenant, string legalName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from submission where tenant_id = @tenant and data->>'legal_name' = @legalName", new { tenant, legalName });
    }

    [Fact]
    public async Task A_valid_post_made_with_sampletowns_page_to_a_tenant_with_the_same_form_key_lands_in_that_tenant_only()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        var other = await EnsureSameKeyTenantAsync();
        var name = $"Same Key Cross Post {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(fx.ClientFor(PublicForms.Slug), Commercial);   // sampletown's token, cookie, key and version

        var response = await page.PostAsync(fx.ClientFor(OtherSlug), Commercial, PublicForms.ValidCommercial(name));
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, await RowsNamedAsync(sample, name));                       // nothing under sampletown
        Assert.Equal(1, await RowsNamedAsync(other, name));                        // it carries the POSTING tenant's id
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(other, await db.ExecuteScalarAsync<Guid>(
            "select b.tenant_id from business b join submission s on s.business_id = b.id where s.idempotency_key = @key", new { key = page.IdempotencyKey }));
        Assert.Equal(other, await db.ExecuteScalarAsync<Guid>(
            "select f.tenant_id from submission s join form_definition f on f.id = s.form_definition_id where s.idempotency_key = @key", new { key = page.IdempotencyKey }));
        Assert.DoesNotContain(SampletownTitle, html);
        Assert.DoesNotContain(SampletownDescription, html);
    }

    [Fact]
    public async Task A_refused_post_made_with_sampletowns_page_to_the_other_tenant_re_renders_the_OTHER_tenants_form_and_stores_nothing()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        var other = await EnsureSameKeyTenantAsync();
        var name = $"Same Key Refused {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(fx.ClientFor(PublicForms.Slug), Commercial);
        var fields = PublicForms.ValidCommercial(name);
        fields.Remove("contact_name");                                             // makes the post fail validation

        var response = await page.PostAsync(fx.ClientFor(OtherSlug), Commercial, fields);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(OtherTitle, html);                                         // the form it re-renders is samekeytown's
        Assert.Contains(OtherDescription, html);
        Assert.DoesNotContain(SampletownTitle, html);                              // and none of sampletown's reaches the response
        Assert.DoesNotContain(SampletownDescription, html);
        Assert.Equal(0, await RowsNamedAsync(sample, name));
        Assert.Equal(0, await RowsNamedAsync(other, name));
    }

    [Fact]
    public async Task A_GET_on_the_other_tenant_shows_only_its_own_form_even_after_sampletowns_was_read()
    {
        await PublicForms.EnsureSeededAsync(fx);
        await EnsureSameKeyTenantAsync();
        await RenderedForm.GetAsync(fx.ClientFor(PublicForms.Slug), Commercial);       // warm anything that might be shared

        var page = await RenderedForm.GetAsync(fx.ClientFor(OtherSlug), Commercial);

        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains(OtherTitle, page.Text);
        Assert.DoesNotContain(SampletownTitle, page.Text);
        Assert.DoesNotContain(SampletownDescription, page.Text);
    }

    // ---- item 2: the framework's own refusal, not the validator's ----------------------------------------------------------------

    [Fact]
    public async Task About_300_fields_are_refused_by_the_form_value_limit_before_validation_ever_runs()
    {
        // Without the limit of 256 the framework reads all 300 values (its default is 1024), the validator sees 300
        // unknown names and answers 400 WITH an error summary. Refused by the limit, the post never reaches the
        // validator: no summary, and none of the validator's wording. That difference is what this asserts, so the
        // test goes red if the limit is raised.
        await PublicForms.EnsureSeededAsync(fx);
        var client = fx.ClientFor(PublicForms.Slug);
        var name = $"Limit Check LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var many = Enumerable.Range(0, 300).ToDictionary(i => $"f.many_{i}", _ => "x");

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name), raw: many);
        var html = await response.Content.ReadAsStringAsync();

        Assert.True((int)response.StatusCode is >= 400 and < 500, $"got {(int)response.StatusCode}");
        Assert.DoesNotContain("error-summary", html);
        Assert.DoesNotContain("Unrecognised field", html);
        Assert.Equal(0, await RowsNamedAsync(await PublicForms.EnsureSeededAsync(fx), name));
    }

    [Fact]
    public async Task Fewer_fields_than_the_limit_but_still_junk_reach_the_validator_and_get_its_summary()
    {
        // The other side of the same distinction: under the limit the validator answers, with its summary. This keeps
        // the test above honest, because it shows the summary appears when the limit does not stop the post first.
        await PublicForms.EnsureSeededAsync(fx);
        var client = fx.ClientFor(PublicForms.Slug);
        var page = await RenderedForm.GetAsync(client, Commercial);
        var some = Enumerable.Range(0, 100).ToDictionary(i => $"f.some_{i}", _ => "x");

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial($"Under Limit {Guid.NewGuid():N}"), raw: some);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("error-summary", await response.Content.ReadAsStringAsync());
    }
}
