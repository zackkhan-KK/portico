// Base for every server-rendered page that shows a tenant: it establishes the request's session
// context, fills the TenantView the layout reads, hardens the response, and commits.
//
// The session-context middleware only covers /api. Pages need the same thing, so this does what the
// middleware does for an UNAUTHENTICATED request and nothing more (see Infrastructure/Session/
// SessionContextMiddleware.cs): tenant from the request host via resolve_tenant, actor type
// empty, no account, set_config transaction-local, one transaction per request. There is no
// staff or business session on a public page, and nothing here reads one.
//
// Staff and business pages (W4, W3) must NOT derive from this class: they need a verified actor.
using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Session;

namespace Portico.Api.Web;

public abstract class PublicPageModel : PageModel
{
    /// <summary>True when the host named a tenant and the request transaction is open.</summary>
    public bool TenantResolved { get; private set; }

    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var tenant = services.GetRequiredService<TenantView>();
        var db = services.GetRequiredService<RequestDb>();

        tenant.StyleNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        Harden(http.Response, tenant.StyleNonce);

        TenantResolved = await AnonymousSession.EstablishAsync(http, db, services.GetRequiredService<SessionContext>(),
            services.GetRequiredService<NpgsqlDataSource>(), tenant, services.GetRequiredService<DesignTokens>(),
            services.GetRequiredService<PublicUrls>());

        var executed = await next();

        // Same contract as the API's unit-of-work filter: commit after the handler, before the page is written.
        if (TenantResolved && executed.Exception is null)
        {
            try { await db.CommitAsync(http.RequestAborted); }
            catch (Exception e)
            {
                // The files a handler stored are only referenced by rows that just failed to commit. They are removed only if the
                // database definitely refused (a connection lost mid-commit may have committed); the reconcile pass deals with the rest.
                await services.GetService<Features.Public.Attachments.AttachmentService>()!.DeleteTrackedAsync(e);
                throw;
            }
        }
    }

    private static void Harden(HttpResponse response, string nonce)
    {
        var h = response.Headers;
        h.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'self' 'nonce-{nonce}'; script-src 'self'; img-src 'self'; " +
            "form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        h.XContentTypeOptions = "nosniff";
        h["Referrer-Policy"] = "same-origin";
        h.CacheControl = "no-store";
    }

    /// <summary>A page result with a status code, so a 404 or 400 still renders inside the shell.</summary>
    protected PageResult PageWithStatus(int status) => new() { StatusCode = status };
}

internal static class AnonymousSession
{
    public static async Task<bool> EstablishAsync(
        HttpContext http, RequestDb db, SessionContext session, NpgsqlDataSource dataSource, TenantView view, DesignTokens tokens, PublicUrls urls)
    {
        // ONE host-to-tenant rule for pages and /api: PublicUrls.TenantSlug (the same call SessionContextMiddleware makes).
        var slug = urls.TenantSlug(http.Request.Host.Host);
        if (slug is null) return false;

        var ct = http.RequestAborted;
        await db.BeginAsync(dataSource, ct);

        var tenant = await db.QuerySingleOrDefaultAsync<TenantRow>(
            "select id, name, branding::text as branding from resolve_tenant(@slug)", new { slug }, ct);
        if (tenant is null) return false;

        session.SetAnonymous(tenant.Id, slug);

        await db.EstablishAnonymousAsync(tenant.Id, ct);   // the one way any caller sets the anonymous context (RequestDb)

        view.Set(tenant.Name, tenant.Branding, tokens);
        return true;
    }

    private sealed class TenantRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? Branding { get; set; }
    }
}
