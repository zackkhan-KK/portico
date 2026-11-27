// What a form calls its statuses. Every submission has one of five stored statuses; a form definition may give each its
// own words in schema.statuses ([{ "key": "accepted", "label": "Certified — letter issued" }, ...]). The staff console
// shows those words, because a generic "Accepted" beside a form that says "Certified" is the kind of generic status
// AGENTS.md rules out. A form that names none of them, or whose `statuses` is not what it should be, gets the plain
// default; nothing here ever throws on a malformed schema.
using System.Text.Json;

namespace Portico.Api.Features.Staff;

public sealed record StatusLabel(string Key, string Label);

public static class FormStatuses
{
    /// <summary>The five stored statuses in the order work moves through them, with the plain words used when a form says nothing.</summary>
    public static readonly IReadOnlyList<StatusLabel> Defaults =
    [
        new("submitted", "Submitted"),
        new("in_review", "In review"),
        new("needs_info", "Needs more information"),
        new("accepted", "Accepted"),
        new("declined", "Declined"),
    ];

    public static string DefaultLabel(string status) =>
        Defaults.FirstOrDefault(d => d.Key == status)?.Label ?? status;

    /// <summary>All five statuses with the form's words where it has them, in work order. Never throws.</summary>
    public static IReadOnlyList<StatusLabel> For(string? schemaJson)
    {
        var named = Named(schemaJson);
        return Defaults.Select(d => named.TryGetValue(d.Key, out var label) ? new StatusLabel(d.Key, label) : d).ToList();
    }

    public static string LabelFor(string? schemaJson, string status) =>
        For(schemaJson).FirstOrDefault(s => s.Key == status)?.Label ?? DefaultLabel(status);

    private static Dictionary<string, string> Named(string? schemaJson)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(schemaJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("statuses", out var statuses)
                || statuses.ValueKind != JsonValueKind.Array) return result;
            foreach (var entry in statuses.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String) continue;
                if (!entry.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String) continue;
                var text = label.GetString()!.Trim();
                if (text.Length is > 0 and <= 120 && Defaults.Any(d => d.Key == key.GetString())) result.TryAdd(key.GetString()!, text);
            }
        }
        catch (JsonException) { /* an unreadable schema names nothing */ }
        return result;
    }
}
