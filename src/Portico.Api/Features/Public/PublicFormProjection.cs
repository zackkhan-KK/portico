// What a public client may learn about a form: an ALLOW-LIST of properties, each TYPE-CHECKED, not the
// stored schema. The stored schema carries internal wiring (maps_to names the business column a value lands
// in; on_accepted names what the City generates) that is nobody's business outside the City. A property
// added to the schema later stays invisible until it is added here on purpose, and a listed property of the
// wrong type (an object where a label belongs) is dropped rather than copied, so a mis-published schema
// cannot smuggle structure to the public through an allowed name.
using System.Text.Json;

namespace Portico.Api.Features.Public;

public static class PublicFormProjection
{
    private static readonly (string Name, JsonValueKind[] Kinds)[] FieldProperties =
    [
        ("key", [JsonValueKind.String]),
        ("label", [JsonValueKind.String]),
        ("type", [JsonValueKind.String]),
        ("help", [JsonValueKind.String]),
        ("required", [JsonValueKind.True, JsonValueKind.False]),
        // A default is a scalar: text, a number, or true/false for a checkbox. Never an object or array.
        ("default", [JsonValueKind.String, JsonValueKind.Number, JsonValueKind.True, JsonValueKind.False]),
        ("min", [JsonValueKind.Number]),
        ("max", [JsonValueKind.Number]),
        ("max_length", [JsonValueKind.Number]),
    ];

    public static JsonElement Build(FormSchema schema)
    {
        using var source = JsonDocument.Parse(schema.Json);
        var root = source.RootElement;

        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            CopyString(w, root, "description");

            w.WriteStartArray("sections");
            foreach (var section in root.GetProperty("sections").EnumerateArray())
            {
                w.WriteStartObject();
                CopyString(w, section, "title");
                w.WriteStartArray("fields");
                if (section.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                    foreach (var field in fields.EnumerateArray())
                    {
                        w.WriteStartObject();
                        foreach (var (name, kinds) in FieldProperties)
                            if (field.TryGetProperty(name, out var value) && kinds.Contains(value.ValueKind)) { w.WritePropertyName(name); value.WriteTo(w); }
                        CopyOptions(w, field);
                        w.WriteEndObject();
                    }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // The labels a visitor later sees against their submission; not what happens on each transition.
            // An entry needs a text key AND a text label, or it is skipped whole.
            if (root.TryGetProperty("statuses", out var statuses) && statuses.ValueKind == JsonValueKind.Array)
            {
                w.WriteStartArray("statuses");
                foreach (var status in statuses.EnumerateArray())
                {
                    if (!IsString(status, "key") || !IsString(status, "label")) continue;
                    w.WriteStartObject();
                    w.WriteString("key", status.GetProperty("key").GetString());
                    w.WriteString("label", status.GetProperty("label").GetString());
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
    }

    private static bool IsString(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String;

    private static void CopyString(Utf8JsonWriter w, JsonElement from, string name)
    {
        if (IsString(from, name)) w.WriteString(name, from.GetProperty(name).GetString());
    }

    /// <summary>Only the text entries of an options list; anything else in it is dropped.</summary>
    private static void CopyOptions(Utf8JsonWriter w, JsonElement field)
    {
        if (!field.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) return;
        var texts = options.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.String).Select(o => o.GetString()!).ToList();
        if (texts.Count == 0) return;
        w.WriteStartArray("options");
        foreach (var t in texts) w.WriteStringValue(t);
        w.WriteEndArray();
    }
}
