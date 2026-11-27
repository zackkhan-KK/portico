// The staff console's web plumbing: its stylesheet and script, and the base class of its pages.
//
// ONE SHELL (docs/reviews/W4.2-round1.md, ruling R1). The staff layout loads the SHARED stylesheet (Web/Assets/
// portico.css, served by SiteAssets) first, so the reset, skip link, focus rules, buttons, fields, notices and the
// navy header all come from the one shell. staff.css adds only what the console alone needs: the command bar's
// account control, the rail, the split view and its table. Until the shell promotes the rail and command bar, they
// live in staff.css and are the only shell-like rules it carries.
//
// Staff pages carry no staff data. They are a shell whose script reads the same-origin /api/staff/* endpoints
// with the session cookie, so every read and write goes through the API's role gate, RLS and audit exactly as
// a direct API call does. A page only checks that a staff cookie exists, to send a signed-out visitor to
// sign-in without a flash of an empty console. That check is a convenience, never the control.
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing.Patterns;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Web;

public static class StaffUiServices
{
    public static IServiceCollection AddPorticoStaffUi(this IServiceCollection services)
    {
        services.AddSingleton<StaffAssets>();
        services.AddSingleton<Portico.Api.Infrastructure.Http.StaffRequestLimiter>();
        services.AddSingleton<IEndpointModule, StaffUiEndpoints>();
        return services;
    }
}

/// <summary>The staff stylesheet and script, built once, with a content hash for cache-busting.</summary>
public sealed class StaffAssets
{
    public string Css { get; }
    public string Js { get; }
    public string CssUrl { get; }
    public string JsUrl { get; }

    /// <summary>The small scripts of the staff pages that are not the review queue (the business page, the exports page), by name.</summary>
    public IReadOnlyDictionary<string, (string Body, string Url)> Pages { get; }

    public StaffAssets()
    {
        Css = $"/* Web/Assets/staff.css: the console's own layout; everything else is the shared portico.css */\n{Read("Portico.Web.staff.css")}";
        Js = Read("Portico.Web.staff.js");
        CssUrl = $"/assets/staff.css?v={Hash(Css)}";
        JsUrl = $"/assets/staff.js?v={Hash(Js)}";
        Pages = new[] { "staff-business", "staff-exports", "staff-signout" }.ToDictionary(n => n, n =>
        {
            var body = Read($"Portico.Web.{n}.js");
            return (body, $"/assets/{n}.js?v={Hash(body)}");
        });
    }

    private static string Read(string name)
    {
        using var s = typeof(StaffAssets).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded in the assembly.");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12].ToLowerInvariant();
}

public sealed class StaffUiEndpoints(StaffAssets assets) : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/assets/staff.css", (HttpContext http) => Asset(http, assets.Css, "text/css; charset=utf-8"));
        app.MapGet("/assets/staff.js", (HttpContext http) => Asset(http, assets.Js, "text/javascript; charset=utf-8"));
        foreach (var (name, page) in assets.Pages)
            app.MapGet($"/assets/{name}.js", (HttpContext http) => Asset(http, page.Body, "text/javascript; charset=utf-8"));
    }

    private static IResult Asset(HttpContext http, string body, string contentType)
    {
        http.Response.Headers.CacheControl = http.Request.Query.ContainsKey("v")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Text(body, contentType);
    }
}

/// <summary>
/// Base of every staff page. The tenant comes from the host exactly as for a public page (PublicPageModel); what
/// differs is the Content-Security-Policy: the page's own script calls the same-origin API (connect-src 'self'),
/// and the one tenant-brand style block the shared shell uses is let through by its per-response nonce. Staff pages
/// have no inline script and no inline style attribute.
/// </summary>
public abstract class StaffPageModel : PublicPageModel
{
    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        await base.OnPageHandlerExecutionAsync(context, next);
        // The page result is written after this filter returns, so the header can still be replaced.
        var nonce = context.HttpContext.RequestServices.GetRequiredService<TenantView>().StyleNonce;
        context.HttpContext.Response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'self' 'nonce-{nonce}'; script-src 'self'; connect-src 'self'; img-src 'self'; " +
            "form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    }

    /// <summary>What the shared _Layout draws around a staff page: the console chrome, with a rail and a sign-out button once signed in.</summary>
    public ShellModel Shell { get; protected set; } = new(HeaderTitle: "Staff review");

    /// <summary>
    /// The rail names the places a staff member goes: the applications, and the data export. The export item is offered only where the export
    /// page exists (it is a 404 until the export endpoint is served), so the rail never links to a page that would fail.
    /// </summary>
    protected ShellModel SignedInShell() => new(
        Rail: Serves("POST", "/api/staff/exports")
            ? [new RailItem("Applications", "/staff/submissions"), new RailItem("Data export", "/staff/exports")]
            : [new RailItem("Applications", "/staff/submissions")],
        CommandBar: new CommandBarModel(Controls: [new CommandControl("Sign out", Id: "sign-out", AlertId: "signout-alert")]),
        LandmarkLabel: "Staff",
        HeaderTitle: "Staff review");

    /// <summary>
    /// True when the request carries a VALID staff session for THIS host's tenant: the cookie is looked up in app_session through
    /// session_validate (revoked, expired, idle, another tenant's, a business's, or a person no longer active all read as "no"), and this
    /// request's transaction then runs as that staff member. A page only uses this to send a signed-out visitor to sign-in without a
    /// flash of an empty console: a convenience, never the control. The API still decides everything that matters.
    /// </summary>
    protected async Task<bool> HasStaffSessionAsync()
    {
        if (!TenantResolved) return false;
        var db = HttpContext.RequestServices.GetRequiredService<RequestDb>();
        var tenantId = HttpContext.RequestServices.GetRequiredService<SessionContext>().TenantId;
        var validated = await SessionContextMiddleware.EstablishAsync(HttpContext, db, tenantId, HttpContext.RequestAborted);
        if (validated is not { ActorType: "staff", StaffId: { } staffId }) return false;
        StaffId = staffId;
        Role = StaffRoles.Parse(validated.StaffRole);
        return Role is not null;
    }

    /// <summary>Who is signed in, once <see cref="HasStaffSessionAsync"/> has said yes. Used to decide what a page OFFERS, never what is allowed.</summary>
    protected Guid? StaffId { get; private set; }
    public StaffRole? Role { get; private set; }

    /// <summary>
    /// Whether this app serves a route: the surface check that keeps a control hidden until the endpoint behind it exists, so a page
    /// never offers something that would answer 404. Asked of the router itself, not of a setting.
    /// </summary>
    protected bool Serves(string method, string pattern) =>
        HttpContext.RequestServices.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Any(e => string.Equals(Template(e.RoutePattern), pattern, StringComparison.OrdinalIgnoreCase)
                      && e.Metadata.GetMetadata<HttpMethodMetadata>() is { } m && m.HttpMethods.Contains(method, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The route as a template ("/api/staff/exports", "/api/staff/businesses/{id}/claim-invitations"), rebuilt from its segments:
    /// an endpoint mapped through a route group (MapGroup + MapPost("")) does not keep the full text in RawText.
    /// </summary>
    private static string Template(RoutePattern pattern) =>
        "/" + string.Join('/', pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternParameterPart parameter => "{" + parameter.Name + "}",
            _ => "",
        }))));
}
