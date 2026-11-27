// What the shared field partial (Pages/Shared/_Field.cshtml) renders: one schema field, what the
// visitor last typed, and the error to show beneath it. Any page that renders schema fields uses it
// (public registration now; the business record editor reuses it), so labels, hints and errors are
// tied together with aria-describedby in exactly one place.
namespace Portico.Api.Features.Public;

public sealed record FieldViewModel(FormField Field, string? Value, string? Error)
{
    public bool Checked => Value is "on" or "true";
}
