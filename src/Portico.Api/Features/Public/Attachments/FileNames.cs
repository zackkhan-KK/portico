// A file name is DISPLAY TEXT, never a path. It is reduced to its last segment and stripped of control,
// formatting (bidirectional overrides, zero-width) and separator characters, so it cannot reach a file
// system call or reorder text in a staff queue. Storage never uses it: files live under a random key.
using System.Globalization;
using System.Text;

namespace Portico.Api.Features.Public.Attachments;

public static class FileNames
{
    public const int MaxLength = 100;
    public const string Placeholder = "file";

    public static string Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Placeholder;

        var kept = new StringBuilder(raw.Length);
        foreach (var rune in raw.EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control:
                case UnicodeCategory.Format:
                case UnicodeCategory.LineSeparator:
                case UnicodeCategory.ParagraphSeparator:
                case UnicodeCategory.Surrogate:
                    continue;
            }
            if (rune.Value == 0xFFFD) continue;        // what an unpaired surrogate becomes when enumerated
            kept.Append(rune.ToString());
        }

        var name = kept.ToString();
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        if (name.Length == 0 || name.All(c => c == '.')) return Placeholder;

        name = name.Normalize(NormalizationForm.FormC);
        if (name.Length <= MaxLength) return name;

        var ext = Path.GetExtension(name);
        if (ext.Length is 0 or > 10) ext = "";
        return FormValidator.CutKeepingPairs(name, MaxLength - ext.Length) + ext;
    }
}
