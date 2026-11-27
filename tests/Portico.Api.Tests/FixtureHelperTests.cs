// The fixture's one idempotent form-definition helper, shared by every test that needs a submission in a tenant that the
// seed gave no form (W4.2 uses the same helper). A helper that silently inserts nothing made the cross-tenant submission
// tests assert about Guid.Empty; this one cannot.
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class FixtureHelperTests(PorticoFixture fx)
{
    [Fact]
    public async Task EnsureFormDefinition_is_idempotent_and_returns_the_active_definition()
    {
        var first = await fx.EnsureFormDefinitionAsync(fx.OtherCityId, "commercial_registration");
        var second = await fx.EnsureFormDefinitionAsync(fx.OtherCityId, "commercial_registration");
        var other = await fx.EnsureFormDefinitionAsync(fx.OtherCityId, "another_form_key");

        Assert.NotEqual(Guid.Empty, first);
        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>(
            "select count(*) from form_definition where tenant_id = @t and key = 'commercial_registration' and is_active", new { t = fx.OtherCityId }));
    }

    [Fact]
    public async Task EnsureFormDefinition_returns_the_seeded_definition_for_a_tenant_that_has_one()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var seeded = await db.ExecuteScalarAsync<Guid>(
            "select id from form_definition where tenant_id = @t and key = 'commercial_registration' and is_active", new { t = fx.LakeForestId });

        Assert.Equal(seeded, await fx.EnsureFormDefinitionAsync(fx.LakeForestId, "commercial_registration"));
    }
}
