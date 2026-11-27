// GET and POST /register/{formKey}: the public registration page for ANY active form.
//
// Nothing in this file or its view names a form, a field or a tenant. The page is whatever
// form_definition.schema says it is, and a POST is accepted only if FormValidator accepts it
// against that same schema. Anonymous: PublicPageModel sets the unauthenticated session context.
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Web;

namespace Portico.Api.Pages.Register;

public enum RegisterView { Form, NotFound, Unavailable, Received }

[RequestSizeLimit(PostLimitBytes)]
[RequestTooLargeGuard(PostLimitBytes)]
public sealed class FormModel(PublicFormService forms, AttachmentService attachments, ILogger<FormModel> log) : PublicPageModel
{
    /// <summary>
    /// The most one POST may carry: five 10 MB files and the form. Antiforgery reads the body before any
    /// handler runs, so this cannot depend on whether THIS form has a file field; every /register POST gets it.
    /// That is a wider anonymous upload surface than text-only forms need, and it is why rate limiting
    /// (W1.1b) matters before this goes public.
    /// </summary>
    public const int PostLimitBytes = 56 * 1024 * 1024;
    public const string FieldPrefix = "f.";

    private static readonly HashSet<string> Framework = new(StringComparer.Ordinal)
        { "__RequestVerificationToken", "idempotency_key", "form_version" };

    public RegisterView View { get; private set; } = RegisterView.Form;
    public ActiveForm? Form { get; private set; }
    public string IdempotencyKey { get; private set; } = "";
    public string? Notice { get; private set; }
    public string NoticeTitlePrefix { get; private set; } = "Form updated";
    private const string FormUpdatedNotice = "This form was updated while you were filling it in. Check your answers, then submit again.";
    public string? Reference { get; private set; }

    /// <summary>What the error summary lists: at most 20, then "and N more".</summary>
    public IReadOnlyList<FieldError> Errors { get; private set; } = [];

    /// <summary>Every field error, so each invalid field is marked inline even when the summary is capped.</summary>
    public IReadOnlyList<FieldError> FieldErrors { get; private set; } = [];

    public IReadOnlyDictionary<string, string> Values { get; private set; } = new Dictionary<string, string>();

    /// <summary>Every error of one field, in the order found, for the field's own error element.</summary>
    public IReadOnlyList<string> ErrorsFor(string fieldKey) => [.. FieldErrors.Where(e => e.FieldKey == fieldKey).Select(e => e.Message)];

    /// <summary>The first error of one field (kept for callers that show one).</summary>
    public string? ErrorFor(string fieldKey) => FieldErrors.FirstOrDefault(e => e.FieldKey == fieldKey)?.Message;

    /// <summary>
    /// The page title, which a screen reader announces first on every load. A failed post says so
    /// ("Error: ...") and so does a stale form ("Form updated: ..."), because the heading alone is the
    /// same as before.
    /// </summary>
    public string PageTitle => View switch
    {
        RegisterView.Received => "Submission received",
        RegisterView.NotFound => "Form not found",
        RegisterView.Unavailable => "Form unavailable",
        _ when Notice is not null => $"{NoticeTitlePrefix}: {Form?.Title}",
        _ when Errors.Count > 0 => $"Error: {Form?.Title}",
        _ => Form?.Title ?? "Form",
    };

    public async Task<IActionResult> OnGetAsync(string formKey, CancellationToken ct)
    {
        var failure = await LoadAsync(formKey, ct);
        if (failure is not null) return failure;

        IdempotencyKey = PublicFormService.NewIdempotencyKey();
        Values = Defaults(Form!.Schema);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string formKey, CancellationToken ct)
    {
        var failure = await LoadAsync(formKey, ct);
        if (failure is not null) return failure;
        var form = Form!;

        var posted = Request.Form;
        var key = posted["idempotency_key"].ToString();

        // The version the visitor saw is the version their answers are checked against. A missing,
        // non-numeric or stale version means the form moved on (or the post is not from our page): send
        // them back to it with a fresh key rather than judge old answers by new rules.
        if (!int.TryParse(posted["form_version"], out var seenVersion) || seenVersion != form.Version)
        {
            IdempotencyKey = PublicFormService.NewIdempotencyKey();
            Values = Echo(form.Schema, posted);
            Notice = FormUpdatedNotice;
            return PageWithStatus(StatusCodes.Status409Conflict);
        }

        var errors = new List<FieldError>();
        if (!PublicFormService.IsIssuedKeyShape(key))
        {
            errors.Add(new FieldError(null, "This page was not loaded correctly. Check your answers, then submit again."));
            key = PublicFormService.NewIdempotencyKey();
        }

        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var name in posted.Keys)
        {
            if (Framework.Contains(name)) continue;
            // Only names this page itself issued (f.<field key>) are fields. A field's bare key, or
            // anything else, is an unknown field: rejected, not stripped, and never matched to a field.
            if (!name.StartsWith(FieldPrefix, StringComparison.Ordinal))
            {
                errors.Add(new FieldError(null, FormValidator.UnknownFieldMessage(name)));
                continue;
            }
            var fieldKey = name[FieldPrefix.Length..];
            var isFileField = form.Schema.Find(fieldKey) is { IsFile: true };
            foreach (var value in posted[name])
            {
                // With NO file chosen a browser still sends a part for the file input, with filename="" and no
                // bytes. ASP.NET Core does not call that a file; it arrives here as an empty form VALUE. That is
                // "nothing chosen", not a field to reject. Any non-empty value under a file field's name is still
                // refused (the validator treats it as unknown): files come as file parts, never as text.
                if (isFileField && string.IsNullOrEmpty(value)) continue;
                pairs.Add(new(fieldKey, value));
            }
        }

        var outcome = FormValidator.Validate(form.Schema, pairs);
        var all = errors.Concat(outcome.AllErrors).ToList();

        // Files. A part is accepted only for an attachment field, only if it is what its bytes say it is, and the
        // whole set is all or nothing. Nothing touches disk until every check, text and file, has passed.
        var accepted = new List<AcceptedFile>();
        var sentFiles = false;
        var fileFields = form.Schema.Fields.Where(f => f.IsFile).ToList();
        var incoming = fileFields.ToDictionary(f => f.Key, _ => new List<IncomingFile>(), StringComparer.Ordinal);
        foreach (var file in Request.Form.Files)
        {
            if (file.Length == 0 && string.IsNullOrEmpty(file.FileName)) continue;   // the empty part a browser sends when nothing was chosen
            sentFiles = true;
            var field = file.Name.StartsWith(FieldPrefix, StringComparison.Ordinal)
                ? fileFields.FirstOrDefault(f => string.Equals(f.Key, file.Name[FieldPrefix.Length..], StringComparison.Ordinal))
                : null;
            if (field is null) { all.Add(new FieldError(null, FormValidator.UnknownFieldMessage(file.Name))); continue; }
            incoming[field.Key].Add(new IncomingFile(file.FileName, file.Length, file.OpenReadStream));
        }
        foreach (var field in fileFields)
        {
            if (incoming[field.Key].Count == 0)
            {
                if (field.Required) all.Add(new FieldError(field.Key, $"{field.Label}: choose at least one file"));
                continue;
            }
            var check = AttachmentChecker.Check(field, incoming[field.Key], log);
            all.AddRange(check.Errors);
            accepted.AddRange(check.Accepted);
        }

        if (all.Count > 0)
        {
            IdempotencyKey = key;
            // A browser cannot put files back into a file input, so say so rather than let them think they were kept. It
            // is an error OF the file field: it links there from the summary and shows beside the field.
            var firstFileField = fileFields.FirstOrDefault();
            if (sentFiles && firstFileField is not null)
                all.Add(new FieldError(firstFileField.Key, "Choose your files again. Your browser cannot keep them after an error."));
            // The summary follows the FORM, top to bottom, not the order the server happened to find things in (text before
            // files, unknown names first). Stable: a field's own errors keep their order. Errors that belong to no field
            // (an unknown name) come after the fields.
            var position = form.Schema.Fields.Select((f, i) => (f.Key, i)).ToDictionary(x => x.Key, x => x.i, StringComparer.Ordinal);
            all = [.. all.Select((e, i) => (e, i)).OrderBy(x => x.e.FieldKey is not null && position.TryGetValue(x.e.FieldKey, out var at) ? at : int.MaxValue).ThenBy(x => x.i).Select(x => x.e)];
            FieldErrors = all;
            Errors = all.Count <= FormValidator.MaxReportedErrors
                ? all
                // "marked on the form below": every invalid field is flagged inline, so the rest are findable
                // even though the summary stops at 20 (the JSON endpoint says plain "and N more": it has no form).
                : [.. all.Take(FormValidator.MaxReportedErrors), new FieldError(null, $"and {all.Count - FormValidator.MaxReportedErrors} more, marked on the form below")];
            Values = Echo(form.Schema, posted);
            return PageWithStatus(StatusCodes.Status400BadRequest);
        }

        var ip = PublicFormService.ClientIp(HttpContext.Connection.RemoteIpAddress);
        StoredAttachments stored;
        try { stored = await attachments.StoreAsync(accepted, ip, ct); }
        catch (UploadQuotaException q)
        {
            // The database's cap on uploads (or a wait for the tenant's lock that ran out): not the visitor's fault, not a server error. Their answers come back, with the HONEST
            // time to try again: the count caps look back an hour, the byte caps a day, a lock wait is over in a minute.
            IdempotencyKey = key;
            Values = Echo(form.Schema, posted);
            NoticeTitlePrefix = "Error: Try again later";
            Notice = q.Reason switch
            {
                "lock_timeout" => "Nothing was saved. We are busy receiving other files right now. Try again in about a minute, and choose your files again: your browser cannot keep them.",
                _ when q.IsDayWindow && q.IsTenantWide => "Nothing was saved. This office has reached the amount of files it can take in a day. Try again tomorrow, and choose your files again: your browser cannot keep them.",
                _ when q.IsDayWindow => "Nothing was saved. You have reached the amount of files you can send in a day. Try again tomorrow, or send fewer or smaller files, and choose your files again: your browser cannot keep them.",
                _ when q.IsTenantWide => "Nothing was saved. Too many files have been sent to this office in the last hour. Try again in about an hour, and choose your files again: your browser cannot keep them.",
                _ => "Nothing was saved. You have sent as many files as we can take from one connection in an hour. Try again in about an hour, and choose your files again: your browser cannot keep them.",
            };
            Response.Headers.RetryAfter = ((int)q.RetryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return PageWithStatus(StatusCodes.Status429TooManyRequests);
        }
        try
        {
            var result = await forms.SubmitAsync(form, outcome.Data, key, ip, ct, stored.KeysOrNull, stored.Checksums);
            Reference = result.Reference;
            // A replay created nothing, so the files this request just stored belong to no document: remove them now.
            if (!result.WasCreated) await attachments.DiscardAfterRefusalAsync(stored);
        }
        catch (IdempotencyConflictException)
        {
            await attachments.DiscardAfterRefusalAsync(stored);
            // The same page key was already used for DIFFERENT answers. The earlier reference is not shown: it belongs
            // only to an identical replay. The visitor gets their answers back, a new key, and an honest notice.
            IdempotencyKey = PublicFormService.NewIdempotencyKey();
            Values = Echo(form.Schema, posted);
            NoticeTitlePrefix = "Check your answers";
            Notice = "This form was already sent with different answers. Check your answers, then submit again to send them as a new submission.";
            return PageWithStatus(StatusCodes.Status409Conflict);
        }
        catch (FormVersionChangedException)
        {
            await attachments.DiscardAfterRefusalAsync(stored);
            // The form was published between this request's lookup and its write.
            IdempotencyKey = PublicFormService.NewIdempotencyKey();
            Values = Echo(form.Schema, posted);
            Notice = FormUpdatedNotice;
            return PageWithStatus(StatusCodes.Status409Conflict);
        }
        catch
        {
            await attachments.DeleteAsync(stored);     // the request transaction rolls back; the files must not outlive it
            throw;
        }
        View = RegisterView.Received;
        return Page();
    }

    private async Task<IActionResult?> LoadAsync(string formKey, CancellationToken ct)
    {
        if (!TenantResolved) { View = RegisterView.NotFound; return PageWithStatus(StatusCodes.Status404NotFound); }

        var lookup = await forms.GetActiveAsync(formKey, ct);
        switch (lookup.Status)
        {
            case FormLookupStatus.NotFound:
                View = RegisterView.NotFound;
                return PageWithStatus(StatusCodes.Status404NotFound);
            case FormLookupStatus.Unavailable:
                View = RegisterView.Unavailable;
                return PageWithStatus(StatusCodes.Status503ServiceUnavailable);
            default:
                Form = lookup.Form;
                return null;
        }
    }

    /// <summary>Field defaults from the schema, for a first view.</summary>
    private static Dictionary<string, string> Defaults(FormSchema schema)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in schema.Fields)
            if (f.Default is not null) values[f.Key] = f.Default;
        return values;
    }

    /// <summary>What the visitor typed, for fields the schema defines, so a failed post loses nothing.</summary>
    private static Dictionary<string, string> Echo(FormSchema schema, IFormCollection posted)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in schema.Fields.Where(f => f.IsCollected))
        {
            var raw = posted[FieldPrefix + f.Key];
            if (raw.Count > 0) values[f.Key] = raw[0] ?? "";
            else if (f.Type == FieldTypes.Checkbox) values[f.Key] = "false";
        }
        return values;
    }
}
