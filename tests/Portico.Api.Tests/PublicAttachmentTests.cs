// W2.2: a public registration WITH attachments, through HTTP and Postgres. Needs Docker (Testcontainers),
// so every test here is "pending Docker" until it is up.
//
// What the existing database functions allow today (migrations 003 and 004, read for this slice):
//  - the anonymous role cannot insert into submission_document or upload_intent; both are staff or
//    business only under RLS. Its only write paths are issue_upload_intent and public_submit.
//  - public_submit stores the intent's declared type as content_type, the intent's max_bytes as
//    byte_size, the storage key as filename, and '' as checksum. So the app passes the SNIFFED type and
//    the ACTUAL size to issue_upload_intent, and the original file name and the checksum are not kept
//    (contract request in the W2.2 report).
using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicAttachmentTests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";
    private const string Field = "f.documents";

    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();

    private async Task<(HttpClient Client, Guid Tenant)> ClientAsync()
    {
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        return (fx.ClientFor(PublicForms.Slug), tenant);
    }

    private static UploadPart Pdf(string name = "lease.pdf", byte[]? bytes = null) => new(Field, name, bytes ?? AttachmentUnitTests.PdfBytes());

    private IReadOnlyList<string> FilesFor(Guid tenant)
    {
        var dir = Path.Combine(Store.Root, tenant.ToString("D"));
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : [];
    }

    // The staging area is shared by every test in the collection: what a test asserts is that IT left nothing there (compared with
    // what was there when it began), never that the area is empty.
    private readonly HashSet<string> _stagedAtStart = Directory.GetFiles(Path.Combine(fx.Factory.Services.GetRequiredService<IAttachmentStore>().Root, "_staging")).ToHashSet();

    private void AssertNoNewStaged() => Assert.Empty(Staged().Where(f => !_stagedAtStart.Contains(f)));

    private IReadOnlyList<string> Staged() =>
        Directory.GetFiles(Path.Combine(Store.Root, "_staging"));

    private async Task<long> DocumentsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission_document where tenant_id = @tenant", new { tenant });
    }

    private async Task<long> SubmissionsNamedAsync(string legalName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @legalName", new { legalName });
    }

    private async Task<string> PublishAsync(Guid tenant, string schemaJson)
    {
        var key = $"att_{Guid.NewGuid():N}"[..20];
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync(
            "insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, @key, 1, 'Attachment Form', true, @schema::jsonb)",
            new { tenant, key, schema = schemaJson });
        return key;
    }

    private static string FormWithRequiredProof(int maxFiles = 2) => $$"""
        {"sections":[{"title":"You","fields":[
          {"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},
          {"key":"proof","label":"Proof of address","type":"file_multi","required":true,"accept":["application/pdf"],"max_files":{{maxFiles}},"max_bytes":1048576}]}]}
        """;

    // ---- the form ----------------------------------------------------------------

    [Fact]
    public async Task The_file_input_is_labelled_described_multiple_and_the_form_is_multipart()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, Commercial);

        Assert.Matches("<form[^>]*enctype=\"multipart/form-data\"", page.Html);
        var input = Regex.Match(page.Html, "<input[^>]*type=\"file\"[^>]*>").Value;
        Assert.Contains("id=\"field-documents\"", input);
        Assert.Contains("name=\"f.documents\"", input);
        Assert.Contains("multiple", input);
        Assert.Matches("accept=\"[^\"]*application/pdf", input);
        Assert.Contains("aria-describedby=\"field-documents-hint\"", input);
        Assert.Matches("<label[^>]*for=\"field-documents\"[^>]*>\\s*Attach any supporting documents\\s*</label>", page.Html);
        var hint = Regex.Match(page.Html, "<p[^>]*id=\"field-documents-hint\"[^>]*>(.*?)</p>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("PDF", hint);
        Assert.Contains("5 files", hint);
        Assert.Contains("10 MB", hint);
        Assert.Contains("Optional", hint);
    }

    [Fact]
    public async Task A_form_with_no_file_field_stays_urlencoded()
    {
        var (client, _) = await ClientAsync();

        var page = await RenderedForm.GetAsync(client, "/register/home_occupancy");

        Assert.DoesNotContain("multipart/form-data", page.Html);
        Assert.DoesNotContain("type=\"file\"", page.Html);
    }

    // ---- a valid registration with attachments ----------------------------------------------------------------

    [Fact]
    public async Task Two_pdfs_and_a_png_are_stored_and_recorded_as_pending_with_their_real_type_and_size()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"With Files LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var before = FilesFor(tenant).Count;
        var png = AttachmentUnitTests.PngBytes();

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name),
            [Pdf("lease.pdf"), Pdf("insurance.pdf"), new UploadPart(Field, "front.png", png, "image/png")]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        var docs = (await db.QueryAsync<(string Filename, string ContentType, long ByteSize, string StorageKey, string ScanStatus)>(
            """
            select d.filename, d.content_type, d.byte_size, d.storage_key, d.scan_status
            from submission_document d join submission s on s.id = d.submission_id
            where s.idempotency_key = @key order by d.byte_size, d.content_type
            """, new { key = page.IdempotencyKey })).ToList();
        Assert.Equal(3, docs.Count);
        Assert.All(docs, d => Assert.Equal("pending", d.ScanStatus));       // nothing marks a file clean
        Assert.Equal(2, docs.Count(d => d.ContentType == "application/pdf"));
        Assert.Equal(1, docs.Count(d => d.ContentType == "image/png"));
        Assert.Equal(png.Length, docs.Single(d => d.ContentType == "image/png").ByteSize);   // the actual size, not the limit
        Assert.Equal(before + 3, FilesFor(tenant).Count);
        foreach (var d in docs)
        {
            var path = Store.PathFor(tenant, d.StorageKey);
            Assert.True(File.Exists(path));
            Assert.Equal(d.ByteSize, new FileInfo(path).Length);
            Assert.StartsWith(Path.GetFullPath(Store.Root), path);
        }
        AssertNoNewStaged();
    }

    // ---- what a browser really sends ----------------------------------------------------------------

    [Fact]
    public async Task A_form_posted_with_no_file_chosen_succeeds_though_the_browser_sends_an_empty_file_part()
    {
        // Found by a real Chromium run, not by these tests: with nothing chosen the browser still sends
        // `name="f.documents"; filename=""`, and ASP.NET hands that to the handler as an empty form VALUE.
        var (client, tenant) = await ClientAsync();
        var name = $"No Files Chosen LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var docsBefore = await DocumentsAsync(tenant);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name),
            [new UploadPart(Field, "", [], "application/octet-stream")]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await SubmissionsNamedAsync(name));
        Assert.Equal(docsBefore, await DocumentsAsync(tenant));
    }

    [Fact]
    public async Task A_non_empty_text_value_under_a_file_fields_name_is_still_refused()
    {
        var (client, _) = await ClientAsync();
        var name = $"Text In File Field LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostAsync(client, Commercial, PublicForms.ValidCommercial(name),
            raw: new Dictionary<string, string> { ["f.documents"] = "00000000-0000-4000-8000-000000000000/11111111-1111-4111-8111-111111111111" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    // ---- refusals: nothing stored ----------------------------------------------------------------

    private async Task AssertRefusedAsync(HttpResponseMessage response, string name, Guid tenant, long docsBefore, int filesBefore, string expectInSummary)
    {
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var summary = Regex.Match(html, "id=\"error-summary\".*?</div>", RegexOptions.Singleline).Value;
        Assert.Contains("href=\"#field-documents\"", summary);
        Assert.Contains(expectInSummary, summary);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
        Assert.Equal(docsBefore, await DocumentsAsync(tenant));
        Assert.Equal(filesBefore, FilesFor(tenant).Count);
        AssertNoNewStaged();
    }

    [Fact]
    public async Task A_file_over_ten_megabytes_is_refused_and_nothing_is_stored()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Too Large LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (docs, files) = (await DocumentsAsync(tenant), FilesFor(tenant).Count);
        var big = new byte[10 * 1024 * 1024 + 1];
        AttachmentUnitTests.PdfBytes().CopyTo(big, 0);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name), [Pdf("huge.pdf", big)]);

        await AssertRefusedAsync(response, name, tenant, docs, files, "huge.pdf is 10.1 MB. Each file can be up to 10 MB. Choose a smaller file.");
    }

    [Fact]
    public async Task An_executable_renamed_dot_pdf_with_a_pdf_content_type_is_refused()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Renamed Exe LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (docs, files) = (await DocumentsAsync(tenant), FilesFor(tenant).Count);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name),
            [new UploadPart(Field, "invoice.pdf", AttachmentUnitTests.ExeBytes(), "application/pdf")]);

        await AssertRefusedAsync(response, name, tenant, docs, files, "invoice.pdf is not a type we accept");
    }

    [Fact]
    public async Task A_zero_byte_file_is_refused()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Zero Bytes LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (docs, files) = (await DocumentsAsync(tenant), FilesFor(tenant).Count);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name), [Pdf("empty.pdf", [])]);

        await AssertRefusedAsync(response, name, tenant, docs, files, "empty.pdf is empty");
    }

    [Fact]
    public async Task Six_files_in_a_field_that_allows_five_are_refused()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Six Files LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (docs, files) = (await DocumentsAsync(tenant), FilesFor(tenant).Count);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name),
            Enumerable.Range(0, 6).Select(i => Pdf($"f{i}.pdf")));

        await AssertRefusedAsync(response, name, tenant, docs, files, "up to 5 files");
    }

    [Fact]
    public async Task A_valid_file_beside_an_invalid_text_field_stores_nothing_and_says_to_choose_the_file_again()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Half Valid LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (docs, files) = (await DocumentsAsync(tenant), FilesFor(tenant).Count);
        var fields = PublicForms.ValidCommercial(name);
        fields["contact_email"] = "not-an-email";

        var response = await page.PostMultipartAsync(client, Commercial, fields, [Pdf()]);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Choose your files again", html);         // a browser cannot refill a file input
        Assert.Equal(0, await SubmissionsNamedAsync(name));
        Assert.Equal(docs, await DocumentsAsync(tenant));
        Assert.Equal(files, FilesFor(tenant).Count);
        AssertNoNewStaged();
    }

    [Fact]
    public async Task A_required_file_field_with_no_file_is_an_error_linked_from_the_summary()
    {
        var (client, tenant) = await ClientAsync();
        var key = await PublishAsync(tenant, FormWithRequiredProof());
        var path = $"/register/{key}";
        var name = $"No Proof {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, path);

        var response = await page.PostMultipartAsync(client, path, new Dictionary<string, string> { ["legal_name"] = name }, []);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("href=\"#field-proof\"", html);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }

    [Fact]
    public async Task A_file_part_for_a_name_that_is_not_a_file_field_is_an_unknown_field()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Odd Part LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (docs, files) = (await DocumentsAsync(tenant), FilesFor(tenant).Count);

        var viaNoSuchField = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name), [new UploadPart("f.nope", "a.pdf", AttachmentUnitTests.PdfBytes())]);
        var viaTextField = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name), [new UploadPart("f.contact_name", "a.pdf", AttachmentUnitTests.PdfBytes())], idempotencyKey: "another-key-0123456789abcdef");

        Assert.Equal(HttpStatusCode.BadRequest, viaNoSuchField.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, viaTextField.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
        Assert.Equal(docs, await DocumentsAsync(tenant));
        Assert.Equal(files, FilesFor(tenant).Count);
    }

    // ---- path traversal in the file name ----------------------------------------------------------------

    [Theory]
    [InlineData("../../../../evil.pdf")]
    [InlineData("..\\..\\..\\evil.pdf")]
    [InlineData("/etc/cron.d/evil.pdf")]
    public async Task A_traversal_file_name_is_accepted_as_a_name_only_and_never_reaches_a_path(string fileName)
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Traversal LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name), [Pdf(fileName)]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync<(string Filename, string StorageKey)>(
            "select d.filename, d.storage_key from submission_document d join submission s on s.id = d.submission_id where s.idempotency_key = @key",
            new { key = page.IdempotencyKey });
        Assert.DoesNotContain("..", row.Filename);
        Assert.DoesNotContain("/", row.Filename.Replace(row.StorageKey, ""));
        var stored = Store.PathFor(tenant, row.StorageKey);
        Assert.True(File.Exists(stored));
        Assert.DoesNotContain("evil", stored);
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(Store.Root, "..", "evil.pdf"))));
        Assert.DoesNotContain(Directory.GetFiles(Store.Root, "*", SearchOption.AllDirectories), p => p.Contains("evil"));
        // Every file under the root is named by a random id or a database-issued key.
        Assert.All(Directory.GetFiles(Store.Root, "*", SearchOption.AllDirectories),
            p => Assert.Matches("^[0-9a-f-]{32,36}$", Path.GetFileName(p)));
    }

    // ---- a second upload under the same idempotency key ----------------------------------------------------------------

    [Fact]
    public async Task A_second_post_with_the_same_key_and_DIFFERENT_files_is_a_409_and_leaves_nothing_behind()
    {
        // Before migration 011 this returned the first submission's reference to a caller with different files. The files are
        // part of the payload hash now, so it is a conflict, and the request's own files and intents are rolled away.
        var (client, tenant) = await ClientAsync();
        var name = $"Replay Files LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        var first = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("one.pdf")]);
        var docsAfterFirst = await DocumentsAsync(tenant);
        var filesAfterFirst = FilesFor(tenant).Count;
        long intentsBefore;
        await using (var db = await fx.OpenPrivilegedAsync())
            intentsBefore = await db.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant", new { tenant });

        var second = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("two.pdf"), Pdf("three.pdf")]);
        var html = WebUtility.HtmlDecode(await second.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("already sent", html);
        await using var check = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await check.ExecuteScalarAsync<long>("select count(*) from submission where idempotency_key = @key", new { key = page.IdempotencyKey }));
        Assert.Equal(docsAfterFirst, await DocumentsAsync(tenant));
        Assert.Equal(filesAfterFirst, FilesFor(tenant).Count);                       // the files of the refused request are gone
        Assert.Equal(intentsBefore, await check.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant", new { tenant }));   // and so are its intents
        AssertNoNewStaged();
    }

    [Fact]
    public async Task An_IDENTICAL_second_post_with_files_is_a_replay_and_leaves_the_original_files_only()
    {
        // Review item 2: after a replay, the files on disk are the original's and nothing else.
        var (client, tenant) = await ClientAsync();
        var name = $"Identical Files LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial(name);

        var first = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("one.pdf")]);
        var filesAfterFirst = FilesFor(tenant).Count;
        var intentsAfterFirst = await UnconsumedIntentsAsync(tenant);
        var second = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("one.pdf")]);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(filesAfterFirst, FilesFor(tenant).Count);
        Assert.Equal(intentsAfterFirst, await UnconsumedIntentsAsync(tenant));        // the replay's intent was rolled away too
        Assert.Equal(1, await DocumentsForKeyAsync(page.IdempotencyKey!));
        AssertNoNewStaged();
    }

    [Fact]
    public async Task A_refused_request_removes_its_intents_THROUGH_delete_own_unconsumed_upload_keys_not_the_savepoint_fallback()
    {
        // The end state of the function path and of the savepoint fallback is the same (intent rows gone, files gone), so the
        // state alone cannot tell them apart. What only the function path does is DELETE the rows: the fallback rolls the INSERTS
        // back and deletes nothing. A test-only trigger records every delete from upload_intent together with the statement that
        // caused it (current_query() is the application's top-level statement); it is removed at the end and its log emptied.
        await using (var admin = await fx.OpenPrivilegedAsync())
            await admin.ExecuteAsync("""
                create table if not exists zz_intent_delete_log (tenant_id uuid, storage_key text, statement text);
                grant insert on zz_intent_delete_log to portico_definer, portico_app;
                create or replace function zz_log_intent_delete() returns trigger language plpgsql security definer
                  set search_path = pg_catalog, public, pg_temp as $f$
                begin insert into zz_intent_delete_log values (old.tenant_id, old.storage_key, current_query()); return old; end $f$;
                drop trigger if exists zz_intent_delete_trg on upload_intent;
                create trigger zz_intent_delete_trg after delete on upload_intent for each row execute function zz_log_intent_delete();
                """);
        try
        {
            var (client, tenant) = await ClientAsync();
            var page = await RenderedForm.GetAsync(client, Commercial);
            var fields = PublicForms.ValidCommercial($"Through The Function LLC {Guid.NewGuid():N}");
            var first = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("one.pdf")]);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

            await using (var admin = await fx.OpenPrivilegedAsync()) await admin.ExecuteAsync("delete from zz_intent_delete_log");
            var unconsumedBefore = await UnconsumedIntentsAsync(tenant);   // other tests leave intents in this shared tenant: compare, never assume zero
            var second = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("one.pdf")]);   // an identical replay: refused, healthy
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            await using var check = await fx.OpenPrivilegedAsync();
            var deletes = (await check.QueryAsync<string>("select statement from zz_intent_delete_log where tenant_id = @tenant", new { tenant })).ToList();
            Assert.Single(deletes);                                                  // the replay's one intent
            Assert.Contains("delete_own_unconsumed_upload_keys", deletes[0]);        // removed by the request path's OWN function (portico_app cannot run the sweep's), not by a rollback
            Assert.Equal(unconsumedBefore, await UnconsumedIntentsAsync(tenant));
        }
        finally
        {
            await using var admin = await fx.OpenPrivilegedAsync();
            await admin.ExecuteAsync("drop trigger if exists zz_intent_delete_trg on upload_intent; drop function if exists zz_log_intent_delete(); delete from zz_intent_delete_log;");
        }
    }

    private async Task<long> UnconsumedIntentsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant and consumed_at is null", new { tenant });
    }

    private async Task<long> DocumentsForKeyAsync(string key)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>(
            "select count(*) from submission_document d join submission s on s.id = d.submission_id where s.idempotency_key = @key", new { key });
    }

    // ---- tenant isolation of the write paths ----------------------------------------------------------------

    private async Task<NpgsqlConnection> AppAsync()
    {
        var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private static async Task AsAnonymousOf(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant) =>
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true), set_config('app.account_id', '', true)",
            new { t = tenant.ToString() }, tx);

    [Fact]
    public async Task A_storage_key_issued_to_one_tenant_cannot_be_attached_to_a_submission_in_another()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        Guid other;
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("insert into tenant (slug, name) values ('attother', 'Attachment Other') on conflict (slug) do nothing");
            other = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = 'attother'");
        }
        var otherForm = await PublishAsync(other, """{"sections":[{"title":"t","fields":[{"key":"legal_name","label":"Name","type":"text","required":true,"maps_to":"business.legal_name"}]}]}""");

        string keyOfSample;
        await using (var app = await AppAsync())
        {
            await using var tx = await app.BeginTransactionAsync();
            await AsAnonymousOf(app, tx, sample);
            keyOfSample = await app.ExecuteScalarAsync<string>("select storage_key from issue_upload_intent(@t, 'application/pdf', 100, null)", new { t = sample }, tx) ?? "";
            await tx.CommitAsync();
        }

        await using (var app = await AppAsync())
        {
            await using var tx = await app.BeginTransactionAsync();
            await AsAnonymousOf(app, tx, other);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteAsync(
                "select * from public_submit(@t, @form, '{\"legal_name\":\"Smuggled\"}'::jsonb, '{\"legal_name\":\"Smuggled\"}'::jsonb, array[@k]::text[], @idem, null)",
                new { t = other, form = otherForm, k = keyOfSample, idem = Guid.NewGuid().ToString("N") + "abcdef" }, tx));
            Assert.Contains("upload_key_invalid", ex.Message);
        }

        await using var check = await fx.OpenPrivilegedAsync();
        Assert.Null(await check.ExecuteScalarAsync<DateTime?>("select consumed_at from upload_intent where storage_key = @k", new { k = keyOfSample }));
        Assert.Equal(0, await check.ExecuteScalarAsync<long>("select count(*) from submission_document where storage_key = @k", new { k = keyOfSample }));
        Assert.Equal(0, await SubmissionsNamedAsync("Smuggled"));
    }

    [Fact]
    public async Task A_session_in_one_tenant_cannot_ask_for_an_upload_key_in_another()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        await using var app = await AppAsync();
        await using var tx = await app.BeginTransactionAsync();
        await AsAnonymousOf(app, tx, sample);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteScalarAsync<string>(
            "select storage_key from issue_upload_intent(@t, 'application/pdf', 100, null)", new { t = fx.OtherCityId }, tx));

        Assert.Equal("42501", ex.SqlState);
        Assert.Contains("tenant_mismatch", ex.Message);
    }

    [Fact]
    public async Task The_anonymous_role_cannot_insert_documents_or_intents_directly()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        foreach (var sql in new[]
        {
            "insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum) values (@t, gen_random_uuid(), 'x', 'application/pdf', 1, 'k', '')",
            "insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at) values (@t, 'k', 'application/pdf', 1, now() + interval '1 hour')",
        })
        {
            await using var app = await AppAsync();
            await using var tx = await app.BeginTransactionAsync();
            await AsAnonymousOf(app, tx, sample);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => app.ExecuteAsync(sql, new { t = sample }, tx));

            Assert.Equal("42501", ex.SqlState);
        }
    }

    [Fact]
    public async Task Files_are_stored_under_the_tenant_that_received_them()
    {
        var sample = await PublicForms.EnsureSeededAsync(fx);
        var brand = await PublicForms.EnsureBrandTenantAsync(fx);
        var key = await PublishAsync(brand, FormWithRequiredProof());
        var client = fx.ClientFor(PublicForms.BrandSlug);
        var page = await RenderedForm.GetAsync(client, $"/register/{key}");
        var (sampleBefore, brandBefore) = (FilesFor(sample).Count, FilesFor(brand).Count);

        var response = await page.PostMultipartAsync(client, $"/register/{key}",
            new Dictionary<string, string> { ["legal_name"] = $"Brand Files {Guid.NewGuid():N}" }, [new UploadPart("f.proof", "p.pdf", AttachmentUnitTests.PdfBytes())]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(brandBefore + 1, FilesFor(brand).Count);
        Assert.Equal(sampleBefore, FilesFor(sample).Count);
    }

    // ---- the JSON endpoint cannot carry files ----------------------------------------------------------------

    [Fact]
    public async Task The_JSON_endpoint_refuses_a_form_whose_required_attachment_it_cannot_receive()
    {
        var (client, tenant) = await ClientAsync();
        var key = await PublishAsync(tenant, FormWithRequiredProof());
        var name = $"Json No Proof {Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync("/api/public/submissions", new { form = key, version = 1, data = new { legal_name = name } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("proof", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await SubmissionsNamedAsync(name));
    }
}
