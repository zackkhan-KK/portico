// DI and endpoints for the server-rendered shell and the public intake slice.
//
//   services.AddRazorPages();   (Program.cs)  the framework
//   services.AddPorticoWeb();   (Program.cs)  tokens, assets, tenant view, intake services, endpoint modules
//
// The modules map through IEndpointModule, the same seam every feature uses, so Program.cs's request
// pipeline is untouched.
using Portico.Api.Features.Public;
using Portico.Api.Infrastructure;

namespace Portico.Api.Web;

public static class WebServices
{
    public const int FormValueCountLimit = 256;

    public static IServiceCollection AddPorticoWeb(this IServiceCollection services)
    {
        // The antiforgery cookie is HTTPS-only whatever the request looked like to a proxy (item 16).
        // And a __Host- cookie (Secure, Path=/, no Domain): tenants are sibling subdomains, and a plain cookie named for the framework can be
        // planted for the whole domain by a hostile sibling; a __Host- cookie can only be set by the host itself.
        services.AddAntiforgery(o =>
        {
            o.Cookie.Name = "__Host-portico-antiforgery";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.Path = "/";
        });

        // An explicit ceiling on form fields, far above any real form and far below the default 1024, so a
        // junk-field flood is refused before it is parsed. Raise it deliberately if a schema ever needs more.
        services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.ValueCountLimit = FormValueCountLimit);

        services.AddSingleton(_ => DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        services.AddScoped<TenantView>();
        services.AddScoped<PublicFormService>();

        services.AddSingleton<IEndpointModule, PublicFormsEndpoints>();
        services.AddSingleton<IEndpointModule, WebEndpoints>();
        return services;
    }
}

/// <summary>Razor Pages, plus the stylesheet and script the shell links to.</summary>
public sealed class WebEndpoints(SiteAssets assets) : IEndpointModule
{
    public void Map(IEndpointRouteBuilder app)
    {
        app.MapRazorPages();

        app.MapGet("/assets/portico.css", (HttpContext http) => Asset(http, assets.Css, "text/css; charset=utf-8"));
        app.MapGet("/assets/portico.js", (HttpContext http) => Asset(http, assets.Js, "text/javascript; charset=utf-8"));
    }

    // Content-hashed URLs, so they are safe to cache for a year; an unversioned request is not.
    private static IResult Asset(HttpContext http, string body, string contentType)
    {
        http.Response.Headers.CacheControl = http.Request.Query.ContainsKey("v")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Text(body, contentType);
    }
}
