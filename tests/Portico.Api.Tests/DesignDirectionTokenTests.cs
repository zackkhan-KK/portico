// Round 2 item 25: design/portico-tokens.json against docs/DESIGN-DIRECTION.md section 4, one test per pair.
// The palette is navy primary, cobalt for everything interactive, gold as the brand accent, white and neutrals.
// Cobalt is chosen BY CONTRAST (4.5:1 as text, 3:1 as a focus ring or indicator), never by eye. Gold fails 4.5:1
// on white, so it is a non-text accent on white and may carry text only on navy.
using System.Text.Json;
using System.Text.RegularExpressions;
using Portico.Api.Tests.Infrastructure;
using Portico.Api.Web;

namespace Portico.Api.Tests;

public sealed class DesignDirectionTokenTests
{
    private static JsonDocument Tokens() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "design", "portico-tokens.json")));

    private static string Color(string name) => Tokens().RootElement.GetProperty("color").GetProperty(name).GetString()!;

    private static string Css() => File.ReadAllText(Path.Combine(PublicForms.RepoRoot(), "src", "Portico.Api", "Web", "Assets", "portico.css"));

    public static IEnumerable<object[]> Pairs()
    {
        using var doc = Tokens();
        foreach (var p in doc.RootElement.GetProperty("contrastPairs").EnumerateArray())
            yield return [p.GetProperty("fg").GetString()!, p.GetProperty("bg").GetString()!, p.GetProperty("use").GetString()!];
    }

    private static double Hue(string hex)
    {
        double r = Convert.ToInt32(hex[1..3], 16) / 255.0, g = Convert.ToInt32(hex[3..5], 16) / 255.0, b = Convert.ToInt32(hex[5..7], 16) / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var d = max - Math.Min(r, Math.Min(g, b));
        if (d == 0) return 0;
        var h = max == r ? ((g - b) / d) % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60 + 360) % 360;
    }

    // ---- the palette is the one the owner chose ----------------------------------------------------------------

    [Fact] public void Navy_is_the_primary_ink() => Assert.Equal("#0b1f3a", Color("ink"));
    [Fact] public void Gold_is_the_brand_accent() => Assert.Equal("#c8963f", Color("gold"));

    [Fact]
    public void The_interactive_colour_is_a_cobalt_blue()
    {
        var accent = Color("accent");

        var hue = Hue(accent);
        Assert.InRange(hue, 205, 235);                                    // blue, not teal (186) or violet (260)
        Assert.NotEqual(Color("ink"), accent);                            // distinct from navy, or "interactive" is invisible
    }

    // ---- every declared pair meets its minimum, one case each ----------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Pairs))]
    public void Each_declared_pair_meets_its_minimum(string fg, string bg, string use)
    {
        var min = use == "non-text" ? 3.0 : 4.5;

        var ratio = Wcag.Contrast(Color(fg), Color(bg));

        Assert.True(ratio >= min, $"{fg} on {bg} for {use} is {ratio:0.00}:1, needs {min}:1");
    }

    // ---- the specific requirements of the direction ----------------------------------------------------------------

    [Fact]
    public void Cobalt_reads_as_text_on_white_and_on_the_neutral_base_and_works_as_a_focus_ring_on_both()
    {
        var accent = Color("accent");
        foreach (var surface in new[] { "surface", "base" })
        {
            Assert.True(Wcag.Contrast(accent, Color(surface)) >= 4.5, $"accent text on {surface}");
            Assert.True(Wcag.Contrast(accent, Color(surface)) >= 3.0, $"accent ring on {surface}");
        }
        Assert.True(Wcag.Contrast(Color("accent-contrast"), accent) >= 4.5, "button label on cobalt");
    }

    [Fact]
    public void Gold_fails_4_5_on_white_so_no_pair_may_use_it_as_text_on_a_light_surface()
    {
        Assert.True(Wcag.Contrast(Color("gold"), Color("surface")) < 4.5);     // the reason for the rule, stated as a fact

        using var doc = Tokens();
        var goldPairs = doc.RootElement.GetProperty("contrastPairs").EnumerateArray()
            .Where(p => p.GetProperty("fg").GetString() == "gold").ToList();
        Assert.NotEmpty(goldPairs);                                            // gold is used, and its use is declared
        Assert.All(goldPairs, p => Assert.Equal("ink", p.GetProperty("bg").GetString()));
    }

    [Fact]
    public void Gold_on_navy_clears_both_text_and_non_text()
    {
        Assert.True(Wcag.Contrast(Color("gold"), Color("ink")) >= 4.5);
        Assert.True(Wcag.Contrast(Color("gold"), Color("ink")) >= 3.0);
    }

    [Fact]
    public void White_on_navy_is_declared_for_the_header_text_and_for_a_focus_ring_inside_it()
    {
        using var doc = Tokens();
        var onInk = doc.RootElement.GetProperty("contrastPairs").EnumerateArray()
            .Where(p => p.GetProperty("fg").GetString() == "surface" && p.GetProperty("bg").GetString() == "ink")
            .Select(p => p.GetProperty("use").GetString()).ToList();

        Assert.Contains("text", onInk);
        Assert.Contains("non-text", onInk);
    }

    // ---- the stylesheet follows the tokens ----------------------------------------------------------------

    [Fact]
    public void Gold_is_never_a_text_colour_in_the_stylesheet() =>
        Assert.DoesNotMatch(@"(?<![-\w])color:\s*var\(--color-gold\)", Css());

    [Fact]
    public void The_header_is_navy_with_white_text_a_gold_rule_and_a_white_focus_ring()
    {
        var css = Css();

        Assert.Matches(@"\.site-header\s*\{[^}]*background:\s*var\(--color-ink\)", css);
        Assert.Matches(@"\.site-header\s*\{[^}]*color:\s*var\(--color-surface\)", css);
        Assert.Matches(@"\.site-header\s*\{[^}]*border-bottom:[^;}]*var\(--color-gold\)", css);
        Assert.Matches(@"\.site-header\s+:focus-visible\s*\{[^}]*outline-color:\s*var\(--color-surface\)", css);
    }

    [Fact]
    public void There_is_no_glass_on_the_public_form()
    {
        var css = Css();

        Assert.DoesNotContain("backdrop-filter", css);
        Assert.DoesNotMatch(@"rgba?\([^)]*,\s*0?\.\d+\s*\)", css);          // no translucent colour at all
    }

    [Fact]
    public void The_stylesheet_has_no_literal_colours_so_every_colour_is_a_token()
    {
        var withoutRoot = Css();

        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", withoutRoot);
    }

    // ---- round 3, item 5: the skip link and the pairs that must exist ----------------------------------------------------------------

    [Fact]
    public void Cobalt_does_not_reach_3_to_1_on_navy_so_it_cannot_be_the_ring_in_the_header()
    {
        var ratio = Wcag.Contrast(Color("accent"), Color("ink"));

        Assert.True(ratio < 3.0, $"cobalt on navy is {ratio:0.00}:1");
        Assert.InRange(ratio, 1.9, 2.0);                                   // 1.96: the reason the header ring is not cobalt
    }

    [Fact]
    public void Gold_does_reach_3_to_1_on_navy_so_it_can_be_the_ring_there()
    {
        var ratio = Wcag.Contrast(Color("gold"), Color("ink"));

        Assert.True(ratio >= 3.0);
        Assert.InRange(ratio, 6.1, 6.3);                                   // 6.21
    }

    /// <summary>
    /// The sign-out alert sits in the console header's command bar, so its focus outline is drawn on the header's colour.
    /// It once used the error colour there, 2.29:1 on navy. The pair this test reads out of the two stylesheets must clear
    /// the 3:1 a focus indicator needs (WCAG 1.4.11), and must be a pair the token file declares.
    /// </summary>
    [Fact]
    public void The_sign_out_alerts_focus_ring_clears_3_to_1_on_the_header_it_sits_in()
    {
        var root = Path.Combine(PublicForms.RepoRoot(), "src", "Portico.Api", "Web", "Assets");
        var staff = File.ReadAllText(Path.Combine(root, "staff.css"));
        var ring = Regex.Match(staff, @"#signout-alert\s+\.error-summary:focus\s*\{[^}]*outline-color:\s*var\(--color-([a-z-]+)\)");
        var header = Regex.Match(Css(), @"\.site-header\s*\{[^}]*?background:\s*var\(--color-([a-z-]+)\)");
        Assert.True(ring.Success, "staff.css has no outline-color token for #signout-alert .error-summary:focus");
        Assert.True(header.Success, "portico.css has no background token for .site-header");

        var ratio = Wcag.Contrast(Color(ring.Groups[1].Value), Color(header.Groups[1].Value));

        Assert.True(ratio >= 3.0, $"the sign-out alert's focus ring ({ring.Groups[1].Value}) on the header ({header.Groups[1].Value}) is {ratio:0.00}:1, needs 3:1");
        using var doc = Tokens();
        Assert.Contains(doc.RootElement.GetProperty("contrastPairs").EnumerateArray(),
            p => p.GetProperty("fg").GetString() == ring.Groups[1].Value && p.GetProperty("bg").GetString() == header.Groups[1].Value && p.GetProperty("use").GetString() == "non-text");
    }

    [Fact]
    public void The_skip_link_focus_ring_is_gold_because_the_link_sits_over_the_navy_header() =>
        Assert.Matches(@"\.skip-link:focus-visible\s*\{[^}]*outline-color:\s*var\(--color-gold\)", Css());

    /// <summary>
    /// Pairs the design direction needs, listed HERE as well as in the JSON, so deleting one from the JSON fails
    /// a test instead of quietly dropping a check (the "each declared pair" theory only sees what is declared).
    /// </summary>
    public static IEnumerable<object[]> RequiredPairs() =>
    [
        ["ink", "surface", "text"], ["ink", "base", "text"], ["ink", "error-surface", "text"],
        ["muted", "surface", "text"], ["muted", "base", "text"],
        ["accent", "surface", "text"], ["accent", "base", "text"],
        ["accent", "surface", "non-text"], ["accent", "base", "non-text"],
        ["accent-contrast", "accent", "text"],
        ["surface", "ink", "text"], ["surface", "ink", "non-text"],
        ["gold", "ink", "text"], ["gold", "ink", "non-text"],
        ["error", "surface", "text"], ["error", "base", "text"], ["error", "error-surface", "text"],
        ["border", "surface", "non-text"], ["border", "base", "non-text"],
    ];

    [Theory]
    [MemberData(nameof(RequiredPairs))]
    public void A_pair_the_direction_needs_is_declared_in_the_tokens(string fg, string bg, string use)
    {
        using var doc = Tokens();

        Assert.Contains(doc.RootElement.GetProperty("contrastPairs").EnumerateArray(),
            p => p.GetProperty("fg").GetString() == fg && p.GetProperty("bg").GetString() == bg && p.GetProperty("use").GetString() == use);
    }
}
