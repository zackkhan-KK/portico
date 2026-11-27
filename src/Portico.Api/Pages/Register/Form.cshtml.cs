// GET and POST /register/{formKey}: the public registration page for ANY active form.
//
// Nothing in this file or its view names a form, a field or a tenant. The page is whatever
// form_definition.schema says it is, and a POST is accepted only if FormValidator accepts it
// against that same schema. Anonymous: PublicPageModel sets the unauthenticated session context.
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Portico.Api.Features.Public;
using Portico.Api.Web;

namespace Portico.Api.Pages.Register;

public enum RegisterView { Form, NotFound, Unavailable, Received }

[RequestSizeLimit(PostLimitBytes)]
public sealed class FormModel(PublicFormService forms) : PublicPageModel
{
    public const int PostLimitBytes = 256 * 1024;

    private static readonly HashSet<string> Framework = new(StringComparer.Ordinal)
        { "__RequestVerificationToken", "idempotency_key", "form_version" };

    public RegisterView View { get; private set; } = RegisterView.Form;
    public ActiveForm? Form { get; private set; }
    public string IdempotencyKey { get; private set; } = "";
    public string? Notice { get; private set; }
    public string? Reference { get; private set; }
    public IReadOnlyList<FieldError> Errors { get; private set; } = [];
    public IReadOnlyDictionary<string, string> Values { get; private set; } = new Dictionary<string, string>();

    public string? ErrorFor(string fieldKey) => Errors.FirstOrDefault(e => e.FieldKey == fieldKey)?.Message;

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
        var errors = new List<FieldError>();

        // The version the visitor saw is the version their answers are checked against. If the form
        // moved on while they were typing, send them back to it rather than judge old answers by new rules.
        if (!int.TryParse(posted["form_version"], out var seenVersion) || seenVersion != form.Version)
        {
            IdempotencyKey = PublicFormService.NewIdempotencyKey();
            Values = Echo(form.Schema, posted);
            Notice = "This form was updated while you were filling it in. Check your answers, then submit again.";
            return PageWithStatus(StatusCodes.Status409Conflict);
        }

        if (!PublicFormService.IsIssuedKeyShape(key))
        {
            errors.Add(new FieldError(null, "This page was not loaded correctly. Check your answers, then submit again."));
            key = PublicFormService.NewIdempotencyKey();
        }

        var pairs = new List<KeyValuePair<string, string?>>();
        foreach (var name in posted.Keys)
        {
            if (Framework.Contains(name)) continue;
            // Only names this page itself issued (f.<field key>) are fields. Anything else is an unknown field.
            var fieldName = name.StartsWith("f.", StringComparison.Ordinal) ? name[2..] : name;
            foreach (var value in posted[name]) pairs.Add(new(Clip(fieldName), value));
        }

        var outcome = FormValidator.Validate(form.Schema, pairs);
        errors.AddRange(outcome.Errors);

        if (errors.Count > 0)
        {
            IdempotencyKey = key;
            Errors = errors;
            Values = Echo(form.Schema, posted);
            return PageWithStatus(StatusCodes.Status400BadRequest);
        }

        Reference = await forms.SubmitAsync(form, outcome.Data, key, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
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
            var raw = posted["f." + f.Key];
            if (raw.Count > 0) values[f.Key] = raw[0] ?? "";
            else if (f.Type == FieldTypes.Checkbox) values[f.Key] = "false";
        }
        return values;
    }

    private static string Clip(string name) => name.Length <= 80 ? name : name[..80] + "…";
}
