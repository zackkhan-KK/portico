// The staff console's web plumbing: its stylesheet and script, and the base class of its pages.
//
// This sits BESIDE the shared shell (Web/WebServices.cs, Web/DesignTokens.cs, Assets/portico.*, Pages/Shared/_Layout)
// and edits none of it. It reuses the shell's DesignTokens for colour, so a staff page is held to the same
// tokens the contrast test checks; it does not use the public layout, which is a narrow single-column form shell.
//
// Staff pages carry no staff data. They are a shell whose script reads the same-origin /api/staff/* endpoints
// with the session cookie, so every read and write goes through the API's role gate, RLS and audit exactly as
// a direct API call does. A page only checks that a staff cookie exists, to send a signed-out visitor to
// sign-in without a flash of an empty console. That check is a convenience, never the control.
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc.Filters;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Web;

public static class StaffUiServices
{
    public static IServiceCollection AddPorticoStaffUi(this IServiceCollection services)
    {
        services.AddSingleton<StaffAssets>();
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

    public StaffAssets(DesignTokens tokens)
    {
        Css = $"/* generated from design/portico-tokens.json + Web/Assets/staff.css */\n{tokens.RootCustomProperties()}\n{Read("Portico.Web.staff.css")}";
        Js = Read("Portico.Web.staff.js");
        CssUrl = $"/assets/staff.css?v={Hash(Css)}";
        JsUrl = $"/assets/staff.js?v={Hash(Js)}";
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
/// Base of every staff page. The tenant comes from the host exactly as for a public page (PublicPageModel);
/// what differs is the Content-Security-Policy, which must let the page's own script call the same-origin API
/// (connect-src 'self') and needs no nonce, because staff pages have no inline style or script at all.
/// </summary>
public abstract class StaffPageModel : PublicPageModel
{
    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self'; " +
        "form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        await base.OnPageHandlerExecutionAsync(context, next);
        // The page result is written after this filter returns, so the header can still be replaced.
        context.HttpContext.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
    }

    /// <summary>
    /// True when the request carries a valid staff session cookie for THIS host's tenant. A cookie from another
    /// tenant, or a pending-MFA cookie, is not one. The API still decides everything that matters.
    /// </summary>
    protected bool HasStaffCookieForThisTenant()
    {
        if (User.Identity?.IsAuthenticated != true) return false;
        var session = HttpContext.RequestServices.GetRequiredService<SessionContext>();
        return session.IsEstablished
            && Guid.TryParse(User.FindFirst(AuthSchemes.TenantIdClaim)?.Value, out var tenantId)
            && tenantId == session.TenantId;
    }
}
