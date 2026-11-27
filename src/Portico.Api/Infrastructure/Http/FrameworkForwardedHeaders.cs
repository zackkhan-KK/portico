// W1.1e.2 round 2 (security 3): the framework's own forwarded-headers switch is refused outside Development and Testing.
//
// ASPNETCORE_FORWARDEDHEADERS_ENABLED=true (config key ForwardedHeaders_Enabled: the environment variable arrives with its ASPNETCORE_ prefix stripped, and configuration keys are
// not case sensitive) makes the default web host add a startup filter that runs app.UseForwardedHeaders() before the application's own pipeline, with
// ForwardedHeaders = XForwardedFor | XForwardedProto and options.KnownIPNetworks.Clear(); options.KnownProxies.Clear() (dotnet/aspnetcore, src/DefaultBuilder/src/
// ForwardedHeadersOptionsSetup.cs and ForwardedHeadersStartupFilter.cs: "Only loopback proxies are allowed by default. Clear that restriction because forwarders are being
// enabled by explicit configuration"). With both lists empty the middleware believes the headers of EVERY peer, so any client could choose its own address (its cap key, its
// upload-rate key, its sign-in limiter key) and its own scheme: Http:TrustedProxies, which names the proxies that may, would be bypassed. FrameworkForwardedHeadersTests proves
// this on a real host. The refusal is at start, in Program.cs before the host is built; Development and Testing keep it (a developer's machine, the test host).
namespace Portico.Api.Infrastructure.Http;

public static class FrameworkForwardedHeaders
{
    public static void Check(IConfiguration config, IHostEnvironment env)
    {
        if (env.IsDevelopment() || env.IsEnvironment("Testing")) return;
        if (!string.Equals(config["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase)) return;
        throw new InvalidOperationException(
            "ForwardedHeaders_Enabled (the environment variable ASPNETCORE_FORWARDEDHEADERS_ENABLED) is true: the framework would then believe X-Forwarded-For and X-Forwarded-Proto from EVERY peer " +
            "(it clears the known proxies and networks), so any client could choose its own address and scheme and walk around the per-client limits and the same-origin check. " +
            "Unset it and name the proxies in Http:TrustedProxies (addresses or CIDR ranges): that is the only way forwarded headers are believed here.");
    }
}
