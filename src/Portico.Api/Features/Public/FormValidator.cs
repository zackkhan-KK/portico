// Server-side validation of a submission against the stored schema.
//
// The browser's checks are a courtesy; this is the control. It enforces, from the schema alone:
// required fields, types, enums, numeric bounds and lengths. A name the schema does not define is
// REJECTED, never stripped, so a typo or a probe is visible instead of silently dropped. Each
// field appears at most once.
//
// Input is (name, value) pairs of strings whatever the transport: the HTML form and the JSON
// endpoint both reduce to that, so the two cannot validate differently.
//
// Messages tell the visitor what to do ("Enter ...", "Select ..."), not just that they were wrong.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Portico.Api.Features.Public;

public sealed record FieldError(string? FieldKey, string Message);

/// <param name="Errors">What the summary shows: at most <see cref="FormValidator.MaxReportedErrors"/>, then "and N more".</param>
/// <param name="AllErrors">Every field error, so each invalid field is still marked inline.</param>
public sealed record ValidationOutcome(IReadOnlyDictionary<string, object> Data, IReadOnlyList<FieldError> Errors, IReadOnlyList<FieldError> AllErrors)
{
    public bool IsValid => AllErrors.Count == 0;
}

public static partial class FormValidator
{
    public const int DefaultTextLength = 2_000;
    public const int DefaultTextareaLength = 10_000;
    /// <summary>No schema can raise a limit past this; it bounds what one submission can store.</summary>
    public const int HardMaxLength = 10_000;
    /// <summary>A flood of bad input is answered with a short list, not a page the size of the attack.</summary>
    public const int MaxReportedErrors = 20;
    public const int MaxEchoedNameLength = 80;

    public static string UnknownFieldMessage(string name) => $"Unrecognised field: {Clip(name)}";

    /// <summary>
    /// A name cut for echoing back. It is never cut INSIDE a surrogate pair: a lone surrogate is not valid
    /// Unicode, and putting one in a response made the JSON writer throw (a 500 an anonymous caller could trigger).
    /// </summary>
    /// <summary>The first `length` UTF-16 units of the text, one fewer if that would end between the halves of a pair.</summary>
    public static string CutKeepingPairs(string text, int length)
    {
        if (text.Length <= length) return text;
        var cut = char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        return text[..cut];
    }

    public static string Clip(string name)
    {
        if (name.Length <= MaxEchoedNameLength) return name;
        var cut = char.IsHighSurrogate(name[MaxEchoedNameLength - 1]) ? MaxEchoedNameLength - 1 : MaxEchoedNameLength;
        return name[..cut] + "...";
    }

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

        // Attachment fields are not form values: their files arrive as multipart parts and are checked by
        // AttachmentChecker (the page) or refused outright (the JSON endpoint). A VALUE posted under a file
        // field's name is still an unknown field, above.

        return new ValidationOutcome(data, Cap(errors), errors);
    }

    /// <summary>The same cap for every list a client is shown, validator and JSON reader alike.</summary>
    public static IReadOnlyList<FieldError> Cap(IReadOnlyList<FieldError> errors)
    {
        if (errors.Count <= MaxReportedErrors) return errors;
        var shown = errors.Take(MaxReportedErrors).ToList();
        shown.Add(new FieldError(null, $"and {errors.Count - MaxReportedErrors} more"));
        return shown;
    }

    private static (object? Value, string? Error) ValidateField(FormField f, string? raw)
    {
        if (raw is not null && HasForbiddenCharacter(raw, f.Type == FieldTypes.Textarea))
            return (null, $"Remove special characters from {f.Label}");

        var text = raw?.Trim();

        if (f.Type == FieldTypes.Checkbox)
        {
            var ticked = text switch
            {
                null or "" or "false" => false,
                "on" or "true" => true,
                _ => (bool?)null,
            };
            if (ticked is null) return (null, $"Tick the box for \"{f.Label}\", or leave it blank.");
            if (f.Required && ticked == false) return (null, $"Tick the box to confirm: {f.Label}");
            return (ticked.Value, null);
        }

        if (string.IsNullOrEmpty(text))
        {
            if (!f.Required) return (null, null);
            return (null, f.Type switch
            {
                FieldTypes.Select => $"Select {Lower(f.Label)}",
                FieldTypes.Date => Named(f, "choose a date"),
                FieldTypes.Email => Named(f, EmailInstruction),
                _ => $"Enter {Lower(f.Label)}",
            });
        }

        var maxLength = Math.Min(f.MaxLength ?? (f.Type == FieldTypes.Textarea ? DefaultTextareaLength : DefaultTextLength), HardMaxLength);
        if (text.Length > maxLength) return (null, $"Shorten {f.Label} to {maxLength} characters or fewer");

        switch (f.Type)
        {
            case FieldTypes.Text:
            case FieldTypes.Textarea:
                return (text, null);

            case FieldTypes.Email:
                return text.Length <= 254 && EmailPattern().IsMatch(text)
                    ? (text, null)
                    : (null, Named(f, EmailInstruction));

            case FieldTypes.Phone:
                return PhonePattern().IsMatch(text) && text.Count(char.IsAsciiDigit) is >= 7 and <= 15
                    ? (text, null)
                    : (null, Named(f, "enter a phone number, like (949) 555-0100"));

            case FieldTypes.Url:
                return Uri.TryCreate(text, UriKind.Absolute, out var uri)
                       && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host) && text.Length <= 2_000
                    ? (text, null)
                    : (null, Named(f, "enter a web address starting with http:// or https://"));

            case FieldTypes.Date:
                return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? (text, null)
                    : (null, Named(f, "choose a date"));

            case FieldTypes.Number:
            {
                if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var n))
                    return (null, Named(f, "enter a number"));
                if (f.Min is { } min && n < min) return (null, Named(f, $"enter a number of {Invariant.Format(min)} or more"));
                if (f.Max is { } max && n > max) return (null, Named(f, $"enter a number of {Invariant.Format(max)} or less"));
                return n == decimal.Truncate(n) && n is >= long.MinValue and <= long.MaxValue ? ((long)n, null) : (n, null);
            }

            case FieldTypes.Select:
                return f.Options.Contains(text, StringComparer.Ordinal)
                    ? (text, null)
                    : (null, Named(f, "select one of the options"));

            default:
                return (null, $"{f.Label} has a type this form cannot check.");
        }
    }

    private const string EmailInstruction = "enter your email address, like name@example.com";

    /// <summary>
    /// "Email: enter your email address, ...". The summary lists messages as links, and a link read out of
    /// context must say WHICH field it is for; an instruction alone does not.
    /// </summary>
    private static string Named(FormField f, string instruction) => $"{f.Label}: {instruction}";

    /// <summary>"Contact name" becomes "contact name"; "ZIP code" stays as it is.</summary>
    private static string Lower(string label) =>
        label.Length > 1 && char.IsUpper(label[0]) && char.IsLower(label[1]) ? char.ToLowerInvariant(label[0]) + label[1..] : label;

    /// <summary>
    /// Characters that never belong in a registration.
    ///  - Control characters (NUL would also fail jsonb storage): refused everywhere, except newline, carriage
    ///    return and tab in a textarea.
    ///  - Bidirectional controls (U+202A to U+202E, U+2066 to U+2069): refused EVERYWHERE, a textarea included.
    ///    They reorder text, so a name can read differently in a staff queue than it was typed.
    ///  - Zero-width non-joiner and joiner (U+200C, U+200D): ALLOWED. Persian and Indic names need them, and
    ///    emoji sequences are built with them.
    ///  - Every other format character (Cf), and line and paragraph separators (Zl, Zp): refused in
    ///    single-line fields, allowed in a textarea.
    ///  - An unpaired surrogate (Cs): refused everywhere. A valid surrogate PAIR is an ordinary character.
    /// </summary>
    private static bool HasForbiddenCharacter(string s, bool isTextarea)
    {
        var i = 0;
        while (i < s.Length)
        {
            if (Rune.DecodeFromUtf16(s.AsSpan(i), out var rune, out var consumed) != System.Buffers.OperationStatus.Done)
                return true;                                   // an unpaired surrogate, wherever it is
            i += consumed;

            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                    if (!(isTextarea && rune.Value is '\n' or '\r' or '\t')) return true;
                    break;
                case UnicodeCategory.Format:
                    if (IsBidiControl(rune.Value)) return true;
                    if (rune.Value is 0x200C or 0x200D) break;
                    if (!isTextarea) return true;
                    break;
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                    if (!isTextarea) return true;
                    break;
            }
        }
        return false;
    }

    private static bool IsBidiControl(int c) => c is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069;

    // The same exclusion set as the support address in the footer (TenantView): no list or query separators
    // and no markup characters, so an address that is echoed into a mailto: or a link cannot carry more than itself.
    [GeneratedRegex(@"\A[^@\s,;<>""?&%]+@[^@\s,;<>""?&%]+\.[^@\s,;<>""?&%]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\A\+?[0-9 ().\-]{7,30}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();
}
