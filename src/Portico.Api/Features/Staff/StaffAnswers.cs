// What a submission's stored answers look like to a staff reader: each value with the label its form gave it, in the
// form's own order, in words. The browser holds no label table and no special-cased key.
//
// Pure functions of the form schema and the stored data, so they are unit tested without a database. A schema that
// is missing or unreadable is never an error: the keys are shown with a readable form of their name.
using System.Globalization;
using System.Text.Json;

namespace Portico.Api.Features.Staff;

public sealed record AnswerEntry(string Key, string Label, string Value);

public static class StaffAnswers
{
    public const string NotProvided = "Not provided";

    public static IReadOnlyList<AnswerEntry> Build(string? schemaJson, string dataJson)
    {
        JsonElement data;
        try { data = JsonDocument.Parse(dataJson).RootElement.Clone(); }
        catch (JsonException) { return []; }
        if (data.ValueKind != JsonValueKind.Object) return [];

        var labels = Labels(schemaJson);
        var present = data.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

        var answers = new List<AnswerEntry>();
        // The form's order first, for the keys this submission actually has.
        foreach (var (key, label) in labels)
            if (present.Remove(key, out var value)) answers.Add(new AnswerEntry(key, label, Words(value)));
        // Then anything the form does not describe (an older version, an extra), in stored order, readable.
        foreach (var (key, value) in data.EnumerateObject().Where(p => present.ContainsKey(p.Name)).Select(p => (p.Name, p.Value)))
            answers.Add(new AnswerEntry(key, Humanize(key), Words(value)));
        return answers;
    }

    /// <summary>The form's field keys and labels, in order, from sections[].fields[] and/or a top-level fields[].</summary>
    private static List<(string Key, string Label)> Labels(string? schemaJson)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(schemaJson)) return result;
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            var root = doc.RootElement;

            if (root.TryGetProperty("sections", out var sections) && sections.ValueKind == JsonValueKind.Array)
                foreach (var section in sections.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
                    AddFields(section, result);
            AddFields(root, result);
        }
        catch (JsonException) { /* an unreadable schema is a schema with no labels */ }
        return result;
    }

    private static void AddFields(JsonElement holder, List<(string, string)> into)
    {
        if (!holder.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array) return;
        foreach (var field in fields.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object))
        {
            if (!field.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String) continue;
            var k = key.GetString()!;
            var label = field.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(l.GetString())
                ? l.GetString()!
                : Humanize(k);
            if (!into.Any(e => e.Item1 == k)) into.Add((k, label));
        }
    }

    /// <summary>A value as a person would read it: Yes/No, "Not provided", lists joined, objects as "Name: value".</summary>
    public static string Words(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => NotProvided,
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Number => value.GetRawText().Contains('E') || value.GetRawText().Contains('e')
            ? value.GetDouble().ToString("0.################", CultureInfo.InvariantCulture)
            : value.GetRawText(),
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? NotProvided : value.GetString()!,
        JsonValueKind.Array => value.GetArrayLength() == 0
            ? NotProvided
            : string.Join(", ", value.EnumerateArray().Select(Words)),
        JsonValueKind.Object => value.EnumerateObject().Any()
            ? string.Join("; ", value.EnumerateObject().Select(p => $"{Humanize(p.Name)}: {Words(p.Value)}"))
            : NotProvided,
        _ => NotProvided,
    };

    /// <summary>street_address_line_1 becomes "Street address line 1".</summary>
    public static string Humanize(string key)
    {
        var text = key.Replace('_', ' ').Replace('-', ' ').Trim();
        return text.Length == 0 ? key : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
