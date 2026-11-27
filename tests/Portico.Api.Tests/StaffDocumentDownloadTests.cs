// GET /api/staff/submissions/{id}/documents/{documentId}/download
//
// The rule (from the owner, via W2.2): attachments are stored with scan_status 'pending' and nothing marks
// them clean yet, so a file may be downloaded ONLY when scan_status is 'clean'. Anything else is refused by the
// API itself, with 409 and a JSON error, and the file is never opened, so no byte of it can leave. The UI hiding
// a link is a courtesy; this is the control.
//
// The bytes come through IStaffDocumentSource, a read seam this slice owns. These tests register a fake for it,
// and prove the file is never even opened for a file that is not clean.
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Staff;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffDocumentDownloadTests(PorticoFixture fx)
{
    /// <summary>Not 'commercial_registration': the public registration tests need that key absent from 'othercity'.</summary>
    private const string ForeignForm = "w4_foreign_form";

    private static readonly byte[] Content = "%PDF-1.4 this is the file the reviewer asked for\n"u8.ToArray();

    private sealed class FakeSource : IStaffDocumentSource
    {
        public int Opens;
        public Dictionary<string, byte[]> Files { get; } = [];

        public Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct)
        {
            Interlocked.Increment(ref Opens);
            return Task.FromResult<Stream?>(Files.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null);
        }
    }

    private HttpClient ClientWith(FakeSource? source, out WebApplicationFactory<Program> factory)
    {
        const string slug = "lakeforest";
        factory = fx.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            if (source is not null) s.AddSingleton<IStaffDocumentSource>(source);
        }));
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"https://{slug}.portico.test"),
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
    }

    private static string Url(Guid submission, Guid document) => $"/api/staff/submissions/{submission}/documents/{document}/download";

    // ---- the gate -------------------------------------------------------------------------------

    [Theory]
    [InlineData("pending", "awaiting a virus scan")]
    [InlineData("infected", "blocked")]
    [InlineData("skipped", "wasn't scanned")]
    public async Task A_file_that_is_not_clean_is_refused_with_409_and_is_never_opened(string scan, string words)
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, scan);
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);
        var bytes = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("document_not_clean", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);   // an error body, not a stream
        Assert.Null(response.Content.Headers.ContentDisposition);
        Assert.DoesNotContain("%PDF", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Contains(words, System.Text.Encoding.UTF8.GetString(bytes), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, source.Opens);   // the storage was never asked for it
        Assert.Equal(0, await DownloadAuditCount(document));
    }

    [Fact]
    public async Task A_clean_file_streams_as_an_attachment_with_safe_headers_and_one_audit_row()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean", filename: "lease agreement.pdf");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);   // reading a submission already includes its files

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Content, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);   // never rendered by the browser
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("lease agreement.pdf", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-store", string.Join(",", response.Headers.GetValues("Cache-Control")));
        Assert.Equal(1, source.Opens);

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync("""
            select tenant_id, actor_type, actor_id, entity_type, entity_id from audit_event
            where action = 'submission_document.downloaded' and entity_id = @document
            """, new { document });
        Assert.Equal(fx.LakeForestId, (Guid)row.tenant_id);
        Assert.Equal("staff", (string)row.actor_type);
        Assert.Equal(fx.LakeViewer.Id, (Guid)row.actor_id);
        Assert.Equal("submission_document", (string)row.entity_type);
    }

    [Fact]
    public async Task A_filename_that_could_break_the_header_is_neutralised()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean", filename: "a\"b\r\nX-Injected: 1.pdf");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Injected"));
    }

    [Fact]
    public async Task If_the_audit_insert_fails_no_byte_of_the_file_is_sent()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);
            var body = await response.Content.ReadAsByteArrayAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("%PDF", System.Text.Encoding.UTF8.GetString(body));
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }
    }

    // ---- who and what ---------------------------------------------------------------------------

    [Fact]
    public async Task Another_tenants_document_and_a_document_of_another_submission_are_404_and_never_opened()
    {
        var (_, foreignDoc, foreignKey) = await NewDocument(fx.OtherCityId, "clean", formKey: ForeignForm);
        var (mine, myDoc, myKey) = await NewDocument(fx.LakeForestId, "clean");
        var (otherOfMine, _, _) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource { Files = { [foreignKey] = Content, [myKey] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var foreign = await StaffLogin.GetAsync(client, Url(mine, foreignDoc), cookie);
        var wrongParent = await StaffLogin.GetAsync(client, Url(otherOfMine, myDoc), cookie);
        var absent = await StaffLogin.GetAsync(client, Url(mine, Guid.Empty), cookie);

        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongParent.StatusCode);
        Assert.Equal(await absent.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync());   // no existence oracle
        Assert.Equal(0, source.Opens);
    }

    [Fact]
    public async Task A_request_with_no_session_gets_401_and_a_malformed_id_gets_404()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        Assert.Equal(HttpStatusCode.Unauthorized, (await StaffLogin.GetAsync(client, Url(submission, document), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await StaffLogin.GetAsync(client, $"/api/staff/submissions/{submission}/documents/not-a-guid/download", cookie)).StatusCode);
        Assert.Equal(0, source.Opens);
    }

    [Fact]
    public async Task A_clean_file_whose_storage_has_lost_it_is_a_plain_error_and_audits_nothing()
    {
        var (submission, document, _) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource();   // the key is not in storage
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("document_missing", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal(0, await DownloadAuditCount(document));
    }

    [Fact]
    public async Task With_no_document_storage_configured_a_clean_file_is_refused_with_503_not_a_stream()
    {
        var (submission, document, _) = await NewDocument(fx.LakeForestId, "clean");
        using var client = ClientWith(null, out var factory);   // production today: nothing registered the read seam
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("downloads_unavailable", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, await DownloadAuditCount(document));
    }

    // ---- what the detail tells the screen ---------------------------------------------------------

    [Fact]
    public async Task The_detail_marks_only_a_clean_file_as_downloadable()
    {
        var (submission, _, _) = await NewDocument(fx.LakeForestId, "pending");
        await NewDocumentOn(fx.LakeForestId, submission, "clean");
        await NewDocumentOn(fx.LakeForestId, submission, "infected");
        await NewDocumentOn(fx.LakeForestId, submission, "skipped");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var response = await StaffLogin.GetAsync(client, $"/api/staff/submissions/{submission}", cookie);
        var documents = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("documents").EnumerateArray()
            .ToDictionary(d => d.GetProperty("scan_status").GetString()!, d => d.GetProperty("downloadable").GetBoolean());

        Assert.Equal(new Dictionary<string, bool> { ["pending"] = false, ["clean"] = true, ["infected"] = false, ["skipped"] = false }, documents);
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private async Task<(Guid Submission, Guid Document, string Key)> NewDocument(Guid tenantId, string scanStatus, string filename = "evidence.pdf", string formKey = "commercial_registration")
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("""
            insert into form_definition (tenant_id, key, version, title, schema, is_active)
            values (@tenantId, @formKey, 1, 'Business Registration', '{"fields":[]}', true)
            on conflict do nothing
            """, new { tenantId, formKey });
        var submission = await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status)
            select f.tenant_id, f.id, f.version, '{}'::jsonb, 'submitted'
            from form_definition f where f.tenant_id = @tenantId and f.key = @formKey and f.is_active
            returning id
            """, new { tenantId, formKey });
        var (document, key) = await InsertDocument(db, tenantId, submission, scanStatus, filename);
        return (submission, document, key);
    }

    private async Task NewDocumentOn(Guid tenantId, Guid submission, string scanStatus)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await InsertDocument(db, tenantId, submission, scanStatus, $"{scanStatus}.pdf");
    }

    private static async Task<(Guid Id, string Key)> InsertDocument(Npgsql.NpgsqlConnection db, Guid tenantId, Guid submission, string scanStatus, string filename)
    {
        var key = $"tests/{Guid.NewGuid():N}";
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
            values (@tenantId, @submission, @filename, 'application/pdf', @size, @key, 'sha256:test', @scanStatus)
            returning id
            """, new { tenantId, submission, filename, size = Content.Length, key, scanStatus });
        return (id, key);
    }

    private async Task<int> DownloadAuditCount(Guid document)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where action = 'submission_document.downloaded' and entity_id = @document", new { document });
    }
}
