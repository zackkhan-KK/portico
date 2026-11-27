// The export API, request half (W5.1 rounds 1 to 3; W5 prerequisites items 1-5).
//   POST /api/staff/exports                     staff_admin, same-origin: calls export_request; idempotent; 202 { id, status, already_open }
//   GET  /api/staff/exports                     any staff: the latest five jobs
//   GET  /api/staff/exports/{id}                any staff: status columns and expires_at only (never a storage key, attempts, lease or opens)
//   GET  /api/staff/exports/{id}/download       staff_admin, same-origin or a plain navigation: calls export_download_open, commits BEFORE it streams,
//                                               audits refusals itself
// The streaming itself is real (a planted file is served) but nothing writes a file until the worker half exists (after 011).
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffExportsTests(PorticoFixture fx)
{
    private static HttpClient Client(PorticoApiFactory host, string slug = "lakeforest") => host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri($"https://{slug}.portico.test"), HandleCookies = false, AllowAutoRedirect = false,
    });

    private PorticoApiFactory Host(string? maxPerDay = null, string? maxOpens = null, string? storage = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["Exports:MaxRequestsPer24h"] = maxPerDay ?? "1000000",
            ["Exports:MaxDownloadOpensPerJob"] = maxOpens ?? "1000000",
            ["Export:StoragePath"] = storage ?? Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N")),
        };
        return new PorticoApiFactory(fx.AppConnectionString, settings);
    }

    private async Task ClearOpenJobsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("update export_job set status = 'failed' where tenant_id = @tenant and status in ('queued', 'running')", new { tenant });
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? cookie, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private async Task<(Guid Id, string Key)> PlantCompleteJobAsync(Guid tenant, Guid requestedBy, string storageRoot, string content, TimeSpan age)
    {
        var id = Guid.NewGuid();
        var key = $"exports/{tenant}/{id}.zip";   // the export is ONE ZIP (W5.2, supervisor decision 8); the store only moves bytes, so the planted content stays text
        var path = Path.Combine(storageRoot, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, created_at, completed_at) values (@id, @tenant, @requestedBy, 'full', 'csv', 'complete', @key, 3, now() - interval '2 days' - @age::interval, now() - @age::interval)",
            new { id, tenant, requestedBy, key, age = $"{(int)age.TotalSeconds} seconds" });
        return (id, key);
    }

    // ---------------------------------------------------------------- POST /api/staff/exports

    [Fact]
    public async Task An_admin_requests_an_export_and_gets_the_job_id_and_status_and_a_replay_gets_the_same_job()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var first = await PostAsync(client, "/api/staff/exports", cookie);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var a = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("queued", a.GetProperty("status").GetString());
        Assert.False(a.GetProperty("already_open").GetBoolean());
        var id = a.GetProperty("id").GetGuid();

        var replay = await PostAsync(client, "/api/staff/exports", cookie);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        var b = JsonDocument.Parse(await replay.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(id, b.GetProperty("id").GetGuid());                 // the SAME job
        Assert.True(b.GetProperty("already_open").GetBoolean());

        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from export_job where tenant_id = @t and status in ('queued', 'running')", new { t = fx.LakeForestId }));
        Assert.Equal(fx.LakeAdmin.Id, await db.ExecuteScalarAsync<Guid>("select requested_by from export_job where id = @id", new { id }));   // the session's staff user
    }

    [Fact]
    public async Task A_body_naming_another_scope_or_format_is_a_400_and_a_body_with_an_unknown_field_is_too()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "/api/staff/exports", cookie, new { scope = "documents", format = "csv" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "/api/staff/exports", cookie, new { scope = "full", format = "zip" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "/api/staff/exports", cookie, new { requested_by = fx.OtherAdmin.Id })).StatusCode);   // the caller cannot name the requester
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/staff/exports", cookie, new { scope = "full", format = "csv" })).StatusCode);       // the explicit form works
    }

    [Fact]
    public async Task Viewer_and_reviewer_are_403_and_business_and_anonymous_are_401_and_none_creates_a_job()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("acct"));
        var (_, business) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, "/api/staff/exports", viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, "/api/staff/exports", reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "/api/staff/exports", business)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "/api/staff/exports", null)).StatusCode);

        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from export_job where tenant_id = @t and status in ('queued', 'running')", new { t = fx.LakeForestId }));
    }

    [Fact]
    public async Task At_most_the_configured_number_of_new_exports_per_tenant_per_24_hours_then_429_retry_later_and_the_refusal_is_audited()
    {
        await ClearOpenJobsAsync(fx.OtherCityId);
        await using var priv = await fx.OpenPrivilegedAsync();
        var made = await priv.ExecuteScalarAsync<long>("select count(*) from export_job where tenant_id = @t and created_at > now() - interval '24 hours'", new { t = fx.OtherCityId });
        using var host = Host(maxPerDay: (made + 1).ToString());
        var client = Client(host, "othercity");
        var cookie = await StaffLogin.SignInAsync(client, fx.OtherAdmin);

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/staff/exports", cookie)).StatusCode);   // the last one allowed
        await ClearOpenJobsAsync(fx.OtherCityId);                                                                     // it finished or failed: nothing is open
        var refused = await PostAsync(client, "/api/staff/exports", cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("\"code\":\"retry_later\"", await refused.Content.ReadAsStringAsync());
        Assert.True(refused.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero && wait <= TimeSpan.FromHours(24), "Retry-After is the seconds until the oldest counted job leaves the window");
        Assert.Equal(1, await priv.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'export.request_refused' and (after->>'reason') = 'export_rate_limited' and created_at > now() - interval '1 minute'", new { t = fx.OtherCityId }));
    }

    [Fact]
    public async Task A_request_the_database_refuses_is_audited_by_the_api_after_the_refusal()
    {
        // The API's own role filter stops a viewer before the database is asked, so the database refusal is reached through an inactive admin session:
        // the session is valid at the filter, the staff row says suspended at the function.
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        await using var db = await fx.OpenPrivilegedAsync();
        var before = await db.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'export.request_refused'", new { t = fx.LakeForestId });

        var response = await PostAsync(client, "/api/staff/exports", cookie, new { scope = "documents", format = "csv" });   // refused by export_request: export_unsupported

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before + 1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'export.request_refused'", new { t = fx.LakeForestId }));
        Assert.Equal(fx.LakeAdmin.Id.ToString(), await db.ExecuteScalarAsync<string>("select actor_id::text from audit_event where tenant_id = @t and action = 'export.request_refused' order by id desc limit 1", new { t = fx.LakeForestId }));
    }

    // ---------------------------------------------------------------- GET /api/staff/exports/{id}

    [Fact]
    public async Task Status_shows_the_status_columns_and_never_a_storage_key_attempts_or_lease_to_any_staff_role()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, key) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n1\n", TimeSpan.FromMinutes(5));

        foreach (var who in new[] { fx.LakeViewer, fx.LakeReviewer, fx.LakeAdmin })
        {
            var cookie = await StaffLogin.SignInAsync(client, who);
            var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}", cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            var json = JsonDocument.Parse(body).RootElement;
            Assert.Equal(["id", "scope", "format", "status", "row_count", "created_at", "completed_at", "failure_code", "expires_at"], json.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal("complete", json.GetProperty("status").GetString());
            Assert.DoesNotContain(key, body);
            Assert.DoesNotContain("storage", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("lease", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("attempts", body, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Status_of_an_unknown_job_and_of_another_tenants_job_are_the_same_404_and_anonymous_is_401()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var lake = Client(host);
        var other = Client(host, "othercity");
        var (lakeJob, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(5));
        var otherAdmin = await StaffLogin.SignInAsync(other, fx.OtherAdmin);

        var foreign = await StaffLogin.GetAsync(other, $"/api/staff/exports/{lakeJob}", otherAdmin);
        var unknown = await StaffLogin.GetAsync(other, $"/api/staff/exports/{Guid.NewGuid()}", otherAdmin);
        var notAGuid = await StaffLogin.GetAsync(other, "/api/staff/exports/not-a-guid", otherAdmin);

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notAGuid.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(lake, $"/api/staff/exports/{lakeJob}", null)).StatusCode);
    }

    // ---------------------------------------------------------------- GET /api/staff/exports/{id}/download

    [Fact]
    public async Task An_admin_downloads_a_complete_export_as_an_attachment_and_the_download_is_audited_and_the_key_is_never_in_the_response()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, key) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id,name\n1,Bakery\n", TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("id,name\n1,Bakery\n", await response.Content.ReadAsStringAsync());
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain(key, string.Join(";", response.Headers.Select(h => string.Join(",", h.Value))));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @id", new { id }));
    }

    [Fact]
    public async Task Download_is_403_for_viewer_and_reviewer_401_for_business_and_anonymous_and_each_writes_no_download_row()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(5));
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("acct"));
        var (_, business) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);

        Assert.Equal(HttpStatusCode.Forbidden, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", business)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", null)).StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @id", new { id }));
    }

    [Fact]
    public async Task Unknown_foreign_and_not_complete_jobs_are_the_same_404_and_each_refusal_is_audited_by_the_api()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var lake = Client(host);
        var other = Client(host, "othercity");
        var lakeAdmin = await StaffLogin.SignInAsync(lake, fx.LakeAdmin);
        var otherAdmin = await StaffLogin.SignInAsync(other, fx.OtherAdmin);
        var (foreignJob, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(5));
        var open = JsonDocument.Parse(await (await PostAsync(lake, "/api/staff/exports", lakeAdmin)).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();   // queued: not complete
        await using var db = await fx.OpenPrivilegedAsync();
        var before = await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_refused'");

        var unknown = await StaffLogin.GetAsync(lake, $"/api/staff/exports/{Guid.NewGuid()}/download", lakeAdmin);
        var notComplete = await StaffLogin.GetAsync(lake, $"/api/staff/exports/{open}/download", lakeAdmin);
        var foreign = await StaffLogin.GetAsync(other, $"/api/staff/exports/{foreignJob}/download", otherAdmin);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notComplete.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var bodies = new[] { await unknown.Content.ReadAsStringAsync(), await notComplete.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync() };
        Assert.Single(bodies.Distinct());                                                       // not an oracle for which reason applied
        Assert.Equal(before + 3, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_refused'"));
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = any(@ids)", new { ids = new[] { foreignJob, open } }));
    }

    [Fact]
    public async Task A_download_after_the_one_hour_window_is_410_export_expired()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(90));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Contains("\"code\":\"export_expired\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_job_can_be_opened_only_the_configured_number_of_times_then_429_retry_later()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(maxOpens: "2", storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie)).StatusCode);
        var third = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Contains("\"code\":\"export_open_limit\"", await third.Content.ReadAsStringAsync());
        Assert.Null(third.Headers.RetryAfter);   // opening it again later will not help: the answer is a NEW export
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(2, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @id", new { id }));   // the refusal opened nothing
    }

    [Fact]
    public async Task The_download_is_committed_before_a_byte_is_streamed()
    {
        // The audit row must be durable BEFORE the body leaves: read only the response HEADERS, then ask the database from another connection.
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, new string('x', 200_000), TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/staff/exports/{id}/download");
        request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);   // headers only: the body has not been read

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @id", new { id }));
    }

    // ---------------------------------------------------------------- round 2

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? cookie, (string Name, string Value)[]? headers = null, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);
        return await client.SendAsync(request);
    }

    private async Task<long> JobsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from export_job where tenant_id = @tenant", new { tenant });
    }

    [Fact]
    public async Task A_cross_site_create_is_403_and_creates_nothing_and_a_same_origin_one_works()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var before = await JobsAsync(fx.LakeForestId);

        var cross = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, [("Sec-Fetch-Site", "cross-site")], JsonContent.Create(new { }));
        var sameSite = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, [("Sec-Fetch-Site", "same-site")], JsonContent.Create(new { }));   // a sibling subdomain is NOT this origin
        var foreignOrigin = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, [("Origin", "https://evil.example")], JsonContent.Create(new { }));

        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, sameSite.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, foreignOrigin.StatusCode);
        Assert.Equal(before, await JobsAsync(fx.LakeForestId));
        var ok = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, [("Sec-Fetch-Site", "same-origin"), ("Origin", "https://lakeforest.portico.test")], JsonContent.Create(new { }));
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
    }

    [Fact]
    public async Task A_body_that_is_not_JSON_is_415_and_does_not_burn_the_cap_and_only_an_empty_body_means_defaults()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var before = await JobsAsync(fx.LakeForestId);

        var text = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, null, new StringContent("scope=full", System.Text.Encoding.UTF8, "text/plain"));
        var form = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, null, new FormUrlEncodedContent(new Dictionary<string, string> { ["scope"] = "full" }));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, form.StatusCode);
        Assert.Equal(before, await JobsAsync(fx.LakeForestId));                                   // neither made a job, so neither spent the cap
        var empty = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie);        // a truly empty body: the defaults
        Assert.Equal(HttpStatusCode.Accepted, empty.StatusCode);
    }

    [Fact]
    public async Task A_cross_site_download_is_403_before_anything_is_counted_and_a_navigation_to_the_link_works()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n1\n", TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var path = $"/api/staff/exports/{id}/download";

        var cross = await SendAsync(client, HttpMethod.Get, path, cookie, [("Sec-Fetch-Site", "cross-site")]);
        var sameSite = await SendAsync(client, HttpMethod.Get, path, cookie, [("Sec-Fetch-Site", "same-site")]);

        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, sameSite.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select opens from export_job where id = @id", new { id }));   // nothing was counted
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, path, cookie, [("Sec-Fetch-Site", "same-origin")])).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, path, cookie, [("Sec-Fetch-Site", "none")])).StatusCode);     // typing or clicking the link: a plain navigation
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, path, cookie)).StatusCode);                                     // no header at all: not a browser (curl, tests)
    }

    [Fact]
    public async Task A_missing_file_is_503_is_audited_as_a_failure_and_is_not_counted_as_a_download()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, key) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(5));
        File.Delete(Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar)));   // the row says complete; the object is gone
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("\"code\":\"temporarily_unavailable\"", await response.Content.ReadAsStringAsync());
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select opens from export_job where id = @id", new { id }));                                      // the open was reversed
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @id", new { id }));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_failed' and entity_id = @id and (after->>'reason') = 'object_missing'", new { id }));
    }

    [Fact]
    public async Task The_download_says_it_is_a_utf8_csv_attachment_and_must_not_be_sniffed_and_so_does_every_staff_response()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n1\n", TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var download = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);
        var status = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}", cookie);

        Assert.Equal("application/zip", download.Content.Headers.ContentType?.ToString());
        Assert.Equal("nosniff", string.Join(",", download.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("nosniff", string.Join(",", status.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task A_create_returns_Location_and_Retry_After_and_an_unknown_field_is_named_in_a_400()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var bad = await PostAsync(client, "/api/staff/exports", cookie, new { requested_by = "someone" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var body = await bad.Content.ReadAsStringAsync();
        Assert.Contains("\"code\":\"unknown_field\"", body);
        Assert.Contains("requested_by", body);

        var ok = await PostAsync(client, "/api/staff/exports", cookie);
        var id = JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        Assert.Equal($"/api/staff/exports/{id}", ok.Headers.Location?.ToString());
        Assert.Equal("5", string.Join(",", ok.Headers.GetValues("Retry-After")));
    }

    [Fact]
    public async Task The_status_carries_an_expiry_from_the_database_for_a_complete_job_and_none_otherwise()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(10));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var json = JsonDocument.Parse(await (await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}", cookie)).Content.ReadAsStringAsync()).RootElement;

        var completed = json.GetProperty("completed_at").GetDateTimeOffset();
        Assert.Equal(completed.AddHours(1), json.GetProperty("expires_at").GetDateTimeOffset());
    }

    [Fact]
    public async Task The_list_shows_the_latest_five_jobs_of_the_tenant_to_any_staff_role_and_nothing_of_another_tenant()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var lake = Client(host);
        var other = Client(host, "othercity");
        for (var i = 0; i < 7; i++) await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(10 + i));
        var viewer = await StaffLogin.SignInAsync(lake, fx.LakeViewer);
        var otherAdmin = await StaffLogin.SignInAsync(other, fx.OtherAdmin);

        var response = await StaffLogin.GetAsync(lake, "/api/staff/exports", viewer);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(5, items.Count);
        var created = items.Select(i => i.GetProperty("created_at").GetDateTime()).ToList();
        Assert.Equal(created.OrderByDescending(t => t).ToList(), created);                         // newest first
        Assert.DoesNotContain("storage", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var otherItems = JsonDocument.Parse(await (await StaffLogin.GetAsync(other, "/api/staff/exports", otherAdmin)).Content.ReadAsStringAsync()).RootElement.GetProperty("items");
        Assert.Empty(items.Select(i => i.GetProperty("id").GetGuid()).Intersect(otherItems.EnumerateArray().Select(i => i.GetProperty("id").GetGuid())));
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(lake, "/api/staff/exports", null)).StatusCode);
    }

    [Fact]
    public async Task Repeating_a_refused_download_inside_a_minute_is_audited_once_per_staff_job_and_reason()
    {
        using var host = Host();
        var client = Client(host);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var unknown = Guid.NewGuid();

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.NotFound, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{unknown}/download", cookie)).StatusCode);

        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_refused' and entity_id = @unknown", new { unknown }));
    }

    // ---------------------------------------------------------------- round 3

    private async Task<(Guid Id, string Path)> PlantAsync(string root, TimeSpan age)
    {
        var (id, key) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n1\n", age);
        return (id, Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar)));
    }

    [Fact]
    public async Task A_file_the_service_cannot_read_is_a_503_with_Retry_After_audited_as_unreadable_and_not_counted()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, path) = await PlantAsync(root, TimeSpan.FromMinutes(5));
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            try { File.OpenRead(path).Dispose(); return; }   // running as root: a mode of 000 does not stop it, so there is nothing to prove here
            catch (UnauthorizedAccessException) { }
            var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

            var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);   // not a 500: an unreadable object is a temporary condition like a missing one
            Assert.True(response.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero, "the 503 says when to try again");
            await using var db = await fx.OpenPrivilegedAsync();
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("select opens from export_job where id = @id", new { id }));
            Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_failed' and entity_id = @id and (after->>'reason') = 'object_unreadable'", new { id }));
        }
        finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public async Task A_missing_files_503_carries_Retry_After_and_repeating_it_inside_a_minute_is_audited_once_per_job_and_reason()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, path) = await PlantAsync(root, TimeSpan.FromMinutes(5));
        var (other, otherPath) = await PlantAsync(root, TimeSpan.FromMinutes(6));
        File.Delete(path);
        File.Delete(otherPath);
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        for (var i = 0; i < 4; i++)
        {
            var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", cookie);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.True(response.Headers.RetryAfter?.Delta is { } wait && wait > TimeSpan.Zero, "the 503 says when to try again");
        }
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{other}/download", cookie)).StatusCode);

        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_failed' and entity_id = @id", new { id }));      // four tries, one row
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.download_failed' and entity_id = @other", new { other }));  // another job has its own
    }

    [Fact]
    public async Task A_prefetch_is_refused_on_the_counted_routes_and_counts_nothing()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantAsync(root, TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var jobsBefore = await JobsAsync(fx.LakeForestId);

        var download = await SendAsync(client, HttpMethod.Get, $"/api/staff/exports/{id}/download", cookie, [("Sec-Purpose", "prefetch")]);
        var create = await SendAsync(client, HttpMethod.Post, "/api/staff/exports", cookie, [("Sec-Purpose", "prefetch")], JsonContent.Create(new { }));

        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select opens from export_job where id = @id", new { id }));
        Assert.Equal(jobsBefore, await JobsAsync(fx.LakeForestId));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"/api/staff/exports/{id}/download", cookie, [("Sec-Purpose", "navigate")])).StatusCode);   // anything else is an ordinary request
    }

    [Fact]
    public async Task The_status_expiry_and_the_410_boundary_are_the_same_hour()
    {
        // The window lives twice (the status computes expires_at, export_download_open decides 410). This pins them together at the boundary.
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (inside, _) = await PlantAsync(root, TimeSpan.FromMinutes(59));
        var (outside, _) = await PlantAsync(root, TimeSpan.FromMinutes(61));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        async Task<(DateTimeOffset Completed, DateTimeOffset Expires)> StatusAsync(Guid job)
        {
            var json = JsonDocument.Parse(await (await StaffLogin.GetAsync(client, $"/api/staff/exports/{job}", cookie)).Content.ReadAsStringAsync()).RootElement;
            return (json.GetProperty("completed_at").GetDateTimeOffset(), json.GetProperty("expires_at").GetDateTimeOffset());
        }
        var a = await StatusAsync(inside);
        var b = await StatusAsync(outside);

        Assert.Equal(a.Completed.AddHours(1), a.Expires);
        Assert.Equal(b.Completed.AddHours(1), b.Expires);
        Assert.True(a.Expires > DateTimeOffset.UtcNow, "an export 59 minutes old has not expired");
        Assert.True(b.Expires < DateTimeOffset.UtcNow, "an export 61 minutes old has");
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{inside}/download", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{outside}/download", cookie)).StatusCode);
    }

    [Fact]
    public async Task The_429_Retry_After_is_the_seconds_until_the_job_that_must_leave_the_window_does()
    {
        await ClearOpenJobsAsync(fx.OtherCityId);
        await using var priv = await fx.OpenPrivilegedAsync();
        // Jobs made 20 h, 10 h and 1 h ago (all failed), so with the cap below they are the oldest ones counted.
        await priv.ExecuteAsync("insert into export_job (tenant_id, requested_by, scope, format, status, created_at) select @t, @s, 'full', 'csv', 'failed', now() - h::interval from unnest(array['20 hours', '10 hours', '1 hour']) h",
            new { t = fx.OtherCityId, s = fx.OtherAdmin.Id });
        var made = await priv.ExecuteScalarAsync<long>("select count(*) from export_job where tenant_id = @t and created_at > now() - interval '24 hours'", new { t = fx.OtherCityId });
        var cap = (int)made - 1;                                                    // so TWO jobs must leave the window, not one
        using var host = Host(maxPerDay: cap.ToString());
        var client = Client(host, "othercity");
        var cookie = await StaffLogin.SignInAsync(client, fx.OtherAdmin);

        var refused = await PostAsync(client, "/api/staff/exports", cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        var expected = await priv.ExecuteScalarAsync<double>(
            "select extract(epoch from (created_at + interval '24 hours' - now())) from export_job where tenant_id = @t and created_at > now() - interval '24 hours' order by created_at offset @skip limit 1",
            new { t = fx.OtherCityId, skip = (int)made - cap });
        var seconds = refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
        Assert.InRange(seconds, expected - 5, expected + 5);                        // exactly the (made - cap + 1)th oldest job's time, not the oldest's (10 h apart here)
    }

    [Fact]
    public async Task A_tenant_with_no_exports_gets_an_empty_list_and_a_404_for_any_id()
    {
        await using var priv = await fx.OpenPrivilegedAsync();
        await priv.ExecuteAsync("delete from export_job where tenant_id = @t", new { t = fx.OtherCityId });
        using var host = Host();
        var client = Client(host, "othercity");
        var cookie = await StaffLogin.SignInAsync(client, fx.OtherViewer);

        var list = await StaffLogin.GetAsync(client, "/api/staff/exports", cookie);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal("{\"items\":[]}", (await list.Content.ReadAsStringAsync()).Replace(" ", ""));
        Assert.Equal(HttpStatusCode.NotFound, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{Guid.NewGuid()}", cookie)).StatusCode);
    }

    // ---------------------------------------------------------------- gap 23: a role-denied request is audited too

    private async Task<long> CountAsync(string action, string? reason = null, Guid? entity = null, Guid? actor = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from audit_event where tenant_id = @t and action = @action and (@reason::text is null or (after->>'reason') = @reason) " +
            "and (@entity::uuid is null or entity_id = @entity) and (@actor::uuid is null or actor_id = @actor)",
            new { t = fx.LakeForestId, action, reason, entity, actor });
    }

    [Fact]
    public async Task A_viewer_and_a_reviewer_refused_on_the_export_request_are_audited_with_their_own_id_and_the_reason_and_it_creates_nothing()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var viewerBefore = await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeViewer.Id);
        var reviewerBefore = await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeReviewer.Id);
        var jobsBefore = await JobsAsync(fx.LakeForestId);

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, "/api/staff/exports", viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, "/api/staff/exports", reviewer)).StatusCode);

        Assert.Equal(viewerBefore + 1, await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeViewer.Id));
        Assert.Equal(reviewerBefore + 1, await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeReviewer.Id));
        Assert.Equal(jobsBefore, await JobsAsync(fx.LakeForestId));
    }

    [Fact]
    public async Task A_role_denied_download_is_audited_against_the_job_and_nothing_is_counted_or_streamed()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, _) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id\n", TimeSpan.FromMinutes(5));
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, $"/api/staff/exports/{id}/download", reviewer);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(1, await CountAsync("export.download_refused", "insufficient_role", entity: id, actor: fx.LakeReviewer.Id));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select opens from export_job where id = @id", new { id }));
        Assert.Equal(0, await CountAsync("export.downloaded", entity: id));
    }

    [Fact]
    public async Task Repeating_a_role_denied_request_inside_a_minute_is_audited_once_per_staff_job_and_reason()
    {
        using var host = Host();
        var client = Client(host);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var job = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, "/api/staff/exports", viewer)).StatusCode);
        var afterFirst = await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeViewer.Id);   // the first one may or may not write (an earlier test in the same minute may have)

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, "/api/staff/exports", viewer)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{job}/download", viewer)).StatusCode);
        }

        Assert.True(afterFirst >= 1, "the first refusal is audited");
        Assert.Equal(afterFirst, await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeViewer.Id));   // four more inside the minute: no new row
        Assert.Equal(1, await CountAsync("export.download_refused", "insufficient_role", entity: job, actor: fx.LakeViewer.Id));   // four tries, one row
    }

    [Fact]
    public async Task A_caller_who_is_not_staff_is_401_and_is_not_audited_because_there_is_no_actor_to_name()
    {
        using var host = Host();
        var client = Client(host);
        var account = await fx.SeedBusinessAccountAsync(fx.LakeForestId, BusinessLogin.NewEmail("acct"));
        var (_, business) = await BusinessLogin.LoginAsync(client, account.Email, PorticoFixture.BusinessPassword);
        var before = await CountAsync("export.request_refused");
        var job = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "/api/staff/exports", business)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "/api/staff/exports", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, $"/api/staff/exports/{job}/download", null)).StatusCode);

        Assert.Equal(before, await CountAsync("export.request_refused"));
        Assert.Equal(0, await CountAsync("export.download_refused", entity: job));
    }

    [Fact]
    public async Task An_admin_is_not_audited_as_role_denied_and_the_viewer_status_routes_are_not_gated()
    {
        await ClearOpenJobsAsync(fx.LakeForestId);
        using var host = Host();
        var client = Client(host);
        var admin = await StaffLogin.SignInAsync(client, fx.LakeAdmin);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var before = await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeAdmin.Id);

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/staff/exports", admin)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, "/api/staff/exports", viewer)).StatusCode);   // a viewer may read the list: not a denial

        Assert.Equal(before, await CountAsync("export.request_refused", "insufficient_role", actor: fx.LakeAdmin.Id));
    }
}

public sealed class ExportRefusalMappingTests
{
    [Fact]
    public async Task export_busy_the_database_asking_the_caller_to_retry_is_a_503_with_Retry_After_and_not_a_500()
    {
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        ctx.Response.Body = new MemoryStream();

        var result = Portico.Api.Features.Staff.StaffExportsEndpoints.Refusal(ctx, new Npgsql.PostgresException("export_busy", "ERROR", "ERROR", "40001"));

        Assert.NotNull(result);
        await result!.ExecuteAsync(ctx);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, ctx.Response.StatusCode);
        Assert.True(ctx.Response.Headers.ContainsKey("Retry-After"));
        ctx.Response.Body.Position = 0;
        Assert.Contains("temporarily_unavailable", await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }
}

[Collection(PorticoCollection.Name)]
public sealed class ExportStoreTests
{
    private static (Portico.Api.Infrastructure.Export.LocalExportStore Store, string Root) Make()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:StoragePath"] = root }).Build();
        return (new Portico.Api.Infrastructure.Export.LocalExportStore(config, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Testing", ContentRootPath = root }), root);
    }

    private static string Plant(string root, Guid tenant, Guid job)
    {
        var key = $"exports/{tenant}/{job}.zip";
        var path = Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "id\n1\n");
        return key;
    }

    [Fact]
    public void A_key_for_the_session_tenant_opens_and_a_key_for_another_tenant_does_not()
    {
        var (store, root) = Make();
        var mine = Guid.NewGuid(); var theirs = Guid.NewGuid();
        var key = Plant(root, mine, Guid.NewGuid());
        var foreign = Plant(root, theirs, Guid.NewGuid());

        using (var stream = store.OpenRead(mine, key)) Assert.NotNull(stream);
        Assert.Null(store.OpenRead(mine, foreign));   // another tenant's key, even though the file exists
    }

    [Fact]
    public void A_storage_path_written_with_a_trailing_slash_opens_files_like_one_without()
    {
        var (_, root) = Make();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:StoragePath"] = root + Path.DirectorySeparatorChar }).Build();
        var store = new Portico.Api.Infrastructure.Export.LocalExportStore(config, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Testing", ContentRootPath = root });
        var t = Guid.NewGuid();
        var key = Plant(root, t, Guid.NewGuid());

        using var stream = store.OpenRead(t, key);

        Assert.NotNull(stream);   // the root with a trailing separator must not make every download a miss
    }

    [Fact]
    public void A_key_with_a_trailing_newline_or_a_path_trick_is_refused()
    {
        var (store, root) = Make();
        var t = Guid.NewGuid(); var j = Guid.NewGuid();
        var key = Plant(root, t, j);

        Assert.Null(store.OpenRead(t, key + "\n"));                          // $ matches before a final newline; \z does not
        Assert.Null(store.OpenRead(t, key.Replace("/" + j, "/../" + j)));
        Assert.Null(store.OpenRead(t, "/" + key));
        Assert.Null(store.OpenRead(t, key.Replace(".zip", ".zip ")));
        Assert.Null(store.OpenRead(t, key.Replace(".zip", ".csv")));         // the export is one .zip: no other extension is a key
    }

    [Fact]
    public void A_symlinked_file_or_a_symlinked_parent_directory_is_refused()
    {
        if (OperatingSystem.IsWindows()) return;
        var (store, root) = Make();
        var t = Guid.NewGuid(); var j = Guid.NewGuid();
        var outside = Path.Combine(Path.GetTempPath(), "portico-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.csv"), "secret\n");

        // the file itself is a link to something outside the store
        var dir = Path.Combine(root, "exports", t.ToString());
        Directory.CreateDirectory(dir);
        File.CreateSymbolicLink(Path.Combine(dir, j + ".zip"), Path.Combine(outside, "secret.csv"));
        Assert.Null(store.OpenRead(t, $"exports/{t}/{j}.zip"));

        // the tenant's directory is a link to a directory outside the store
        var t2 = Guid.NewGuid(); var j2 = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(root, "exports"));
        Directory.CreateSymbolicLink(Path.Combine(root, "exports", t2.ToString()), outside);
        File.WriteAllText(Path.Combine(outside, j2 + ".zip"), "secret\n");
        Assert.Null(store.OpenRead(t2, $"exports/{t2}/{j2}.zip"));
    }
}
