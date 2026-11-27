// The rules of one attachment field, and the check that applies them to what a visitor sent.
//
// The schema says how many files, how big and which types; the SERVER caps all three (the database
// refuses documents over 10 MB and issue_upload_intent refuses types outside its list), so a schema
// can narrow but never widen. A file is judged by its sniffed type, never its name or declared type.
// The set is all or nothing: one bad file fails the field and nothing is stored.
using Portico.Api.Features.Public;

namespace Portico.Api.Features.Public.Attachments;

/// <summary>A file part as received. <paramref name="Open"/> must give a seekable stream.</summary>
public sealed record IncomingFile(string FileName, long Length, Func<Stream> Open);

public sealed record AcceptedFile(FormField Field, string DisplayName, string ContentType, long Length, Func<Stream> Open);

public sealed record AttachmentCheck(IReadOnlyList<AcceptedFile> Accepted, IReadOnlyList<FieldError> Errors);

public sealed record AttachmentRules(int MaxFiles, long MaxBytes, IReadOnlyList<string> Accept)
{
    public const long HardMaxBytes = 10 * 1024 * 1024;
    public const int DefaultMaxFiles = 5;

    /// <summary>The types issue_upload_intent (migration 004) will issue a key for. Keep in step with it.</summary>
    public static readonly IReadOnlyList<string> ServerAllowed =
        [FileSniffer.Pdf, FileSniffer.Jpeg, FileSniffer.Png, FileSniffer.Docx];

    private static readonly Dictionary<string, string> Friendly = new(StringComparer.Ordinal)
    {
        [FileSniffer.Pdf] = "PDF",
        [FileSniffer.Jpeg] = "JPEG",
        [FileSniffer.Png] = "PNG",
        [FileSniffer.Docx] = "Word (.docx)",
    };

    public static AttachmentRules For(FormField field)
    {
        var accept = field.Accept.Count == 0
            ? ServerAllowed
            : field.Accept.Where(a => ServerAllowed.Contains(a, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        return new AttachmentRules(
            field.MaxFiles ?? DefaultMaxFiles,
            Math.Min(field.MaxBytes ?? HardMaxBytes, HardMaxBytes),
            accept);
    }

    public string TypeList() => JoinOr(Accept.Select(a => Friendly.GetValueOrDefault(a, a)).ToList());

    /// <summary>Plain-language hint shown with the file input.</summary>
    public string Describe() =>
        $"{TypeList()} files. Up to {Plural(MaxFiles, "file")}, {FormatSize(MaxBytes)} each.";

    public static string FormatSize(long bytes)
    {
        var mb = bytes / 1_048_576.0;
        return mb >= 1 ? $"{(mb % 1 == 0 ? mb.ToString("0") : mb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))} MB" : $"{Math.Max(1, bytes / 1024)} KB";
    }

    public static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string JoinOr(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " or " + items[^1],
    };
}

public static class AttachmentChecker
{
    public static AttachmentCheck Check(FormField field, IReadOnlyList<IncomingFile> files, Microsoft.Extensions.Logging.ILogger? log = null)
    {
        _ = log;
        var rules = AttachmentRules.For(field);
        var errors = new List<FieldError>();

        if (files.Count > rules.MaxFiles)
        {
            errors.Add(new FieldError(field.Key,
                $"You chose {files.Count} files and you can attach up to {AttachmentRules.Plural(rules.MaxFiles, "file")}. Choose up to {AttachmentRules.Plural(rules.MaxFiles, "file")} again."));
            return new AttachmentCheck([], errors);
        }

        var accepted = new List<AcceptedFile>();
        foreach (var file in files)
        {
            var name = FileNames.Sanitize(file.FileName);

            if (file.Length == 0)
            {
                errors.Add(new FieldError(field.Key, $"{name} is empty. Choose a file that has content."));
                continue;
            }
            if (file.Length > rules.MaxBytes)
            {
                errors.Add(new FieldError(field.Key, $"{name} is larger than {AttachmentRules.FormatSize(rules.MaxBytes)}. Choose a smaller file."));
                continue;
            }

            string? type;
            using (var stream = file.Open()) type = FileSniffer.Sniff(stream);
            if (type is null || !rules.Accept.Contains(type, StringComparer.Ordinal))
            {
                errors.Add(new FieldError(field.Key, $"{name} is not a type we accept. Attach {rules.TypeList()} files."));
                continue;
            }

            // A password-protected PDF can never be scanned, so it could never be released: refuse it HERE, on the field, with what to do (not later, as a file that stays "not checked").
            if (type == FileSniffer.Pdf)
            {
                bool encrypted;
                using (var stream = file.Open()) encrypted = FileSniffer.IsEncryptedPdf(stream);
                if (encrypted)
                {
                    errors.Add(new FieldError(field.Key, $"{name}: This PDF is password-protected. Upload a copy without a password."));
                    continue;
                }
            }

            accepted.Add(new AcceptedFile(field, name, type, file.Length, file.Open));
        }

        return errors.Count > 0 ? new AttachmentCheck([], errors) : new AttachmentCheck(accepted, errors);
    }
}
