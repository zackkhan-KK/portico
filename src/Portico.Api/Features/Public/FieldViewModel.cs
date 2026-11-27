// What the shared field partial (Pages/Shared/_Field.cshtml) renders: one schema field, what the
// visitor last typed, and the errors to show beneath it. Any page that renders schema fields uses it
// (public registration now; the business record editor reuses it), so labels, hints and errors are
// tied together with aria-describedby in exactly one place.
namespace Portico.Api.Features.Public;

/// <param name="Errors">Every problem with this field, in the order to read them. A file field can have several (one per file).</param>
public sealed record FieldViewModel(FormField Field, string? Value, IReadOnlyList<string> Errors)
{
    public FieldViewModel(FormField field, string? value, string? error)
        : this(field, value, error is null ? [] : [error]) { }

    /// <summary>The first error, for callers that show one.</summary>
    public string? Error => Errors.Count > 0 ? Errors[0] : null;

    public bool Checked => Value is "on" or "true";
}
