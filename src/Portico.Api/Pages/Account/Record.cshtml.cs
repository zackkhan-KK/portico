// GET and POST /account/records/{id}: one business record, shown and edited on one page. It works with no script.
//
// What may be changed is BusinessRecordsEndpoints.Editable, the nine allow-listed columns, and nothing else: the form has an input for
// each, the email and the legal name are shown as text, and a post that names any other field is refused whole (400, naming it), exactly
// as the JSON endpoint refuses it. Saving is post-redirect-get; a stale form (someone saved in between) is a 412 page that keeps what was
// typed and carries the current version, never a silent overwrite. A record that is not the account's is the same 404 page as one that
// does not exist.
using Microsoft.AspNetCore.Mvc;
using Portico.Api.Features.Business;
using Portico.Api.Web;

namespace Portico.Api.Pages.Account;

[RequestSizeLimit(BusinessPageModel.PostLimitBytes)]
[RequestTooLargeGuard(BusinessPageModel.PostLimitBytes)]
public sealed class RecordModel : BusinessPageModel
{
    public BusinessRecordsEndpoints.BusinessRecord? Record { get; private set; }
    public bool Saved { get; private set; }
    public string? Notice { get; private set; }

    /// <summary>
    /// The version the form was OPENED with, echoed when the page is drawn again after an error that is not "stale". Reading the current
    /// version here instead would quietly turn a stale form into a fresh one: someone else's save in between would be overwritten by the resubmit.
    /// Null on a stale answer, which shows the current version on purpose (what the reader types next is checked against what they now see).
    /// </summary>
    public string? PostedVersion { get; private set; }

    public string VersionToShow => PostedVersion ?? Record?.Version ?? "";

    public string LabelOf(string key) => Record?.Fields.FirstOrDefault(f => f.Key == key)?.Label ?? key;
    public IReadOnlyDictionary<string, string> Typed { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Errors { get; private set; } = new Dictionary<string, string>();

    public string ValueOf(string key, string? fromRecord) => Typed.TryGetValue(key, out var typed) ? typed : fromRecord ?? "";

    public static string? AutocompleteFor(string key) => key switch
    {
        "contact_name" => "name",
        "contact_phone" => "tel",
        "website" => "url",
        "address_line1" => "address-line1",
        "address_line2" => "address-line2",
        "city" => "address-level2",
        "state" => "address-level1",
        "postal_code" => "postal-code",
        _ => null,
    };

    public static string InputTypeFor(string key) => key switch { "contact_phone" => "tel", "website" => "url", _ => "text" };

    public async Task<IActionResult> OnGetAsync(string id, string? saved)
    {
        if (!TenantResolved) return NotFound();
        if (!await IdentifyAsync()) return ToSignIn();
        Saved = saved == "1";
        return await LoadOrNotFound(id) ?? Page();
    }

    public async Task<IActionResult> OnPostAsync(string id)
    {
        var typedAfterRefusal = new Dictionary<string, string>();
        if (!TenantResolved) return NotFound();
        if (!await IdentifyAsync()) return ToSignIn();
        var ct = HttpContext.RequestAborted;
        if (!Guid.TryParse(id, out var businessId)) return NotFoundPage();
        var form = Request.HasFormContentType ? await Request.ReadFormAsync(ct) : null;
        PostedVersion = form is not null && form.TryGetValue("version", out var openedWith) ? openedWith.ToString() : null;

        // The same per-account ceiling the JSON API has (every save writes a business.updated audit row): a refused post writes nothing, keeps
        // what was typed, and says how long to wait.
        var limiter = HttpContext.RequestServices.GetRequiredService<Portico.Api.Infrastructure.Http.BusinessRequestLimiter>();
        if (!limiter.TryAcquire(Me!.AccountId, out var retryAfter))
        {
            foreach (var key in BusinessRecordsEndpoints.Editable.Keys)
                if (form is not null && form.TryGetValue(key, out var kept)) typedAfterRefusal[key] = kept.ToString().Trim();
            Typed = typedAfterRefusal;
            Notice = $"You are saving faster than this page allows. Wait {WaitWords.For(retryAfter)}, then try again. What you typed is still in the boxes. Nothing was saved.";
            Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return await LoadOrNotFound(id) ?? PageWithStatus(StatusCodes.Status429TooManyRequests);
        }

        // A field that is not one of the nine refuses the whole form: nothing beside it is saved, and the page says which.
        var allowed = new HashSet<string>(BusinessRecordsEndpoints.Editable.Keys, StringComparer.Ordinal) { "version", "__RequestVerificationToken" };
        var foreign = form?.Keys.Where(k => !allowed.Contains(k)).Order().ToList() ?? [];
        var typed = new Dictionary<string, string>();
        foreach (var key in BusinessRecordsEndpoints.Editable.Keys)
            if (form is not null && form.TryGetValue(key, out var raw)) typed[key] = raw.ToString().Trim();
        Typed = typed;

        if (foreign.Count > 0)
        {
            Notice = $"This form named fields that cannot be changed here: {string.Join(", ", foreign)}. Nothing was saved.";
            return await LoadOrNotFound(id) ?? PageWithStatus(StatusCodes.Status400BadRequest);
        }

        var errors = new Dictionary<string, string>();
        var changes = new Dictionary<string, string?>();
        foreach (var (key, text) in typed)
        {
            if (Validate(key, text) is { } problem) errors[key] = problem;
            else changes[key] = text.Length == 0 ? null : text;
        }
        if (errors.Count > 0)
        {
            Errors = errors;
            return await LoadOrNotFound(id) ?? PageWithStatus(StatusCodes.Status400BadRequest);
        }

        var version = form?["version"].ToString();
        var parsed = BusinessRecordsEndpoints.TryParseVersion("\"" + version + "\"", out var expected);
        var audit = HttpContext.RequestServices.GetRequiredService<Portico.Api.Infrastructure.Audit.AuditWriter>();
        var result = await BusinessRecordsEndpoints.ChangeAsync(Db, audit, Me!.AccountId, businessId, parsed ? expected : null, !parsed && !string.IsNullOrEmpty(version), changes, ct);
        switch (result.Kind)
        {
            case BusinessRecordsEndpoints.ChangeKind.NotFound:
                return NotFoundPage();
            case BusinessRecordsEndpoints.ChangeKind.Stale:
                Record = result.Record;
                // The same values as the row that was just saved: a double submit (a second click, a retry, a second tab), not a conflict.
                // The reader is told it is saved, not that "nothing was saved".
                if (Record is not null && changes.All(c => string.Equals(c.Value ?? "", Record.Fields.FirstOrDefault(f => f.Key == c.Key)?.Value ?? "", StringComparison.Ordinal)))
                    return SeeOther($"/account/records/{businessId}?saved=1");
                PostedVersion = null;
                Notice = "Your record changed since you opened it, so nothing was saved. What you typed is still in the boxes. Check it against the current details, then save again.";
                return PageWithStatus(StatusCodes.Status412PreconditionFailed);
            case BusinessRecordsEndpoints.ChangeKind.PreconditionRequired:
            case BusinessRecordsEndpoints.ChangeKind.MalformedVersion:
                Notice = "This page is out of date, so nothing was saved. Reload it and make your change again.";
                return await LoadOrNotFound(id) ?? PageWithStatus(StatusCodes.Status400BadRequest);
            default:
                return SeeOther($"/account/records/{businessId}?saved=1");
        }
    }

    private static string? Validate(string key, string text) => BusinessRecordsEndpoints.Validate(key, text);

    private async Task<IActionResult?> LoadOrNotFound(string id)
    {
        if (!Guid.TryParse(id, out var businessId)) return NotFoundPage();
        Record = await BusinessRecordsEndpoints.LoadAsync(Db, businessId, HttpContext.RequestAborted);
        return Record is null ? NotFoundPage() : null;
    }

    private IActionResult NotFoundPage()
    {
        Record = null;
        return PageWithStatus(StatusCodes.Status404NotFound);
    }
}
