// RED STUB (W1.1c round 1, blocker 1): behaves like the code it replaces, so the tests that pin the new rule fail first.
namespace Portico.Api.Infrastructure.Http;

public sealed class PublicUrls
{
    public static PublicUrls Create(IConfiguration config, IHostEnvironment env) => new();

    public string? TenantSlug(string host)
    {
        var dot = host.IndexOf('.');
        return dot <= 0 ? null : host[..dot].ToLowerInvariant();
    }

    public string ClaimLink(string slug, string token) => $"https://{slug}.portico.test/account/claim?token={Uri.EscapeDataString(token)}";
}
