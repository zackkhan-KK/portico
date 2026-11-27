// Private tenants for tests that need "another organisation" (docs/reviews/W4.2-round1.md, ruling R2).
//
// The fixture database is shared by every test class, so a test must not assert that a SHARED tenant (othercity,
// brandtown, sampletown) is empty, and must not give one a form that another test would then trip over. A test
// that needs another tenant to own rows makes its own: this one, created once and idempotently, owned by the
// tests that name it. Its forms are seeded here and nowhere else.
using Dapper;

namespace Portico.Api.Tests.Infrastructure;

public static class PrivateTenant
{
    /// <summary>The other organisation in the staff queue and document tests.</summary>
    public const string DocsSlug = "docscity";

    public const string FormKey = "commercial_registration";

    /// <summary>The tenant id, creating the tenant and its one active form if they do not exist yet.</summary>
    public static async Task<Guid> EnsureAsync(PorticoFixture fx, string slug = DocsSlug, string? schemaJson = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("insert into tenant (slug, name) values (@slug, @name) on conflict (slug) do nothing", new { slug, name = $"City of {slug}" });
        var id = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = @slug", new { slug });
        await db.ExecuteAsync("""
            insert into form_definition (tenant_id, key, version, title, schema, is_active)
            values (@id, @FormKey, 1, 'Business Registration', coalesce(@schemaJson, '{"sections":[{"title":"Business","fields":[{"key":"legal_name","label":"Legal business name","type":"text"},{"key":"employees","label":"Number of employees","type":"number"}]}]}')::jsonb, true)
            on conflict do nothing
            """, new { id, FormKey, schemaJson });
        return id;
    }
}
