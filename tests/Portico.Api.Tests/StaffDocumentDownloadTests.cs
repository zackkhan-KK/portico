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


    private static readonly byte[] Content = "%PDF-1.4 this is the file the reviewer asked for\n"u8.ToArray();

    private sealed class FakeSource : IStaffDocumentSource
    {
        public int Opens;
        public List<Guid> Tenants { get; } = [];
        public Dictionary<string, byte[]> Files { get; } = [];

        /// <summary>Runs while the file is being opened: the scanner changing its mind mid-request.</summary>
        public Func<Task>? WhileOpening { get; set; }

        public async Task<Stream?> OpenReadAsync(Guid tenantId, string storageKey, CancellationToken ct)
        {
            Interlocked.Increment(ref Opens);
            lock (Tenants) Tenants.Add(tenantId);
            if (WhileOpening is not null) await WhileOpening();
            return Files.TryGetValue(storageKey, out var bytes) ? new MemoryStream(bytes) : null;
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
        Assert.Equal([scan], await RefusedReasons(document));   // R4: the refusal itself is on the record, with why

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync(
            "select tenant_id, actor_type, actor_id, entity_type from audit_event where action = 'submission_document.download_refused' and entity_id = @document", new { document });
        Assert.Equal(fx.LakeForestId, (Guid)row.tenant_id);
        Assert.Equal("staff", (string)row.actor_type);
        Assert.Equal(fx.LakeReviewer.Id, (Guid)row.actor_id);
        Assert.Equal("submission_document", (string)row.entity_type);
    }

    [Fact]
    public async Task If_the_audit_insert_fails_a_REFUSED_download_fails_closed_too()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "pending");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);   // an unaudited refusal is not a quiet 409
            Assert.Equal("internal_error", await StaffBusinessesTests.ErrorCode(response));
            Assert.Equal(0, source.Opens);
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }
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
        Assert.Equal([fx.LakeForestId], source.Tenants);   // storage is asked for THIS session's tenant, never another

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

    // ---- a prefetch is not a click (W1.2) ----

    [Theory]
    [InlineData("prefetch")]
    [InlineData("prefetch;prerender")]
    [InlineData("Prefetch")]
    public async Task A_prefetch_of_the_download_link_is_refused_403_cross_site_request_and_opens_nothing_audits_nothing_and_does_not_count(string purpose)
    {
        // A page can ask the browser to fetch a link AHEAD of a click (<link rel=prefetch>, speculation rules). It is a same-origin GET, so the origin
        // check lets it through, and the download is a counted, audited, once-only-ish action that nobody clicked. A prefetch must be refused BEFORE any of that.
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        using var request = new HttpRequestMessage(HttpMethod.Get, Url(submission, document));
        request.Headers.Add("Cookie", cookie);
        request.Headers.Add("Sec-Purpose", purpose);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");   // the browser says it is OUR page asking: that is the case the origin check cannot catch
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("cross_site_request", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal(0, source.Opens);                                                  // the file was never opened
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'submission_document.downloaded' and entity_id = @document", new { document }));
    }

    [Fact]
    public async Task The_same_download_without_a_prefetch_header_still_works_and_so_does_an_ordinary_navigation_purpose()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, Url(submission, document), cookie)).StatusCode);

        using var navigate = new HttpRequestMessage(HttpMethod.Get, Url(submission, document));
        navigate.Headers.Add("Cookie", cookie);
        navigate.Headers.Add("Sec-Purpose", "navigate");   // anything but a prefetch is an ordinary request
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(navigate)).StatusCode);
    }

    [Fact]
    public async Task A_file_the_scanner_condemns_while_it_is_being_opened_is_not_sent()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean");
        var source = new FakeSource
        {
            Files = { [key] = Content },
            WhileOpening = async () =>
            {
                await using var db = await fx.OpenPrivilegedAsync();
                await db.ExecuteAsync("update submission_document set scan_status = 'infected' where id = @document", new { document });
            },
        };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("document_not_clean", await StaffBusinessesTests.ErrorCode(response));
        Assert.DoesNotContain("%PDF", System.Text.Encoding.UTF8.GetString(body));
        var text = System.Text.Encoding.UTF8.GetString(body);
        Assert.Contains("blocked", text, StringComparison.OrdinalIgnoreCase);              // the real status, not "awaiting a scan"
        Assert.DoesNotContain("awaiting", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await DownloadAuditCount(document));
        Assert.Equal(["changed_during_request"], await RefusedReasons(document));
        // The audit row says what refused it: the status the file HAD by then, not only that it changed.
        await using var priv = await fx.OpenPrivilegedAsync();
        Assert.Equal("infected", await priv.ExecuteScalarAsync<string>(
            "select after->>'status' from audit_event where action = 'submission_document.download_refused' and entity_id = @document", new { document }));
    }

    [Fact]
    public async Task A_refusal_at_the_gate_records_the_status_that_refused_it()
    {
        var (submission, document, _skippedKey) = await NewDocument(fx.LakeForestId, "skipped");
        using var client = ClientWith(new FakeSource(), out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        await StaffLogin.GetAsync(client, Url(submission, document), cookie);

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync("select after->>'reason' as reason, after->>'status' as status from audit_event where action = 'submission_document.download_refused' and entity_id = @document", new { document });
        Assert.Equal("skipped", (string)row.reason);
        Assert.Equal("skipped", (string)row.status);
    }

    [Fact]
    public async Task The_detail_names_a_file_only_by_its_cleaned_download_name_the_raw_filename_never_leaves_the_API()
    {
        const string hostile = "ev\u202Eil\u0007 name\r\n.pdf";
        var (submission, document, _hostileKey) = await NewDocument(fx.LakeForestId, "clean", filename: hostile);
        using var client = ClientWith(new FakeSource(), out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, $"/api/staff/submissions/{submission}", cookie);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(text);
        var file = doc.RootElement.GetProperty("documents").EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == document);
        Assert.False(file.TryGetProperty("filename", out var rawName));                                  // no raw name at all
        var cleaned = file.GetProperty("download_name").GetString()!;
        Assert.Equal(StaffDocumentsEndpointsSafeName(hostile), cleaned);
        Assert.DoesNotContain(cleaned, c => char.IsControl(c) || c == '\u202E');
        Assert.DoesNotContain("ev\\u202Eil", text);                                            // and not smuggled in under another key
    }

    private static string StaffDocumentsEndpointsSafeName(string raw) => Portico.Api.Features.Staff.StaffDocumentsEndpoints.SafeName(raw);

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
        var (_, foreignDoc, foreignKey) = await NewDocument(await PrivateTenant.EnsureAsync(fx), "clean");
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
    public async Task A_foreign_document_under_its_own_foreign_submission_is_404_and_never_opened()
    {
        var (foreignSubmission, foreignDoc, foreignKey) = await NewDocument(await PrivateTenant.EnsureAsync(fx), "clean");
        var source = new FakeSource { Files = { [foreignKey] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(foreignSubmission, foreignDoc), cookie);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal(0, source.Opens);
        Assert.Equal(0, await DownloadAuditCount(foreignDoc));
        Assert.Empty(await RefusedReasons(foreignDoc));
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

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("a/../../b")]
    [InlineData("/etc/passwd")]
    [InlineData("\\server\\share")]
    [InlineData("a\\b")]
    public async Task A_storage_key_that_is_not_a_plain_relative_key_is_never_passed_to_storage(string key)
    {
        var (submission, document, _) = await NewDocument(fx.LakeForestId, "clean", storageKey: key);
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("document_missing", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal(0, source.Opens);   // the opaque, database-issued key contract: a key like this is refused before storage sees it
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
        Assert.Equal(["no_source"], await RefusedReasons(document));
    }

    [Theory]
    [InlineData("../../etc/passwd", "etcpasswd")]
    [InlineData(".hidden", "hidden")]
    [InlineData("...", "document")]
    [InlineData("", "document")]
    [InlineData("\"", "document")]
    [InlineData("invoice\u202Efdp.exe", "invoicefdp.exe")]        // right-to-left override would show as invoiceexe.pdf
    [InlineData("a\u2028b\u2029c.pdf", "abc.pdf")]                // line and paragraph separators
    [InlineData("zero\u200Bwidth.pdf", "zerowidth.pdf")]           // format characters (Cf)
    [InlineData("tab\there\r\nx.pdf", "tabherex.pdf")]
    [InlineData("a:b;c<d>e|f?g*h.pdf", "abcdefgh.pdf")]
    public void SafeName_drops_what_could_mislead_or_break_a_header(string original, string expected) =>
        Assert.Equal(expected, StaffDocumentsEndpoints.SafeName(original));

    [Fact]
    public void SafeName_caps_the_length_at_150()
    {
        var name = StaffDocumentsEndpoints.SafeName(new string('x', 300));

        Assert.Equal(150, name.Length);
        Assert.Equal(new string('x', 150), name);
    }

    [Fact]
    public async Task The_detail_gives_the_server_sanitised_download_name_and_a_clean_file_downloads_under_it()
    {
        var (submission, document, key) = await NewDocument(fx.LakeForestId, "clean", filename: "invoice\u202Efdp.exe");
        var source = new FakeSource { Files = { [key] = Content } };
        using var client = ClientWith(source, out var factory);
        await using var _ = factory;
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var detail = JsonDocument.Parse(await (await StaffLogin.GetAsync(client, $"/api/staff/submissions/{submission}", cookie)).Content.ReadAsStringAsync()).RootElement;
        var doc = detail.GetProperty("documents").EnumerateArray().Single();

        Assert.Equal("invoicefdp.exe", doc.GetProperty("download_name").GetString());
        var response = await StaffLogin.GetAsync(client, Url(submission, document), cookie);
        Assert.Equal("invoicefdp.exe", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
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

    private async Task<(Guid Submission, Guid Document, string Key)> NewDocument(Guid tenantId, string scanStatus, string filename = "evidence.pdf", string? storageKey = null)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var submission = await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status)
            select f.tenant_id, f.id, f.version, '{}'::jsonb, 'submitted'
            from form_definition f where f.tenant_id = @tenantId and f.key = 'commercial_registration' and f.is_active
            returning id
            """, new { tenantId });
        var (document, key) = await InsertDocument(db, tenantId, submission, scanStatus, filename, storageKey);
        return (submission, document, key);
    }

    private async Task NewDocumentOn(Guid tenantId, Guid submission, string scanStatus)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await InsertDocument(db, tenantId, submission, scanStatus, $"{scanStatus}.pdf");
    }

    private static async Task<(Guid Id, string Key)> InsertDocument(Npgsql.NpgsqlConnection db, Guid tenantId, Guid submission, string scanStatus, string filename, string? storageKey = null)
    {
        var key = storageKey ?? $"tests/{Guid.NewGuid():N}";
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
            values (@tenantId, @submission, @filename, 'application/pdf', @size, @key, 'sha256:test', @scanStatus)
            returning id
            """, new { tenantId, submission, filename, size = Content.Length, key, scanStatus });
        return (id, key);
    }

    private async Task<List<string>> RefusedReasons(Guid document)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.QueryAsync<string>(
            "select after->>'reason' from audit_event where action = 'submission_document.download_refused' and entity_id = @document order by id",
            new { document })).ToList();
    }

    private async Task<int> DownloadAuditCount(Guid document)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where action = 'submission_document.downloaded' and entity_id = @document", new { document });
    }
}
