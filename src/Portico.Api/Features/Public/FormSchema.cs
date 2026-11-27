// A form_definition.schema, parsed once into a typed model.
//
// This is the ONLY place that knows what a schema looks like. The page renders from it and the
// validator enforces it; neither knows a form key, a field key or a tenant. A schema this
// parser does not fully understand is refused whole, so a mis-published form is unavailable
// rather than quietly half-validated.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Portico.Api.Features.Public;

public static class FieldTypes
{
    public const string Text = "text";
    public const string Textarea = "textarea";
    public const string Email = "email";
    public const string Phone = "phone";
    public const string Url = "url";
    public const string Number = "number";
    public const string Date = "date";
    public const string Select = "select";
    public const string Checkbox = "checkbox";
    /// <summary>Attachments. Rendered and accepted by the upload slice (W2.2), not by this one.</summary>
    public const string FileMulti = "file_multi";

    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
        { Text, Textarea, Email, Phone, Url, Number, Date, Select, Checkbox, FileMulti };
}

public sealed record FormField(
    string Key,
    string Label,
    string Type,
    bool Required,
    string? Help,
    IReadOnlyList<string> Options,
    string? Default,
    decimal? Min,
    decimal? Max,
    int? MaxLength,
    string? MapsTo,
    IReadOnlyList<string> Accept,
    int? MaxFiles,
    long? MaxBytes)
{
    /// <summary>An attachment field: its files arrive as multipart file parts, never as form values.</summary>
    public bool IsFile => Type == FieldTypes.FileMulti;

    /// <summary>Whether a visitor can supply this field through the pages and JSON endpoint of this slice.</summary>
    public bool IsCollected => Type != FieldTypes.FileMulti;

    /// <summary>
    /// The HTML autocomplete token (WCAG 1.3.5), from what the field maps to, so a browser can fill name,
    /// organisation and address fields. With no recognised mapping it falls back to the field type
    /// (email, phone, url) and otherwise has none: a wrong token is worse than no token.
    /// </summary>
    public string? Autocomplete => MapsTo switch
    {
        "business.legal_name" => "organization",
        "business.contact_name" => "name",
        "business.address_line1" => "address-line1",
        "business.address_line2" => "address-line2",
        "business.city" => "address-level2",
        "business.state" => "address-level1",
        "business.postal_code" => "postal-code",
        "business.contact_email" => "email",
        "business.contact_phone" => "tel",
        "business.website" => "url",
        _ => Type switch
        {
            FieldTypes.Email => "email",
            FieldTypes.Phone => "tel",
            FieldTypes.Url => "url",
            _ => null,
        },
    };

    public bool DefaultChecked => Type == FieldTypes.Checkbox && Default is "true";
}

public sealed record FormSection(string Title, IReadOnlyList<FormField> Fields);

public sealed class FormSchemaException(string message) : Exception(message);

public sealed class FormSchema
{
    private static readonly Regex KeyPattern = new(@"\A[a-z][a-z0-9_]{0,63}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string? Description { get; }
    public IReadOnlyList<FormSection> Sections { get; }
    public IReadOnlyList<FormField> Fields { get; }

    /// <summary>The schema exactly as stored, for clients that render it themselves.</summary>
    public string Json { get; }

    private FormSchema(string json, string? description, IReadOnlyList<FormSection> sections)
    {
        Json = json;
        Description = description;
        Sections = sections;
        Fields = sections.SelectMany(s => s.Fields).ToList();
    }

    public FormField? Find(string key) => Fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal));

    public static FormSchema Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException e) { throw new FormSchemaException($"schema is not valid JSON: {e.Message}"); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormSchemaException("schema must be an object");
            if (!root.TryGetProperty("sections", out var sectionsEl) || sectionsEl.ValueKind != JsonValueKind.Array)
                throw new FormSchemaException("schema has no sections");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var sections = new List<FormSection>();
            foreach (var s in sectionsEl.EnumerateArray())
            {
                var title = Str(s, "title") ?? "";
                var fields = new List<FormField>();
                if (s.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Array)
                    foreach (var f in fieldsEl.EnumerateArray())
                    {
                        var field = ParseField(f);
                        if (!seen.Add(field.Key)) throw new FormSchemaException($"duplicate field key '{field.Key}'");
                        fields.Add(field);
                    }
                sections.Add(new FormSection(title, fields));
            }

            var schema = new FormSchema(json, Str(root, "description"), sections);

            // public_submit creates the business row, and legal_name is NOT NULL there.
            if (!schema.Fields.Any(f => f.MapsTo == "business.legal_name" && f.Required && f.IsCollected))
                throw new FormSchemaException("no required field maps to business.legal_name");
            return schema;
        }
    }

    private static FormField ParseField(JsonElement f)
    {
        var key = Str(f, "key") ?? throw new FormSchemaException("a field has no key");
        if (!KeyPattern.IsMatch(key)) throw new FormSchemaException($"field key '{key}' is not a lowercase identifier");
        var label = Str(f, "label");
        if (string.IsNullOrWhiteSpace(label)) throw new FormSchemaException($"field '{key}' has no label");
        var type = Str(f, "type") ?? FieldTypes.Text;
        if (!FieldTypes.Known.Contains(type)) throw new FormSchemaException($"field '{key}' has unsupported type '{type}'");

        var options = new List<string>();
        if (f.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
            foreach (var o in opts.EnumerateArray())
                if (o.ValueKind == JsonValueKind.String) options.Add(o.GetString()!);
        if (type == FieldTypes.Select && options.Count == 0) throw new FormSchemaException($"select '{key}' has no options");

        string? def = null;
        if (f.TryGetProperty("default", out var d))
            def = d.ValueKind switch
            {
                JsonValueKind.String => d.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => d.GetRawText(),
                _ => null,
            };

        return new FormField(
            key, label, type,
            Required: f.TryGetProperty("required", out var r) && r.ValueKind == JsonValueKind.True,
            Help: Str(f, "help"),
            Options: options,
            Default: def,
            Min: Num(f, "min"),
            Max: Num(f, "max"),
            MaxLength: Num(f, "max_length") is { } ml && ml is >= 1 and <= 100_000 ? (int)ml : null,
            MapsTo: Str(f, "maps_to"),
            Accept: StringList(f, "accept"),
            MaxFiles: Num(f, "max_files") is { } mf && mf is >= 1 and <= 50 ? (int)mf : null,
            MaxBytes: Num(f, "max_bytes") is { } mb && mb >= 1 ? (long)mb : null);
    }

    private static List<string> StringList(JsonElement e, string name)
    {
        var list = new List<string>();
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString()!);
        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) ? n : null;
}

/// <summary>Invariant helpers shared by the parser and the validator.</summary>
internal static class Invariant
{
    public static string Format(decimal n) => n.ToString(CultureInfo.InvariantCulture);
}
