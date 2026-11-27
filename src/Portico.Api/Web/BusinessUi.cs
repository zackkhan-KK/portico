// The business portal's web plumbing: its stylesheet and script, and the base class of its pages.
//
// Same shape as the shared shell expects (ViewData["Shell"], one _Layout, the shared portico.css first): business.css
// adds only what the portal alone needs (the record and the applications table).
//
// Business pages carry no business data. They are a shell whose script reads the same-origin /api/business/* and
// /api/auth/business/* endpoints with the session cookie, so every read and write goes through the API's session
// check, RLS and audit exactly as a direct API call does. A page never decides who may see what; the script sends a
// signed-out visitor to sign-in when the API says 401. That redirect is a convenience, never the control.
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc.Filters;
using Portico.Api.Infrastructure;

namespace Portico.Api.Web;

public static class BusinessUiServices
{
    public static IServiceCollection AddPorticoBusinessUi(this IServiceCollection services)
    {
        services.AddSingleton<BusinessAssets>();
        services.AddSingleton<IEndpointModule, BusinessUiEndpoints>();
        return services;
    }
}

/// <summary>The portal's stylesheet and script, built once, with a content hash for cache-busting.</summary>
public sealed class BusinessAssets
{
    public string Css { get; }
    public string Js { get; }
    public string CssUrl { get; }
    public string JsUrl { get; }

    public BusinessAssets()
    {
        Css = $"/* Web/Assets/business.css: the portal's own rules; everything else is the shared portico.css */\n{Read("Portico.Web.business.css")}";
        Js = Read("Portico.Web.business.js");
        CssUrl = $"/assets/business.css?v={Hash(Css)}";
        JsUrl = $"/assets/business.js?v={Hash(Js)}";
    }

    private static string Read(string name)
    {
        using var s = typeof(BusinessAssets).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded in the assembly.");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12].ToLowerInvariant();
}

public sealed class BusinessUiEndpoints(BusinessAssets assets) : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/assets/business.css", (HttpContext http) => Asset(http, assets.Css, "text/css; charset=utf-8"));
        app.MapGet("/assets/business.js", (HttpContext http) => Asset(http, assets.Js, "text/javascript; charset=utf-8"));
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
/// Base of every business page. The tenant comes from the host exactly as for a public page (PublicPageModel); what
/// differs is the Content-Security-Policy: the page's own script calls the same-origin API (connect-src 'self'), and
/// the one tenant-brand style block the shared shell uses is let through by its per-response nonce. The pages have no
/// inline script and no inline style attribute.
/// </summary>
public abstract class BusinessPageModel : PublicPageModel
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

    /// <summary>The console chrome for a signed-in page: the account's sign-out control. No rail: three pages, linked from the page itself.</summary>
    public static ShellModel SignedInShell() => new(
        CommandBar: new CommandBarModel(Controls: [new CommandControl("Sign out", Id: "sign-out", AlertId: "signout-alert")]),
        HeaderTitle: "Your business account");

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
