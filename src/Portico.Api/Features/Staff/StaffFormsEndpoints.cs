// GET /api/staff/forms: the forms this organisation has (active ones), each with its title and the words it uses for the
// five statuses. The review console builds its Form and Status filters from this, so the labels it shows are the
// form's, never a copy held in the browser. No tenant filter (RLS scopes form_definition), no audit row: a form
// definition holds no personal data.
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;

namespace Portico.Api.Features.Staff;

public sealed class StaffFormsEndpoints : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapApiGroup("/api/staff/forms")
            .MapGet("", ListAsync)
            .RequireStaff(StaffRole.Viewer);
    }

    public sealed record FormItem(string Key, string Title, IReadOnlyList<StatusLabel> Statuses);

    private sealed record FormRow(string Key, string Title, string Schema);

    private static async Task<IResult> ListAsync(RequestDb db, CancellationToken ct)
    {
        var rows = await db.QueryAsync<FormRow>(
            "select key, title, schema::text as schema from form_definition where is_active order by title, key", null, ct);
        return Results.Ok(new { items = rows.Select(r => new FormItem(r.Key, r.Title, FormStatuses.For(r.Schema))).ToList() });
    }
}
