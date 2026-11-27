// Server-side validation of a submission against the stored schema.
//
// The browser's checks are a courtesy; this is the control. It enforces, from the schema alone:
// required fields, types, enums, numeric bounds and lengths. A name the schema does not define is
// REJECTED, never stripped, so a typo or a probe is visible instead of silently dropped. Each
// field appears at most once.
//
// Input is (name, value) pairs of strings whatever the transport: the HTML form and the JSON
// endpoint both reduce to that, so the two cannot validate differently.
using System.Globalization;
using System.Text.RegularExpressions;

namespace Portico.Api.Features.Public;

public sealed record FieldError(string? FieldKey, string Message);

public sealed record ValidationOutcome(IReadOnlyDictionary<string, object> Data, IReadOnlyList<FieldError> Errors)
{
    /// <summary>STUB for the red run: round 0 had no cap, so every error is "all".</summary>
    public IReadOnlyList<FieldError> AllErrors => Errors;
    public bool IsValid => Errors.Count == 0;
}

public static partial class FormValidator
{
    public const int DefaultTextLength = 2_000;
    public const int DefaultTextareaLength = 10_000;
    /// <summary>No schema can raise a limit past this; it bounds what one submission can store.</summary>
    public const int HardMaxLength = 10_000;

    public static string UnknownFieldMessage(string name) => $"Unrecognised field: {name}";

    public static ValidationOutcome Validate(FormSchema schema, IReadOnlyList<KeyValuePair<string, string?>> submitted)
    {
        var errors = new List<FieldError>();
        var byKey = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var (name, value) in submitted)
        {
            var field = schema.Find(name);
            if (field is null || !field.IsCollected)
            {
                errors.Add(new FieldError(null, UnknownFieldMessage(name)));
                continue;
            }
            if (!byKey.TryAdd(name, value))
                errors.Add(new FieldError(field.Key, $"{field.Label} was sent more than once."));
        }

        var data = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var field in schema.Fields.Where(f => f.IsCollected))
        {
            byKey.TryGetValue(field.Key, out var raw);
            if (errors.Any(e => e.FieldKey == field.Key)) continue;   // already reported as a duplicate

            var (value, error) = ValidateField(field, raw);
            if (error is not null) errors.Add(new FieldError(field.Key, error));
            else if (value is not null) data[field.Key] = value;
        }

        // A required attachment cannot be satisfied by this slice; say so rather than pass it.
        foreach (var f in schema.Fields.Where(f => !f.IsCollected && f.Required))
            errors.Add(new FieldError(null, $"{f.Label} is required, but attachments are not available yet."));

        return new ValidationOutcome(data, errors);
    }

    private static (object? Value, string? Error) ValidateField(FormField f, string? raw)
    {
        if (raw is not null && HasForbiddenControl(raw, f.Type == FieldTypes.Textarea))
            return (null, $"{f.Label} contains characters that are not allowed.");

        var text = raw?.Trim();

        if (f.Type == FieldTypes.Checkbox)
        {
            var ticked = text switch
            {
                null or "" or "false" => false,
                "on" or "true" => true,
                _ => (bool?)null,
            };
            if (ticked is null) return (null, $"{f.Label} must be ticked or left blank.");
            if (f.Required && ticked == false) return (null, $"{f.Label} must be confirmed.");
            return (ticked.Value, null);
        }

        if (string.IsNullOrEmpty(text))
            return f.Required ? (null, $"{f.Label} is required.") : (null, null);

        var maxLength = Math.Min(f.MaxLength ?? (f.Type == FieldTypes.Textarea ? DefaultTextareaLength : DefaultTextLength), HardMaxLength);
        if (text.Length > maxLength) return (null, $"{f.Label} must be {maxLength} characters or fewer.");

        switch (f.Type)
        {
            case FieldTypes.Text:
            case FieldTypes.Textarea:
                return (text, null);

            case FieldTypes.Email:
                return text.Length <= 254 && EmailPattern().IsMatch(text)
                    ? (text, null)
                    : (null, $"{f.Label} must be a valid email address.");

            case FieldTypes.Phone:
                return PhonePattern().IsMatch(text) && text.Count(char.IsAsciiDigit) is >= 7 and <= 15
                    ? (text, null)
                    : (null, $"{f.Label} must be a valid phone number.");

            case FieldTypes.Url:
                return Uri.TryCreate(text, UriKind.Absolute, out var uri)
                       && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host) && text.Length <= 2_000
                    ? (text, null)
                    : (null, $"{f.Label} must be a web address starting with http:// or https://.");

            case FieldTypes.Date:
                return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? (text, null)
                    : (null, $"{f.Label} must be a real date in the form YYYY-MM-DD.");

            case FieldTypes.Number:
            {
                if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var n))
                    return (null, $"{f.Label} must be a number.");
                if (f.Min is { } min && n < min) return (null, $"{f.Label} must be {Invariant.Format(min)} or more.");
                if (f.Max is { } max && n > max) return (null, $"{f.Label} must be {Invariant.Format(max)} or less.");
                return n == decimal.Truncate(n) && n is >= long.MinValue and <= long.MaxValue ? ((long)n, null) : (n, null);
            }

            case FieldTypes.Select:
                return f.Options.Contains(text, StringComparer.Ordinal)
                    ? (text, null)
                    : (null, $"{f.Label} must be one of the listed options.");

            default:
                return (null, $"{f.Label} has a type this form cannot check.");
        }
    }

    /// <summary>NUL and other control characters never belong in a registration (NUL would also fail jsonb storage).</summary>
    private static bool HasForbiddenControl(string s, bool allowNewlines)
    {
        foreach (var c in s)
            if (char.IsControl(c) && !(allowNewlines && c is '\n' or '\r' or '\t'))
                return true;
        return false;
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^\+?[0-9 ().\-]{7,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();
}
