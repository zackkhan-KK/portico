// The export API, request half (W5.1 round 1, item 12 contract; W5 prerequisites items 1-5).
//   POST /api/staff/exports                     staff_admin: calls export_request; idempotent; 202 { id, status, already_open }
//   GET  /api/staff/exports/{id}                any staff: status columns only (never a storage key, attempts or lease)
//   POST /api/staff/exports/{id}/download       staff_admin: calls export_download_open, commits BEFORE it streams, audits refusals itself
// The streaming itself is real (a planted file is served) but nothing writes a file until the worker half exists (after 011).
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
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
        var key = $"exports/{tenant}/{id}.csv";
        var path = Path.Combine(storageRoot, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("insert into export_job (id, tenant_id, requested_by, scope, format, status, storage_key, row_count, completed_at) values (@id, @tenant, @requestedBy, 'full', 'csv', 'complete', @key, 3, now() - @age::interval)",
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
        var made = await priv.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'export.requested' and created_at > now() - interval '24 hours'", new { t = fx.OtherCityId });
        using var host = Host(maxPerDay: (made + 1).ToString());
        var client = Client(host, "othercity");
        var cookie = await StaffLogin.SignInAsync(client, fx.OtherAdmin);

        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(client, "/api/staff/exports", cookie)).StatusCode);   // the last one allowed
        await ClearOpenJobsAsync(fx.OtherCityId);                                                                     // it finished or failed: nothing is open
        var refused = await PostAsync(client, "/api/staff/exports", cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("\"code\":\"retry_later\"", await refused.Content.ReadAsStringAsync());
        Assert.NotNull(refused.Headers.RetryAfter);
        Assert.Equal(1, await priv.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @t and action = 'export.request_refused' and (after->>'reason') = 'rate_limit' and created_at > now() - interval '1 minute'", new { t = fx.OtherCityId }));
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
            Assert.Equal(["id", "scope", "format", "status", "row_count", "created_at", "completed_at", "failure_code"], json.EnumerateObject().Select(p => p.Name).ToArray());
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

    // ---------------------------------------------------------------- POST /api/staff/exports/{id}/download

    [Fact]
    public async Task An_admin_downloads_a_complete_export_as_an_attachment_and_the_download_is_audited_and_the_key_is_never_in_the_response()
    {
        var root = Path.Combine(Path.GetTempPath(), "portico-exports-" + Guid.NewGuid().ToString("N"));
        using var host = Host(storage: root);
        var client = Client(host);
        var (id, key) = await PlantCompleteJobAsync(fx.LakeForestId, fx.LakeAdmin.Id, root, "id,name\n1,Bakery\n", TimeSpan.FromMinutes(5));
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeAdmin);

        var response = await PostAsync(client, $"/api/staff/exports/{id}/download", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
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

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, $"/api/staff/exports/{id}/download", viewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client, $"/api/staff/exports/{id}/download", reviewer)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, $"/api/staff/exports/{id}/download", business)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, $"/api/staff/exports/{id}/download", null)).StatusCode);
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

        var unknown = await PostAsync(lake, $"/api/staff/exports/{Guid.NewGuid()}/download", lakeAdmin);
        var notComplete = await PostAsync(lake, $"/api/staff/exports/{open}/download", lakeAdmin);
        var foreign = await PostAsync(other, $"/api/staff/exports/{foreignJob}/download", otherAdmin);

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

        var response = await PostAsync(client, $"/api/staff/exports/{id}/download", cookie);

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

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, $"/api/staff/exports/{id}/download", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, $"/api/staff/exports/{id}/download", cookie)).StatusCode);
        var third = await PostAsync(client, $"/api/staff/exports/{id}/download", cookie);

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Contains("\"code\":\"retry_later\"", await third.Content.ReadAsStringAsync());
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

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/staff/exports/{id}/download") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);   // headers only: the body has not been read

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(*) from audit_event where action = 'export.downloaded' and entity_id = @id", new { id }));
    }
}
