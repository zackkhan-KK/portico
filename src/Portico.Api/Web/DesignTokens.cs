// design/portico-tokens.json, embedded in the assembly, is the single source of colour.
//
//  - SiteAssets serves it as CSS custom properties in front of portico.css, so the stylesheet
//    cannot drift from the file the contrast test checks.
//  - BrandPalette uses the same tokens to decide whether a tenant's brand colours may replace the
//    default accent and ink: only when they clear the same contrast pairs. A tenant cannot make
//    the public pages inaccessible by saving a pale brand colour.
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Portico.Api.Web;

public sealed partial class DesignTokens
{
    public IReadOnlyDictionary<string, string> Colors { get; }

    private DesignTokens(IReadOnlyDictionary<string, string> colors) => Colors = colors;

    public static DesignTokens LoadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Portico.Web.portico-tokens.json")
            ?? throw new InvalidOperationException("design/portico-tokens.json is not embedded in the assembly.");
        using var doc = JsonDocument.Parse(stream);
        var colors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.GetProperty("color").EnumerateObject())
        {
            var hex = p.Value.GetString() ?? "";
            if (!HexPattern().IsMatch(hex)) throw new InvalidOperationException($"token color.{p.Name} is not a 6-digit hex colour.");
            colors[p.Name] = hex.ToLowerInvariant();
        }
        foreach (var required in new[] { "ink", "surface", "base", "accent", "accent-contrast", "error-surface" })
            if (!colors.ContainsKey(required)) throw new InvalidOperationException($"token color.{required} is required by the shell.");
        return new DesignTokens(colors);
    }

    public string RootCustomProperties() =>
        ":root{" + string.Concat(Colors.Select(c => $"--color-{c.Key}:{c.Value};")) + "}";

    [GeneratedRegex(@"\A#[0-9a-fA-F]{6}\z")]
    internal static partial Regex HexPattern();
}

public static class Wcag
{
    public const double TextRatio = 4.5;

    public static double Luminance(string hex)
    {
        double Channel(int i)
        {
            var c = int.Parse(hex.AsSpan(1 + 2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
    }

    public static double Contrast(string a, string b)
    {
        var (l1, l2) = (Luminance(a), Luminance(b));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}

/// <summary>The tenant's brand colours, kept only when they are safe to put on the page.</summary>
public sealed record BrandPalette(string? Accent, string? Ink)
{
    public static readonly BrandPalette None = new(null, null);

    public static BrandPalette From(JsonElement? branding, DesignTokens tokens)
    {
        if (branding is not { ValueKind: JsonValueKind.Object } b) return None;
        var c = tokens.Colors;

        string? Hex(string name) =>
            b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && DesignTokens.HexPattern().IsMatch(v.GetString()!) ? v.GetString()!.ToLowerInvariant() : null;

        // Text colours must reach 4.5:1 on every surface the shell puts text on.
        bool Reads(string hex, params string[] on) => on.All(s => Wcag.Contrast(hex, c[s]) >= Wcag.TextRatio);

        var accent = Hex("primary");
        if (accent is not null && (!Reads(accent, "surface", "base") || Wcag.Contrast(c["accent-contrast"], accent) < Wcag.TextRatio))
            accent = null;
        var ink = Hex("ink");
        if (ink is not null && !Reads(ink, "surface", "base", "error-surface")) ink = null;
        return new BrandPalette(accent, ink);
    }

    /// <summary>CSS that overrides the two brand tokens. Built only from validated hex, so it is safe to emit raw.</summary>
    public string? Css => (Accent, Ink) switch
    {
        (null, null) => null,
        _ => ":root{" + string.Join(";", new[]
        {
            Accent is null ? null : $"--color-accent:{Accent}",
            Ink is null ? null : $"--color-ink:{Ink}",
        }.Where(x => x is not null)) + "}",
    };
}

/// <summary>The stylesheet and script, built once at startup, with a content hash for cache-busting.</summary>
public sealed class SiteAssets
{
    public string Css { get; }
    public string Js { get; }
    public string CssUrl { get; }
    public string JsUrl { get; }

    public SiteAssets(DesignTokens tokens)
    {
        Css = $"/* generated from design/portico-tokens.json + Web/Assets/portico.css */\n{tokens.RootCustomProperties()}\n{Read("Portico.Web.portico.css")}";
        Js = Read("Portico.Web.portico.js");
        CssUrl = $"/assets/portico.css?v={Hash(Css)}";
        JsUrl = $"/assets/portico.js?v={Hash(Js)}";
    }

    private static string Read(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not embedded in the assembly.");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12].ToLowerInvariant();
}
