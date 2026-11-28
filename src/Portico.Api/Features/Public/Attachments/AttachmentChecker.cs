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

    /// <summary>W2.10 red stub.</summary>
    public static string FormatSizeAgainst(long bytes, long limit) => FormatSize(bytes);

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
                // A zip with an encrypted entry (a Word document with a password) is "not a type we accept" to the sniffer; the visitor is told what is actually wrong with it.
                if (type is null && HasEncryptedEntry(file))
                    errors.Add(new FieldError(field.Key, $"{name}: This file is password-protected. Upload a copy without a password."));
                else
                    errors.Add(new FieldError(field.Key, $"{name} is not a type we accept. Attach {rules.TypeList()} files."));
                continue;
            }

            // A password-protected PDF can never be scanned, so it could never be released: refuse it HERE, on the field, with what to do (not later, as a file that stays "not checked").
            // A PDF that could not even be READ is refused too (it cannot be shown to be unencrypted), but the visitor is not told something false about it: it says so, and to try again.
            if (type == FileSniffer.Pdf)
            {
                var state = ProbePdf(file, out var failureKind);
                if (state == FileSniffer.PdfEncryption.Encrypted)
                {
                    errors.Add(new FieldError(field.Key, $"{name}: This PDF is password-protected. Upload a copy without a password."));
                    continue;
                }
                if (state == FileSniffer.PdfEncryption.Unreadable)
                {
                    // The kind of failure and the form's own field key: no file name, no exception text (it can carry a path), nothing of the visitor's.
                    log?.LogWarning("An uploaded PDF could not be read to check it for a password, so it was refused (field {Field}, failure {Failure})", field.Key, failureKind);
                    errors.Add(new FieldError(field.Key, $"{name}: We could not read this file. Try attaching it again."));
                    continue;
                }
            }

            accepted.Add(new AcceptedFile(field, name, type, file.Length, file.Open));
        }

        return errors.Count > 0 ? new AttachmentCheck([], errors) : new AttachmentCheck(accepted, errors);
    }

    /// <summary>Opens the file for the encryption look; a file that cannot even be OPENED is unreadable like one that fails mid-read.</summary>
    private static FileSniffer.PdfEncryption ProbePdf(IncomingFile file, out string? failureKind)
    {
        Stream stream;
        try { stream = file.Open(); }
        catch (Exception e) when (FileSniffer.IsReadFailure(e)) { failureKind = e.GetType().Name; return FileSniffer.PdfEncryption.Unreadable; }
        using (stream) return FileSniffer.CheckPdfEncryption(stream, out failureKind);
    }

    private static bool HasEncryptedEntry(IncomingFile file)
    {
        try { using var stream = file.Open(); return FileSniffer.HasEncryptedZipEntry(stream); }
        catch (Exception e) when (FileSniffer.IsReadFailure(e)) { return false; }
    }
}
