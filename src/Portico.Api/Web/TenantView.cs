// What the layout needs to know about the tenant, read from resolve_tenant and tenant.branding.
//
// Scoped, and populated by whatever establishes the request's session context (today
// PublicTenantFilter; the staff and business pages populate it the same way). Nothing here is
// hardcoded per tenant: name, portal title, contact details and colours are all database values.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Portico.Api.Web;

public sealed partial class TenantView
{
    /// <summary>Shown only when no tenant was resolved, which the shell never renders for a real tenant.</summary>
    public const string ProductName = "Portico";

    public bool IsResolved { get; private set; }
    public string Name { get; private set; } = ProductName;
    public string PortalTitle { get; private set; } = ProductName;
    public string? SupportEmail { get; private set; }
    public string? SupportPhone { get; private set; }
    public BrandPalette Brand { get; private set; } = BrandPalette.None;

    /// <summary>Per-response nonce that lets the one tenant-colour style block through the CSP.</summary>
    public string StyleNonce { get; internal set; } = "";

    /// <summary>The digits of the phone number, for a tel: link. Null when there is no usable number.</summary>
    public string? SupportPhoneHref
    {
        get
        {
            if (SupportPhone is null) return null;
            var digits = new string(SupportPhone.Where(char.IsAsciiDigit).ToArray());
            return digits.Length is >= 7 and <= 15 ? "tel:" + (SupportPhone.TrimStart().StartsWith('+') ? "+" : "") + digits : null;
        }
    }

    /// <summary>A support address safe to put in a mailto: link: no query or list separators, no trailing newline.</summary>
    public static bool IsSafeEmail(string s) => EmailPattern().IsMatch(s);

    internal void Set(string name, string? brandingJson, DesignTokens tokens)
    {
        Name = name;
        PortalTitle = name;
        if (!string.IsNullOrWhiteSpace(brandingJson))
        {
            using var doc = JsonDocument.Parse(brandingJson);
            var b = doc.RootElement;
            if (b.ValueKind == JsonValueKind.Object)
            {
                PortalTitle = Text(b, "portal_title", 120) ?? name;
                SupportPhone = Text(b, "support_phone", 40);
                var email = Text(b, "support_email", 254);
                SupportEmail = email is not null && IsSafeEmail(email) ? email : null;
                Brand = BrandPalette.From(b.Clone(), tokens);
            }
        }
        IsResolved = true;
    }

    private static string? Text(JsonElement b, string name, int max) =>
        b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: > 0 } s && s.Length <= max ? s : null;

    [GeneratedRegex(@"\A[^@\s<>""?&,;%]+@[^@\s<>""?&,;%]+\.[^@\s<>""?&,;%]+\z")]
    private static partial Regex EmailPattern();
}
