// W8 cycle 1 (SDET). Control: accessibility, DESIGN-DIRECTION.md section 7 (the shell).
//
// tests/e2e/shell.spec.ts audits the staff CONSOLE shell by serving a static snapshot,
// tests/e2e/fixtures/console-shell.html, and its header claims "ShellPromotionTests keeps [it] byte-identical to
// what the layout produces". That test does not exist on main, so nothing ties the fixture to the live layout.
// The fixture has a command-bar search form and an account name; the real console
// (StaffUi.cs SignedInShell(): CommandBar: new CommandBarModel(Controls: [Sign out])) renders neither. The pinned
// browser spec (Tab order skip, command-search, Search, Sign out, Applications) therefore passes while auditing
// chrome the real console never serves.
//
// This test renders the real console as a signed-in member and compares the structural chrome with the
// fixture. Fix direction, for the owning workstream: either give the console the search and account the fixture
// shows, or regenerate the fixture from the live render and keep THIS test as the tie. Not for this file to decide.
using System.Text.RegularExpressions;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class ConsoleShellFixtureParityTests(PorticoFixture fx)
{
    private static readonly string FixturePath = FindUp("tests/e2e/fixtures/console-shell.html");

    private static string FindUp(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{relative} not found above {AppContext.BaseDirectory}");
    }

    private async Task<string> LiveConsole()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var response = await StaffLogin.GetAsync(client, "/staff/submissions", cookie);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);   // a real signed-in render, not a redirect to sign-in
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("id=\"sign-out\"", html);                          // it is the signed-in console shell
        return html;
    }

    // Whitespace between tags and runs of whitespace are layout noise; everything else is compared.
    private static string Normalise(string s) =>
        Regex.Replace(Regex.Replace(s, @"\s+", " "), @">\s+<", "><").Trim();

    private static string Between(string html, string start, string end, string what)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"{what}: start marker {start} not found");
        var to = html.IndexOf(end, from, StringComparison.Ordinal);
        Assert.True(to >= 0, $"{what}: end marker {end} not found");
        return Normalise(html[from..(to + end.Length)]);
    }

    [Fact]
    public async Task The_console_command_bar_the_e2e_snapshot_audits_is_the_command_bar_the_console_serves()
    {
        var fixture = File.ReadAllText(FixturePath);
        var live = await LiveConsole();

        // From the command bar to the end of the header: search form, account, sign-out, and the closers.
        var expected = Between(fixture, "<div class=\"command-bar\">", "</header>", "fixture");
        var actual = Between(live, "<div class=\"command-bar\">", "</header>", "live console");

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task The_console_has_the_one_search_landmark_the_e2e_snapshot_audits()
    {
        // The same defect from the spec's side: shell.spec.ts expects exactly one role=search and a
        // #command-search field in the Tab order. The live console serves neither.
        var fixture = File.ReadAllText(FixturePath);
        var live = await LiveConsole();

        Assert.Contains("role=\"search\"", fixture);   // guard: the fixture really does carry the search (else this test is moot)
        Assert.Equal(
            Regex.Matches(fixture, "role=\"search\"").Count,
            Regex.Matches(live, "role=\"search\"").Count);
        Assert.Contains("id=\"command-search\"", live);
    }

    [Fact]
    public async Task The_console_rail_the_e2e_snapshot_audits_is_the_rail_the_console_serves()
    {
        var fixture = File.ReadAllText(FixturePath);
        var live = await LiveConsole();

        var expected = Between(fixture, "<nav class=\"rail\"", "</nav>", "fixture");
        var actual = Between(live, "<nav class=\"rail\"", "</nav>", "live console");

        Assert.Equal(expected, actual);
    }
}
