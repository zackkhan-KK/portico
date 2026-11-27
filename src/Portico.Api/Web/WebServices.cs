// DI and endpoints for the server-rendered shell and the public intake slice.
//
//   services.AddRazorPages();   (Program.cs)  the framework
//   services.AddPorticoWeb();   (Program.cs)  tokens, assets, tenant view, intake services, endpoint modules
//
// The modules map through IEndpointModule, the same seam every feature uses, so Program.cs's request
// pipeline is untouched.
using Portico.Api.Features.Public;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure;

namespace Portico.Api.Web;

public static class WebServices
{
    public const int FormValueCountLimit = 256;

    public static IServiceCollection AddPorticoWeb(this IServiceCollection services)
    {
        // The antiforgery cookie is HTTPS-only whatever the request looked like to a proxy (item 16).
        services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);

        // An explicit ceiling on form fields, far above any real form and far below the default 1024, so a
        // junk-field flood is refused before it is parsed. Raise it deliberately if a schema ever needs more.
        services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
        {
            o.ValueCountLimit = FormValueCountLimit;
            o.ValueLengthLimit = 64 * 1024;                  // no form value (a name, an address) is anywhere near this
            o.MultipartHeadersCountLimit = 16;
            o.MultipartHeadersLengthLimit = 8 * 1024;
            o.MultipartBoundaryLengthLimit = 128;
            o.MultipartBodyLengthLimit = Portico.Api.Pages.Register.FormModel.PostLimitBytes;
        });

        // A body trickled in a byte at a time cannot hold a worker for more than five minutes (see PublicIntakePipeline).
        services.AddRequestTimeouts(o => o.DefaultPolicy = new Microsoft.AspNetCore.Http.Timeouts.RequestTimeoutPolicy { Timeout = TimeSpan.FromMinutes(5) });
        services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, PublicIntakePipeline>();
        services.AddSingleton<Portico.Api.Features.Scanning.ScanFailureLedger>();

        services.AddSingleton(_ => DesignTokens.LoadEmbedded());
        services.AddSingleton<SiteAssets>();
        services.AddScoped<TenantView>();
        services.AddScoped<PublicFormService>();

        // Attachments: one storage interface, one local-disk implementation, outside the content root.
        // Attachments:RootPath is required outside Development and Testing, and the host refuses to start
        // without it, so a missing setting is found at deploy, not by the first visitor with a file.
        services.AddSingleton<IAttachmentStore>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var root = config["Attachments:RootPath"];
            if (string.IsNullOrWhiteSpace(root))
            {
                if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("Attachments:RootPath must be configured outside Development.");
                root = Path.Combine(Path.GetTempPath(), "portico-attachments");
            }
            return new LocalDiskAttachmentStore(root, env.ContentRootPath);
        });
        // The key the stored hash of an uploader's address is made with. Required outside Development and Testing; there a random
        // per-process key stands in (nothing persisted can then be linked to an address across restarts, which is fine for dev).
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var key = config["Attachments:IpHashKey"];
            if (string.IsNullOrWhiteSpace(key))
            {
                if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("Attachments:IpHashKey must be configured outside Development.");
                key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            }
            return new IpHashSecret(key);
        });
        services.AddHostedService<AttachmentStoreGuard>();
        services.AddSingleton<RefusalAuditLimiter>();
        services.AddScoped<AttachmentService>();
        services.AddSingleton<UploadSweep>();

        // The scanner. Scanner:Clamd:Endpoint is tcp://host:port (the default, so the same setting works against a local
        // clamd and the Compose sidecar) or unix:///path. Its StreamMaxLength must equal AttachmentRules.HardMaxBytes. A
        // malformed endpoint stops the host at startup; an UNREACHABLE one is not an error here, it is a failed scan.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var endpoint = config["Scanner:Clamd:Endpoint"];
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                // No default outside Development and Testing: a clamd assumed on this machine's loopback that is not there fails every scan, and the deploy looks configured.
                if (!env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new InvalidOperationException("Scanner:Clamd:Endpoint must be configured outside Development and Testing (tcp://host:port or unix:///path).");
                endpoint = "tcp://127.0.0.1:3310";
            }
            var seconds = double.TryParse(config["Scanner:Clamd:TimeoutSeconds"], out var s) && s > 0 ? s : 30;
            return new ClamdEndpointProvider(ClamdEndpoint.Parse(endpoint, TimeSpan.FromSeconds(seconds), AttachmentRules.HardMaxBytes));
        });
        services.AddSingleton<ClamdClient>();
        services.AddScoped<DocumentScanService>();
        // The scan worker (the only holder of the portico_scanner connection): scans pending documents, runs the hourly sweep and the reconcile pass.
        services.AddSingleton<ScanSignal>();
        services.AddSingleton<ScanRunner>();
        services.AddHostedService<ScanWorker>();
        services.AddSingleton<IEndpointModule, DocumentEndpoints>();

        services.AddSingleton<IEndpointModule, PublicFormsEndpoints>();
        services.AddSingleton<IEndpointModule, WebEndpoints>();
        return services;
    }
}

/// <summary>Resolves the attachment store at startup so a bad or missing root fails the deploy.</summary>
public sealed class AttachmentStoreGuard(IAttachmentStore store, IpHashSecret secret, ILogger<AttachmentStoreGuard> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Resolving the store ran its checks. The root is logged in the form bin/count-probe.sh reads, so the e2e specs' count of files is checked
        // against the directory the app really stores into.
        log.LogInformation("Attachments:RootPath={Root}", store.Root);
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public string Root => store.Root;          // resolving the store and the secret in the constructor ran their checks
    public bool HasSecret => secret.Value.Length >= IpHasher.MinSecretLength;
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
