// Route enumeration against the authz matrix (W8 cycle-1 finding 3).
//
// THE GAP THIS CLOSES. tests/authz/matrix.ts and tests/lib/openapi.ts probe only the routes that api/openapi.yaml lists.
// SessionContextMiddleware default-denies only the ANONYMOUS caller on /api/staff. The role gate is `.RequireStaff(min)`, an
// endpoint FILTER (ApiRouting.cs), not endpoint metadata, so it cannot be read off the endpoint. A staff route that is in
// neither the contract nor RequireStaff is therefore open to any signed-in viewer, and nothing notices. No such hole is known
// on main; this is a tripwire.
//
//   A  every route the running app maps under /api has a row in tests/authz/matrix.ts, and every route outside /api is on the
//      short allowlist below. A new route with no row, or a new page nobody listed, fails here by name. An allowlist entry that
//      matches no mapped route (stale) fails too.
//   B  every mapped /api/staff/* route is probed as the LOWEST staff role (viewer) and as nobody. The viewer's expected
//      status is read from the route's matrix row (the first argument of staff(viewer, reviewer, admin)): a 403 there means
//      the route needs more than viewer, and a viewer who is not refused with 403 "forbidden" is the failure
//      "reachable without the guard the matrix says". Where the matrix lets the viewer in, the viewer must not get 401/403.
//      An anonymous caller must get 401. A mapped staff route with no matrix row fails B by itself; it is never skipped.
//   C  the matrix reader, on a synthetic matrix: each row's cell comes from that row's own object literal and nothing else, with
//      unbalanced braces in single- and double-quoted strings and in // and /* */ comments.
//   D  the matrix reader refuses a template literal (backtick string) by name instead of guessing where the row ends.
//
// The check in A is mapped-routes SUBSET OF matrix, not equality: the matrix already carries rows for routes that are not on
// main yet (business, exports, claim-invite). Those are fine; a row with no route is the contract suite's concern.
//
// The matrix is read from tests/authz/matrix.ts itself. There is no second copy of the list here. The reader is cross-checked
// against the file: the number of rows it parses must equal the number of lines that look like a row key, so a row it cannot
// see fails the run instead of silently dropping out.
//
// No magic counts: nothing here compares a number to a constant. B also pins one cell on purpose: the PATCH decision row must say
// viewer 403, read through the matrix reader, so loosening that row (and the guard with it) is a red, not a quiet pass.
//
// B probes with a nonexistent id and an empty JSON body. The role gate runs BEFORE any handler, so a viewer who is correctly
// refused never reaches validation or a database write, and a viewer who is wrongly let in reaches a handler that finds no
// such record. Nothing is created or changed. Probes carry Sec-Fetch-Site/Origin for this host and a JSON content type, so
// the 403 that counts is the role gate's ("forbidden"), not SameOriginWrites' ("cross_site_request").
//
// Scope note: POST /api/auth/staff/logout is guarded by RequireStaff too but is not under /api/staff, so B does not probe it
// (it also ends the session it is called with). A still requires its matrix row.
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Http.Metadata;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed partial class RouteEnumerationAuthzTests(PorticoFixture fx)
{
    private const string NilId = "00000000-0000-4000-8000-000000000000";

    /// <summary>
    /// Routes outside /api, keyed 'METHOD /path' the way the matrix keys are (parameters become {}). A Razor page has no method metadata and
    /// reads as ANY. Anything outside /api that is not here fails fact A, and an entry here that matches no mapped route (stale) fails it too.
    /// </summary>
    private static readonly Dictionary<string, string> NonApiAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        [KeyOf("ANY /register/{formKey}")] = "public registration form page (Razor); its POST is a matrix row, 'POST /register/{key}'",
        [KeyOf("ANY /staff/sign-in")] = "staff sign-in HTML page; it holds no data, the sign-in API is the guarded part",
        [KeyOf("ANY /staff/submissions/{id}")] = "staff console shell (Razor); it renders no records itself, the data comes from the guarded /api/staff routes",
        [KeyOf("GET /assets/portico.css")] = "static stylesheet for the public shell",
        [KeyOf("GET /assets/portico.js")] = "static script for the public shell",
        [KeyOf("GET /assets/staff.css")] = "static stylesheet for the staff console",
        [KeyOf("GET /assets/staff.js")] = "static script for the staff console",
    };

    /// <summary>Mapped only in the test host (Infrastructure/ProbeEndpoints.cs), never in the product; not a contract route.</summary>
    private static readonly string TestOnlyProbeRoute = KeyOf("GET /api/staff/_probe/reviewer");

    private sealed record Mapped(string Method, string Path, string Normalised)
    {
        public string Key => $"{Method} {Path}";
        public string Id => $"{Method} {Normalised}";
        public bool IsTestOnlyProbe => Id.Equals(TestOnlyProbeRoute, StringComparison.OrdinalIgnoreCase);
        public bool IsApi => Path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_every_route_the_app_maps_under_api_has_a_row_in_the_authz_matrix_and_every_other_route_is_on_the_allowlist()
    {
        var matrixKeys = ReadMatrix().Keys.Select(KeyOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mapped = MappedRoutes();

        // Canaries: an enumerator that found nothing would report no problem below and pass.
        var seen = "enumerated: " + string.Join(" | ", mapped.Select(m => m.Key));
        Assert.True(mapped.Any(m => m is { Method: "GET", Path: "/api/staff/businesses" }), "GET /api/staff/businesses not enumerated; " + seen);
        Assert.True(mapped.Any(m => m is { Method: "PATCH", Path: "/api/staff/submissions/{id}" }), "PATCH /api/staff/submissions/{id} not enumerated; " + seen);

        var excluded = mapped.Where(m => m.IsTestOnlyProbe).ToList();
        var apiNoRow = mapped.Where(m => !m.IsTestOnlyProbe && m.IsApi && !matrixKeys.Contains(m.Id)).ToList();
        var outsideUnlisted = mapped.Where(m => !m.IsApi && !NonApiAllowlist.ContainsKey(m.Id)).ToList();

        var problems = new List<string>();
        problems.AddRange(apiNoRow.Select(r => $"ROUTE WITH NO MATRIX ROW: {r.Key} is mapped under /api but tests/authz/matrix.ts has no row for it"));
        problems.AddRange(outsideUnlisted.Select(r => $"UNLISTED NON-API ROUTE: {r.Key} is mapped outside /api and is not on the allowlist in RouteEnumerationAuthzTests"));

        var mappedIds = mapped.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        problems.AddRange(NonApiAllowlist.Keys.Where(k => !mappedIds.Contains(k))
            .Select(k => $"STALE ALLOWLIST ENTRY: '{k}' matches no mapped route; remove it, or the allowlist keeps covering a route that is gone"));
        if (excluded.Count == 0)
            problems.Add($"STALE EXCLUSION: '{TestOnlyProbeRoute}' matches no mapped route; the test-only probe endpoint has moved or gone");

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    }

    [Fact]
    public async Task B_a_viewer_is_refused_with_403_exactly_where_the_matrix_says_and_nobody_gets_in_unauthenticated()
    {
        var rows = ReadMatrix().ToDictionary(kv => KeyOf(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        var staffRoutes = MappedRoutes()
            .Where(m => m.Path.StartsWith("/api/staff/", StringComparison.OrdinalIgnoreCase) && !m.IsTestOnlyProbe)
            .ToList();
        Assert.Contains(staffRoutes, m => m is { Method: "PATCH", Path: "/api/staff/submissions/{id}" });   // canary: not vacuous

        // The pin: a decision needs a reviewer, and the matrix has to say so. Read through the matrix reader (not a copy of the
        // cell), so editing the row to let a viewer in turns this red by name, whatever the route does.
        Assert.True(rows.TryGetValue(KeyOf("PATCH /api/staff/submissions/{id}"), out var patchRow), "MATRIX PIN: the matrix has no row for PATCH /api/staff/submissions/{id}");
        var patchViewerCell = ViewerCell(patchRow!, "PATCH /api/staff/submissions/{id}");
        Assert.True(patchViewerCell == "403", $"MATRIX PIN: the matrix row for PATCH /api/staff/submissions/{{id}} says viewer {patchViewerCell}, expected 403; recording a decision needs at least a reviewer");

        var client = fx.ClientFor("lakeforest");
        // An account of its own, so no other class's sign-ins touch this one's TOTP step.
        var viewer = await fx.SeedLakeStaffAsync("route-enumeration-viewer", "staff_viewer");
        var cookie = await StaffLogin.SignInAsync(client, viewer);

        var problems = new List<string>();
        foreach (var route in staffRoutes)
        {
            if (!rows.TryGetValue(route.Id, out var row))
            {
                // nothing to derive the viewer's cell from: that is a failure here, not a skip
                problems.Add($"STAFF ROUTE WITH NO MATRIX ROW: {route.Key} is mapped under /api/staff but the matrix has no row, so the viewer's expected status cannot be derived and it was not probed");
                continue;
            }
            var viewerCell = ViewerCell(row, route.Key);

            var anonymous = await Probe(client, route, cookie: null);
            if (anonymous.Status != HttpStatusCode.Unauthorized)
                problems.Add($"ANONYMOUS NOT REFUSED: {route.Key} gave {(int)anonymous.Status} to a caller with no session, expected 401");

            var asViewer = await Probe(client, route, cookie);
            if (viewerCell == "403")
            {
                if (asViewer.Status != HttpStatusCode.Forbidden || asViewer.ErrorCode != "forbidden")
                    problems.Add($"VIEWER REACHED A ROUTE THE MATRIX SAYS IS 403: {route.Key} gave {(int)asViewer.Status} ({asViewer.ErrorCode ?? "no error code"}) to a viewer; the matrix row says viewer 403");
            }
            else if (asViewer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)asViewer.Status >= 500)
            {
                problems.Add($"VIEWER REFUSED OR BROKEN WHERE THE MATRIX ALLOWS: {route.Key} gave {(int)asViewer.Status} ({asViewer.ErrorCode ?? "no error code"}); the matrix row says viewer {viewerCell}");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void C_the_matrix_reader_takes_each_cell_from_its_own_row_and_nothing_else()
    {
        // Every row below puts its trouble BEFORE its cell, inside the object literal, so a reader that does not skip it loses the cell:
        //   a  an unbalanced } inside a single-quoted string
        //   b  no staff(...) call at all, and c right after it carries one that says 403: a reader that runs past b's literal gives b c's 403
        //   c  an unbalanced { inside a // comment (a reader that counts it never closes c's literal and swallows d)
        //   d  an unbalanced } inside a double-quoted string (with an apostrophe) and inside a /* */ comment
        //   e  a plain row after all that, still read correctly
        const string synthetic = """
            export const MATRIX: Record<string, MatrixRow> = {
              'GET /api/staff/a': {
                why: '}', // a string that closes a brace it never opened
                expect: staff(200, 200, 200),
              },
              'GET /api/staff/b': { expect: all(200) },
              'PATCH /api/staff/c/{id}': {
                // an unbalanced { in a comment
                params: { id: 'x' },
                expect: staff(403, 'allow', 'allow'),
              },
              'GET /api/staff/d': {
                why: "a } in double quotes, and an apostrophe: don't",
                /* a block comment with an unbalanced } */
                expect: staff('allow', 403, 403),
              },
              'GET /api/staff/e': { expect: staff(404, 404, 404) },
            };
            """;

        var rows = ParseMatrix(synthetic, "synthetic matrix");

        Assert.Equal(5, rows.Count);
        Assert.Equal("200", ViewerCell(rows["GET /api/staff/a"], "a"));
        Assert.Equal("403", ViewerCell(rows["PATCH /api/staff/c/{id}"], "c"));
        Assert.Equal("allow", ViewerCell(rows["GET /api/staff/d"], "d"));
        Assert.Equal("404", ViewerCell(rows["GET /api/staff/e"], "e"));
        Assert.DoesNotContain("staff(", rows["GET /api/staff/b"]);   // b's text stops at b's closing brace, it does not run into c
        Assert.ThrowsAny<Exception>(() => ViewerCell(rows["GET /api/staff/b"], "b"));   // so b has no viewer cell; it must not borrow c's 403
        Assert.DoesNotContain("GET /api/staff/d", rows["PATCH /api/staff/c/{id}"]);   // c's { in a comment did not keep its literal open into d
    }

    [Fact]
    public void D_the_matrix_reader_refuses_a_template_literal_by_name_instead_of_guessing()
    {
        // A backtick string can nest ${ `x` } to any depth. The reader does not follow it: it must stop and say which construct, never
        // read a cell from a row it could not delimit. (Double-quoted strings, by contrast, are supported and covered in C, row d.)
        const string withTemplate = """
            export const MATRIX: Record<string, MatrixRow> = {
              'GET /api/staff/t': { why: `x ${ `nested` } }`, expect: staff(200, 200, 200) },
            };
            """;

        var thrown = Assert.ThrowsAny<Exception>(() => ParseMatrix(withTemplate, "template matrix"));

        Assert.Contains("template literal", thrown.Message);
        Assert.Contains("'GET /api/staff/t'", thrown.Message);
    }

    // ---- the app's own route table ----

    private List<Mapped> MappedRoutes()
    {
        var source = fx.Factory.Services.GetRequiredService<EndpointDataSource>();
        var result = new List<Mapped>();
        foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
        {
            var text = endpoint.RoutePattern.RawText ?? "";
            if (!text.StartsWith('/')) text = "/" + text;
            if (text.Length > 1) text = text.TrimEnd('/');   // a group with an empty route can leave a trailing slash
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
            // No method metadata means the endpoint answers every method (a Razor page does). It is listed as ANY, which no matrix key
            // has, so such a route under /api cannot pass fact A by accident.
            foreach (var method in methods is { Count: > 0 } ? methods : ["ANY"])
                result.Add(new Mapped(method.ToUpperInvariant(), text, Normalise(text)));
        }
        return result;
    }

    /// <summary>Parameter names, constraints, optionality and catch-alls do not change which route it is: {id}, {id:guid} and {id?} are all {}.</summary>
    private static string KeyOf(string methodAndPath) =>
        methodAndPath.Split(' ', 2)[0].ToUpperInvariant() + " " + Normalise(methodAndPath.Split(' ', 2)[1]);

    private static string Normalise(string path) =>
        ParameterRegex().Replace(path, "{}").TrimEnd('/') is { Length: > 0 } p ? p : "/";

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex ParameterRegex();

    // ---- the matrix, read from the file ----

    [GeneratedRegex(@"^  '(?<method>GET|POST|PATCH|PUT|DELETE) (?<path>/[^']*)': ", RegexOptions.Multiline)]
    private static partial Regex RowKeyRegex();

    /// <summary>Anything that looks like the start of a row, in any quoting or indentation. The reader must find exactly as many rows as this finds lines.</summary>
    [GeneratedRegex(@"^[ \t]*['""`][A-Z]+ /", RegexOptions.Multiline)]
    private static partial Regex KeyLikeLineRegex();

    [GeneratedRegex(@"expect:\s*staff\(\s*(?<v>'allow'|\d+)\s*,\s*(?<r>'allow'|\d+)\s*,\s*(?<a>'allow'|\d+)\s*\)")]
    private static partial Regex StaffExpectRegex();

    /// <summary>Row object literal keyed 'METHOD /path/{param}', exactly as written in tests/authz/matrix.ts.</summary>
    private static Dictionary<string, string> ReadMatrix() =>
        ParseMatrix(File.ReadAllText(Path.Combine(RepoRoot(), "tests", "authz", "matrix.ts")), "tests/authz/matrix.ts");

    private static Dictionary<string, string> ParseMatrix(string fileText, string label)
    {
        var start = fileText.IndexOf("export const MATRIX", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{label} no longer declares 'export const MATRIX'; update this reader");
        var body = fileText[start..];

        var keys = RowKeyRegex().Matches(body);
        var keyLikeLines = KeyLikeLineRegex().Matches(fileText).Count;
        Assert.True(keys.Count > 0, $"MATRIX PARSE FOUND NO ROWS in {label}");
        Assert.True(keys.Count == keyLikeLines,
            $"MATRIX PARSE MISMATCH: {label} has {keyLikeLines} lines that look like a row key but the reader parsed {keys.Count} rows; a row is written in a form the reader does not see (re-quoted, re-indented or reformatted), so its route would read as having no row");

        var rows = new Dictionary<string, string>();
        foreach (Match key in keys)
        {
            var id = $"{key.Groups["method"].Value} {key.Groups["path"].Value}";
            Assert.True(rows.TryAdd(id, RowLiteral(body, key.Index + key.Length, id)), $"MATRIX PARSE: duplicate row key '{id}' in {label}");
        }
        return rows;
    }

    /// <summary>
    /// The row's own object literal: from its opening brace to the matching closing brace, skipping braces inside strings and comments.
    /// Nothing from the next row can be in it.
    /// </summary>
    private static string RowLiteral(string text, int from, string id)
    {
        var open = from;
        while (open < text.Length && char.IsWhiteSpace(text[open])) open++;
        Assert.True(open < text.Length && text[open] == '{', $"MATRIX PARSE: row '{id}' does not start with an object literal");

        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*') { i = text.IndexOf("*/", i + 2, StringComparison.Ordinal) + 1; if (i <= 0) break; continue; }
            // A template literal can nest ${ ... `...` ... } to any depth, which a quote-skipper cannot follow. Refuse it loudly rather than guess.
            if (c == '`')
                throw new Xunit.Sdk.XunitException($"MATRIX PARSE: row '{id}' contains a template literal (a backtick string) outside any comment or ordinary string; this reader cannot follow nested ${{ }}. Write the row with ordinary quotes, or teach the reader and fact C about template literals");
            if (c is '\'' or '"')
            {
                for (i++; i < text.Length && text[i] != c; i++)
                    if (text[i] == '\\') i++;
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return text[open..(i + 1)];
        }
        throw new Xunit.Sdk.XunitException($"MATRIX PARSE: the object literal of row '{id}' is never closed");
    }

    /// <summary>The viewer's cell for a staff route: "403", "200", "404", "allow", ... Fails loudly if the row is not in staff(...) form.</summary>
    private static string ViewerCell(string rowText, string key)
    {
        var m = StaffExpectRegex().Match(rowText);
        Assert.True(m.Success, $"matrix row for {key} is a /api/staff route but has no 'expect: staff(viewer, reviewer, admin)' call, so its viewer cell cannot be derived");
        return m.Groups["v"].Value.Trim('\'');
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }

    // ---- the probe ----

    private static async Task<(HttpStatusCode Status, string? ErrorCode)> Probe(HttpClient client, Mapped route, string? cookie)
    {
        var path = ParameterRegex().Replace(route.Path, NilId);
        using var request = new HttpRequestMessage(new HttpMethod(route.Method), path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        request.Headers.Add("Origin", "https://lakeforest.portico.test");
        if (route.Method is not ("GET" or "HEAD" or "OPTIONS"))
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);
        string? code = null;
        try { code = await StaffBusinessesTests.ErrorCode(response); } catch { /* not the JSON envelope: leave null */ }
        return (response.StatusCode, code);
    }
}
