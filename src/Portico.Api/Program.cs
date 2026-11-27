// Portico API composition root.
//
// Request pipeline, in order:
//   exception handler  -> stable { error } body, nothing leaks, transaction already rolled back
//   authentication     -> reads the data-protected staff cookie (default scheme)
//   session context    -> tenant from host via resolve_tenant, actor from the verified cookie,
//                         one transaction per request with app.* set (Infrastructure/Session)
//   endpoints          -> modules; the unit-of-work filter commits before the response is written
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Portico.Api.Features.Auth;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Hosting;
using Portico.Api.Features.Staff;
using Portico.Api.Infrastructure;
using Portico.Api.Infrastructure.Audit;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Infrastructure.Http;
using Portico.Api.Infrastructure.Mail;
using Portico.Api.Infrastructure.Session;
using Portico.Api.Web;

DefaultTypeMap.MatchNamesWithUnderscores = true;

// One binary, two processes. The scanner role is the scan worker on its own: no HTTP, no session, no pages, and the only portico_scanner login (Features/Scanning/ScannerHost.cs).
if (PorticoRoles.Resolve(args) == PorticoRole.Scanner)
{
    Environment.ExitCode = await ScannerHost.RunAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;
// The web process never holds the scanner's credential (the only login that may record a scan verdict): it refuses to start with one configured.
PorticoRoles.AssertWebHoldsNoScannerCredential(builder.Configuration);

// The socket itself: a client has 10 s to finish its headers and must deliver a body at 240 B/s or better after a 5 s grace.
// (RequestBodyGuardMiddleware bounds the body in the request pipeline; these bound it on the wire.)
builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
    o.Limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(5));
});

// Database: the request connection is portico_app. The guard refuses to boot on anything that bypasses RLS.
services.AddPorticoDataSource();
services.AddPorticoAuthDataSource();   // the second login: portico_auth (sign-in and claim only)
services.AddHostedService<Portico.Api.Infrastructure.Startup.RunAsRootGuard>();   // first: refuses to run as euid 0 outside Development and Testing (gap 23)
services.AddHostedService<DbRoleGuard>();
services.AddScoped<RequestDb>();
services.AddScoped<SessionContext>();
services.AddScoped<AuditWriter>();
services.AddHttpContextAccessor();

// The public address comes from configuration, never from a request: it names which Host values are ours (one label under
// the base domain) and where mailed links point. Startup refuses outside Development/Testing without Public:BaseUrlTemplate.
// ASP.NET's own host filtering is narrowed to the same domain, so a foreign Host is refused before it reaches any of our code.
var publicUrls = PublicUrls.Create(builder.Configuration, builder.Environment);
services.AddSingleton(publicUrls);
builder.Configuration["AllowedHosts"] = publicUrls.AllowedHostsPattern;

// Data protection encrypts session cookies and TOTP secrets. Outside Development/Testing the
// key ring must be persistent and shared, or every deploy signs everyone out and strands MFA secrets.
var dp = services.AddDataProtection().SetApplicationName("portico");
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath)) dp.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
else if (!(builder.Configuration.GetValue("DataProtection:AllowEphemeralKeys", false)
           && (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"))))
    throw new InvalidOperationException(
        "DataProtection:KeysPath must be configured. Ephemeral keys need DataProtection:AllowEphemeralKeys=true AND a Development or Testing environment.");

services.AddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
services.AddSingleton<DummyPasswordHash>();
services.AddSingleton<TotpService>();

services.AddSingleton(TimeProvider.System);
services.AddSingleton<AuthRateLimiter>();

// Established sessions are server-side rows (app_session) behind the __Host-portico-session cookie, read by
// SessionContextMiddleware; they are not an authentication scheme. The only cookie scheme left is the
// short-lived, data-protected MFA-pending credential.
services.AddAuthentication(AuthSchemes.StaffMfaPending)
    .AddCookie(AuthSchemes.StaffMfaPending, o =>
    {
        o.Cookie.Name = "__Host-portico-mfa";
        o.ExpireTimeSpan = StaffAuthEndpoints.PendingMfaLifetime;
        o.SlidingExpiration = false;
        ApiCookie(o);
    });

services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower;
});

// Server-rendered pages and the public intake slice. Pages map through IEndpointModule, so the
// request pipeline below is unchanged.
services.AddRazorPages();
services.AddPorticoWeb();

services.AddSingleton<IEndpointModule, StaffAuthEndpoints>();
services.AddSingleton<IEndpointModule, StaffBusinessesEndpoints>();
services.AddSingleton<IEndpointModule, BusinessAuthEndpoints>();
services.AddSingleton<IEndpointModule, StaffSubmissionsEndpoints>();
services.AddSingleton<IEndpointModule, ClaimInvitationEndpoints>();
services.AddSingleton<IEndpointModule, StaffExportsEndpoints>();
services.AddSingleton<Portico.Api.Infrastructure.Export.IExportStore, Portico.Api.Infrastructure.Export.LocalExportStore>();
services.AddHostedService<Portico.Api.Infrastructure.Export.ExportStoreStartup>();   // Export:StoragePath required in production, private directory, effective limits logged   // read side only until the export worker half
services.AddSingleton<InvitationThrottle>();

// Claim invitations are delivered through ONE interface. The only implementation writes to a local file outbox
// (Mail:OutboxPath); a real mail provider is an owner decision and replaces this one registration.
services.AddSingleton<OutboxLocation>();
services.AddHostedService<OutboxSweeper>();   // 24 h sweep; also makes a missing Mail:OutboxPath a startup failure outside Development/Testing
services.AddSingleton<IClaimMailer, FileOutboxClaimMailer>();

var app = builder.Build();

app.UseExceptionHandler(e => e.Run(ctx =>
{
    var error = ctx.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    return (ApiErrors.IsOutOfConnections(error) ? ApiErrors.TemporarilyUnavailable(ctx) : ApiErrors.Internal()).ExecuteAsync(ctx);
}));
app.UseMiddleware<RequestBodyGuardMiddleware>();   // before ANY connection is opened: a slow body costs a socket, not a pool slot
app.UseMiddleware<AuthRateLimitMiddleware>();
app.UseMiddleware<SessionContextMiddleware>();

foreach (var module in app.Services.GetServices<IEndpointModule>()) module.Map(app);

app.Run();

static void ApiCookie(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions o)
{
    o.Cookie.HttpOnly = true;
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;   // required by the __Host- prefix
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.Path = "/";
    // An API never redirects to a login page.
    o.Events.OnRedirectToLogin = ctx => ApiErrors.Unauthenticated().ExecuteAsync(ctx.HttpContext);
    o.Events.OnRedirectToAccessDenied = ctx => ApiErrors.Forbidden().ExecuteAsync(ctx.HttpContext);
}

public partial class Program;
