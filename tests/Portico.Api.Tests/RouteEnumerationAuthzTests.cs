// Route enumeration against the authz matrix (W8 cycle-1 finding 3).
//
// THE GAP THIS CLOSES. tests/authz/matrix.ts and tests/lib/openapi.ts probe only the routes that api/openapi.yaml lists.
// SessionContextMiddleware default-denies only the ANONYMOUS caller on /api/staff. The role gate is `.RequireStaff(min)`, an
// endpoint FILTER (ApiRouting.cs), not endpoint metadata, so it cannot be read off the endpoint. A staff route that is in
// neither the contract nor RequireStaff is therefore open to any signed-in viewer, and nothing notices. No such hole is known
// on main; this is a tripwire.
//
//   A  every route the running app maps under /api has a row in tests/authz/matrix.ts, and every route outside /api is on the
//      short allowlist below. A new route with no row, or a new page nobody listed, fails here by name.
//   B  every mapped /api/staff/* route is probed as the LOWEST staff role (viewer) and as nobody. The viewer's expected
//      status is read from the route's matrix row (the first argument of staff(viewer, reviewer, admin)): a 403 there means
//      the route needs more than viewer, and a viewer who is not refused with 403 "forbidden" is the failure
//      "reachable without the guard the matrix says". Where the matrix lets the viewer in, the viewer must not get 401/403.
//      An anonymous caller must get 401.
//
// The check in A is mapped-routes SUBSET OF matrix, not equality: the matrix already carries rows for routes that are not on
// main yet (business, exports, claim-invite). Those are fine; a row with no route is the contract suite's concern.
//
// The matrix is read from tests/authz/matrix.ts itself. There is no second copy of the list here.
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

    /// <summary>Routes outside /api. Anything not here, and not under /api, fails fact A. Matched on the normalised path (params become {}).</summary>
    private static readonly Dictionary<string, string> NonApiAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/register/{}"] = "public registration form page (Razor); its POST is a matrix row, 'POST /register/{key}'",
        ["/staff/sign-in"] = "staff sign-in HTML page; it holds no data, the sign-in API is the guarded part",
        ["/staff/submissions/{}"] = "staff console shell (Razor); it renders no records itself, the data comes from the guarded /api/staff routes",
        ["/assets/portico.css"] = "static stylesheet for the public shell",
        ["/assets/portico.js"] = "static script for the public shell",
        ["/assets/staff.css"] = "static stylesheet for the staff console",
        ["/assets/staff.js"] = "static script for the staff console",
    };

    /// <summary>Mapped only in the test host (Infrastructure/ProbeEndpoints.cs), never in the product; not a contract route.</summary>
    private const string TestOnlyProbeRoute = "/api/staff/_probe/reviewer";

    private sealed record Mapped(string Method, string Path, string Normalised)
    {
        public string Key => $"{Method} {Path}";
    }

    [Fact]
    public void A_every_route_the_app_maps_under_api_has_a_row_in_the_authz_matrix_and_every_other_route_is_on_the_allowlist()
    {
        var matrix = ReadMatrix();
        var matrixKeys = matrix.Keys.Select(k => KeyOf(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mapped = MappedRoutes();

        // Not vacuous: an enumerator that found nothing would pass everything below.
        var seen = "enumerated: " + string.Join(" | ", mapped.Select(m => m.Key));
        Assert.True(mapped.Any(m => m is { Method: "GET", Path: "/api/staff/businesses" }), "GET /api/staff/businesses not enumerated; " + seen);
        Assert.True(mapped.Any(m => m is { Method: "PATCH", Path: "/api/staff/submissions/{id}" }), "PATCH /api/staff/submissions/{id} not enumerated; " + seen);
        Assert.True(matrix.Count > 10, "the matrix reader found almost no rows: " + matrix.Count);

        var problems = new List<string>();
        foreach (var route in mapped)
        {
            if (route.Path.Equals(TestOnlyProbeRoute, StringComparison.OrdinalIgnoreCase)) continue;

            if (route.Path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                if (!matrixKeys.Contains(route.Method + " " + route.Normalised))
                    problems.Add($"ROUTE WITH NO MATRIX ROW: {route.Key} is mapped under /api but tests/authz/matrix.ts has no row for it");
            }
            else if (!NonApiAllowlist.ContainsKey(route.Normalised))
            {
                problems.Add($"UNLISTED NON-API ROUTE: {route.Key} is mapped outside /api and is not on the allowlist in RouteEnumerationAuthzTests");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    }

    [Fact]
    public async Task B_a_viewer_is_refused_with_403_exactly_where_the_matrix_says_and_nobody_gets_in_unauthenticated()
    {
        var matrix = ReadMatrix();
        var rows = matrix.ToDictionary(kv => KeyOf(kv.Key), kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        // Every mapped staff route. A route with no matrix row is fact A's finding and is skipped here (nothing to derive).
        var staffRoutes = MappedRoutes()
            .Where(m => m.Path.StartsWith("/api/staff/", StringComparison.OrdinalIgnoreCase))
            .Where(m => !m.Path.Equals(TestOnlyProbeRoute, StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Contains(staffRoutes, m => m is { Method: "PATCH", Path: "/api/staff/submissions/{id}" });   // not vacuous

        var client = fx.ClientFor("lakeforest");
        // An account of its own, so no other class's sign-ins touch this one's TOTP step.
        var viewer = await fx.SeedLakeStaffAsync("route-enumeration-viewer", "staff_viewer");
        var cookie = await StaffLogin.SignInAsync(client, viewer);

        var problems = new List<string>();
        var probed = 0;
        foreach (var route in staffRoutes)
        {
            if (!rows.TryGetValue(route.Method + " " + route.Normalised, out var row)) continue;
            var viewerCell = ViewerCell(row, route.Key);
            probed++;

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

        Assert.True(probed >= 6, $"expected to probe at least the six staff routes on main, probed {probed}");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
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
    private static string KeyOf(string matrixKey) =>
        matrixKey.Split(' ', 2)[0] + " " + Normalise(matrixKey.Split(' ', 2)[1]);

    private static string Normalise(string path) =>
        ParameterRegex().Replace(path, "{}").TrimEnd('/') is { Length: > 0 } p ? p : "/";

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex ParameterRegex();

    // ---- the matrix, read from the file ----

    [GeneratedRegex(@"^  '(?<method>GET|POST|PATCH|PUT|DELETE) (?<path>/[^']*)': ", RegexOptions.Multiline)]
    private static partial Regex RowKeyRegex();

    [GeneratedRegex(@"expect:\s*staff\(\s*(?<v>'allow'|\d+)\s*,\s*(?<r>'allow'|\d+)\s*,\s*(?<a>'allow'|\d+)\s*\)")]
    private static partial Regex StaffExpectRegex();

    /// <summary>Row text keyed 'METHOD /path/{param}', exactly as written in tests/authz/matrix.ts.</summary>
    private static Dictionary<string, string> ReadMatrix()
    {
        var file = Path.Combine(RepoRoot(), "tests", "authz", "matrix.ts");
        var text = File.ReadAllText(file);
        var start = text.IndexOf("export const MATRIX", StringComparison.Ordinal);
        Assert.True(start >= 0, "tests/authz/matrix.ts no longer declares 'export const MATRIX'; update this reader");
        text = text[start..];

        var keys = RowKeyRegex().Matches(text);
        var rows = new Dictionary<string, string>();
        for (var i = 0; i < keys.Count; i++)
        {
            var end = i + 1 < keys.Count ? keys[i + 1].Index : text.Length;
            rows[$"{keys[i].Groups["method"].Value} {keys[i].Groups["path"].Value}"] = text[keys[i].Index..end];
        }
        return rows;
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
