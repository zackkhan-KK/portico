// The deployment's public address, from configuration, never from a request.
//
// Public:BaseUrlTemplate is an origin with the tenant as the FIRST label, for example "https://{tenant}.portico.app".
// It does two jobs, and the request's Host header does neither:
//   1. which Host values name a tenant. A host is accepted only if it is exactly "<slug>.<base domain>": one label
//      (lower-case letters, digits, hyphens) under the configured domain. Anything else (a real slug on a foreign domain
//      such as lakeforest.attacker.example, the bare domain, a nested name) is refused with 400 before any tenant lookup.
//   2. where links we mail point. A claim link is a one-time bearer credential; built from Request.Host it would follow
//      whatever name a caller put in the header, so a forged Host got the real owner mailed a link to the attacker.
//
// Outside Development and Testing the template is required (startup refuses without it), must be https, and its base domain must
// have at least two labels (a load balancer health check that sends a bare or single-label Host gets 400 invalid_host: see PILOT-READINESS gap 9).
// Development and Testing default to https://{tenant}.localhost.
using System.Text.RegularExpressions;

namespace Portico.Api.Infrastructure.Http;

public sealed partial class PublicUrls
{
    private const string Key = "Public:BaseUrlTemplate";
    private readonly string _scheme;
    private readonly string _domain;      // lower case, no leading dot, no port
    private readonly string _port;        // "" or ":1234"

    private PublicUrls(string scheme, string domain, string port) { _scheme = scheme; _domain = domain; _port = port; }

    /// <summary>The Host pattern for ASP.NET's AllowedHosts: every name under the base domain (the per-tenant label is checked by <see cref="TenantSlug"/>).</summary>
    public string AllowedHostsPattern => "*." + _domain;

    public static PublicUrls Create(IConfiguration config, IHostEnvironment env)
    {
        var local = env.IsDevelopment() || env.IsEnvironment("Testing");
        var template = config[Key];
        if (string.IsNullOrWhiteSpace(template))
        {
            if (!local)
                throw new InvalidOperationException(
                    $"{Key} must be configured (for example https://{{tenant}}.portico.app). Claim links and the accepted Host values come from it, never from the request.");
            template = "https://{tenant}.localhost";
        }

        var m = TemplatePattern().Match(template.Trim());
        if (!m.Success)
            throw new InvalidOperationException(
                $"{Key} must be an origin with the tenant as its first label, such as https://{{tenant}}.portico.app (no path, no query, one {{tenant}}). Got: {template}");
        var scheme = m.Groups["scheme"].Value.ToLowerInvariant();
        if (scheme != "https" && !local)
            throw new InvalidOperationException($"{Key} must be https outside Development and Testing. Got: {template}");
        if (!local && !m.Groups["domain"].Value.Contains('.'))
            throw new InvalidOperationException(
                $"{Key} needs a base domain of at least two labels (portico.app, not portico) outside Development and Testing. Got: {template}");
        var port = m.Groups["port"].Success ? ":" + m.Groups["port"].Value : "";
        return new PublicUrls(scheme, m.Groups["domain"].Value.ToLowerInvariant(), port);
    }

    /// <summary>The tenant slug when <paramref name="host"/> (no port) is exactly one valid label under the base domain; otherwise null.</summary>
    public string? TenantSlug(string host)
    {
        var h = host.ToLowerInvariant();
        var suffix = "." + _domain;
        if (h.Length <= suffix.Length || !h.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var label = h[..^suffix.Length];
        return SlugPattern().IsMatch(label) ? label : null;
    }

    public string ClaimLink(string slug, string token) =>
        $"{_scheme}://{slug}.{_domain}{_port}/account/claim?token={Uri.EscapeDataString(token)}";

    /// <summary>The page a password-reset email links to (gap 25). Built from the configured host, exactly as <see cref="ClaimLink"/> is.</summary>
    public string ResetLink(string slug, string token) =>
        $"{_scheme}://{slug}.{_domain}{_port}/account/reset?token={Uri.EscapeDataString(token)}";

    [GeneratedRegex(@"^(?<scheme>https?)://\{tenant\}\.(?<domain>[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)*)(?::(?<port>[0-9]{1,5}))?$", RegexOptions.IgnoreCase)]
    private static partial Regex TemplatePattern();

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex SlugPattern();
}
