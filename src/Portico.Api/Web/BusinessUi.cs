// The business portal's web plumbing: its small stylesheet, and the base class of its pages.
//
// ONE SHELL. Every portal page is the shared _Layout (ShellModel for a signed-in page, the public chrome for sign-in and claim) with the
// shared portico.css first; business.css adds only what the portal alone needs (the record's facts, the application list).
//
// NO SCRIPT. Every page is server-rendered and every action is a form POST answered with a redirect to a GET (post-redirect-get), so the
// portal works with script off and a failed page never leaves a half-done form behind. The only script is the shared one that moves
// focus to an error summary (portico.js). Because of that, these pages CAN read and change data themselves: they run as the signed-in
// business actor, on the same verified path as the API (the session cookie is validated by session_validate, and row-level security
// then confines every query to that account's own rows). A page decides nothing about who may see what; the database does.
//
// Pages that sign someone in (sign-in, claim) call BusinessPageAuth (Features/Auth/BusinessAuthEndpoints.cs), which runs the same code as
// the JSON endpoints on the portico_auth connection. Nothing in this file names that connection.
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Portico.Api.Features.Auth;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Web;

public static class BusinessUiServices
{
    public static IServiceCollection AddPorticoBusinessUi(this IServiceCollection services)
    {
        services.AddSingleton<BusinessAssets>();
        services.AddSingleton<Portico.Api.Infrastructure.Http.BusinessRequestLimiter>();
        services.AddScoped<BusinessPageAuth>();
        services.AddSingleton<IEndpointModule, BusinessUiEndpoints>();
        return services;
    }
}

/// <summary>The portal's stylesheet, built once, with a content hash for cache-busting.</summary>
public sealed class BusinessAssets
{
    public string Css { get; }
    public string CssUrl { get; }

    public BusinessAssets()
    {
        using var s = typeof(BusinessAssets).Assembly.GetManifestResourceStream("Portico.Web.business.css")
            ?? throw new InvalidOperationException("Portico.Web.business.css is not embedded in the assembly.");
        using var r = new StreamReader(s, Encoding.UTF8);
        Css = $"/* Web/Assets/business.css: the portal's own rules; everything else is the shared portico.css */\n{r.ReadToEnd()}";
        CssUrl = $"/assets/business.css?v={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Css)))[..12].ToLowerInvariant()}";
    }
}

public sealed class BusinessUiEndpoints(BusinessAssets assets) : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/assets/business.css", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = http.Request.Query.ContainsKey("v") ? "public, max-age=31536000, immutable" : "no-cache";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Text(assets.Css, "text/css; charset=utf-8");
        });
}

/// <summary>Who is signed in on a portal page.</summary>
public sealed record SignedInBusiness(Guid AccountId, string Email);

/// <summary>
/// Base of every business page. The tenant comes from the host exactly as for a public page (PublicPageModel). A page that needs a
/// signed-in business calls <see cref="IdentifyAsync"/>: the session cookie is validated against the database, this request's
/// transaction then runs as that business actor, and RLS does the rest.
/// </summary>
public abstract class BusinessPageModel : PublicPageModel
{
    /// <summary>The most a portal page accepts in one post: a handful of short fields, never a file (16 KB).</summary>
    public const long PostLimitBytes = 16 * 1024;

    public SignedInBusiness? Me { get; private set; }

    /// <summary>A page whose address can carry a secret (a claim link inside ?next=) is never sent along as a Referer, even to this site.</summary>
    protected void NoReferrer() => Response.Headers["Referrer-Policy"] = "no-referrer";

    /// <summary>
    /// A form post must come from this site. Tenants are sibling subdomains of one site, so a hostile page on another tenant's host can
    /// plant a domain-wide cookie and send a browser here with a token that matches it; the antiforgery check alone would pass. The browser
    /// says where a post came from (Origin, Sec-Fetch-Site) and SameOriginWrites reads it, the one copy the API uses. A read is not
    /// refused here: a claim link in an email is followed from anywhere. Answered before any database work.
    /// </summary>
    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        var write = !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method));
        if (write && RefusedAsAnotherSite(request))
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.Result = new ContentResult
            {
                StatusCode = StatusCodes.Status403Forbidden,
                ContentType = "text/plain; charset=utf-8",
                Content = "This request didn't come from this site, so it was refused. Nothing was changed.",
            };
            return;
        }
        await base.OnPageHandlerExecutionAsync(context, next);
    }

    /// <summary>
    /// SameOriginWrites' answer, plus one case it cannot know about: a browser sends "Origin: null" on a form post from a page whose
    /// Referrer-Policy is no-referrer (the sign-in and claim pages set it so a claim link is never leaked), and that is the page posting to
    /// ITSELF. "null" is accepted only when the browser also says the request is same-origin (Sec-Fetch-Site); a sandboxed or no-referrer page
    /// on another site says "null" too, with cross-site metadata, and a client that sends no metadata is not trusted on "null" alone.
    /// </summary>
    private static bool RefusedAsAnotherSite(HttpRequest request)
    {
        if (request.Headers.Origin.ToString() == "null" && request.Headers["Sec-Fetch-Site"].ToString() == "same-origin") return false;
        return SameOriginWrites.CheckOrigin(request) is not null;
    }

    protected RequestDb Db => HttpContext.RequestServices.GetRequiredService<RequestDb>();
    protected SessionContext Session => HttpContext.RequestServices.GetRequiredService<SessionContext>();

    /// <summary>The chrome of a signed-in page: the console header with who is signed in. No rail (a page-level nav names the three places).</summary>
    public ShellModel? Shell { get; protected set; }

    /// <summary>
    /// Validates the session cookie and, if it is a business session for THIS tenant, makes the request's transaction that actor.
    /// False when nobody (or a staff member, or another tenant's cookie) is signed in; the context is then anonymous, as before.
    /// </summary>
    protected async Task<bool> IdentifyAsync()
    {
        if (!TenantResolved) return false;
        var ct = HttpContext.RequestAborted;
        var validated = await SessionContextMiddleware.EstablishAsync(HttpContext, Db, Session.TenantId, ct);
        if (validated is not { ActorType: "business", AccountId: { } accountId }) return false;
        var email = await Db.QuerySingleOrDefaultAsync<string>("select email::text from business_account where id = @accountId", new { accountId }, ct);
        if (email is null) return false;
        Me = new SignedInBusiness(accountId, email);
        Shell = new ShellModel(CommandBar: new CommandBarModel(Account: email), HeaderTitle: "Your business account");
        return true;
    }

    /// <summary>A redirect that is always answered with GET afterwards (303), the post-redirect-get answer to a form.</summary>
    protected IActionResult SeeOther(string location)
    {
        Response.Headers.Location = location;
        return new StatusCodeResult(StatusCodes.Status303SeeOther);
    }

    /// <summary>To sign-in, and back to this page afterwards.</summary>
    protected IActionResult ToSignIn() =>
        SeeOther("/account/sign-in?next=" + Uri.EscapeDataString(Request.PathBase + Request.Path + Request.QueryString));

    /// <summary>
    /// A path to return to after signing in: this portal's own pages only, never another host, never a scheme, never a
    /// protocol-relative or backslash form. Anything else is the account home.
    /// </summary>
    public static string SafeNext(string? next)
    {
        if (string.IsNullOrEmpty(next) || next.Length > 600) return "/account";
        if (!next.StartsWith("/account", StringComparison.Ordinal)) return "/account";
        if (next.Length > "/account".Length && next["/account".Length] is not ('/' or '?')) return "/account";
        if (next.Contains('\\') || next.Contains("//", StringComparison.Ordinal) || next.Any(char.IsControl)) return "/account";
        return next;
    }
}
