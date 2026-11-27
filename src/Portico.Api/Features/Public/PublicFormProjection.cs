// What a public client may learn about a form: an ALLOW-LIST of properties, not the stored schema.
// The stored schema carries internal wiring (maps_to names the business column a value lands in;
// on_accepted names what the City generates) that is nobody's business outside the City. A property
// added to the schema later stays invisible here until it is added to these lists on purpose.
using System.Text.Json;

namespace Portico.Api.Features.Public;

public static class PublicFormProjection
{
    private static readonly string[] FieldProperties =
        ["key", "label", "type", "required", "help", "options", "default", "min", "max", "max_length"];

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
                        foreach (var name in FieldProperties)
                            if (field.TryGetProperty(name, out var value)) { w.WritePropertyName(name); value.WriteTo(w); }
                        w.WriteEndObject();
                    }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // The labels a visitor later sees against their submission; not what happens on each transition.
            if (root.TryGetProperty("statuses", out var statuses) && statuses.ValueKind == JsonValueKind.Array)
            {
                w.WriteStartArray("statuses");
                foreach (var status in statuses.EnumerateArray())
                {
                    w.WriteStartObject();
                    foreach (var name in new[] { "key", "label" })
                        if (status.TryGetProperty(name, out var value)) { w.WritePropertyName(name); value.WriteTo(w); }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
    }

    private static void CopyString(Utf8JsonWriter w, JsonElement from, string name)
    {
        if (from.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) w.WriteString(name, v.GetString());
    }
}
