// W2.2 round 2, security 3, 5 and 6:
//  - the intent quota, seen from the visitor (a 429 page in plain words, nothing stored, nothing left behind);
//  - the file lifecycle: a reconcile pass removes files nobody refers to any more, and a file is deleted after a failed commit only when the
//    commit DEFINITELY rolled back (the database said no), never when it merely did not answer;
//  - the storage root: its owner is the process's user, and an existing _staging directory is private too.
using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class FileLifecycleRound2Tests(PorticoFixture fx) : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "portico-r2-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_tmp, true); } catch (IOException) { } }

    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();
    private UploadSweep Sweep => fx.Factory.Services.GetRequiredService<UploadSweep>();

    // ---- security 3: the quota, from the visitor's side ----------------------------------------------------------------

    [Fact]
    public async Task A_visitor_over_the_tenant_quota_gets_a_429_page_in_plain_words_and_nothing_is_left_behind()
    {
        // A tenant of its own (R2), at the tenant cap: 2000 outstanding intents.
        var slug = $"quota-{Guid.NewGuid():N}"[..20];
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Quota Town') returning id", new { slug });
            await db.ExecuteAsync(
                "insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'docs', 1, 'Docs', true, @schema::jsonb)",
                new
                {
                    tenant,
                    schema = """{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":2,"max_bytes":1048576}]}]}""",
                });
            await db.ExecuteAsync(
                "insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at) select @tenant, 'q-' || g || '-' || @slug, 'application/pdf', 10, 'src-' || g, now() + interval '24 hours' from generate_series(1, 2000) g",
                new { tenant, slug });
        }
        var client = fx.ClientFor(slug);
        var page = await RenderedForm.GetAsync(client, "/register/docs");
        var before = await CountsAsync(tenant);

        var response = await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = "Quota Visitor" },
            [new UploadPart("f.proof", "a.pdf", AttachmentUnitTests.PdfBytes())]);

        var html = System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Contains("Nothing was saved", html);
        Assert.Contains("try again", html, StringComparison.OrdinalIgnoreCase);
        Assert.Matches("<title>[^<]*Try again later", html);
        Assert.Equal(before, await CountsAsync(tenant));                   // no submission, no document, no intent more
        var dir = Path.Combine(Store.Root, tenant.ToString("D"));
        Assert.False(Directory.Exists(dir) && Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length > 0, "no file was left behind");
    }

    private async Task<(long Submissions, long Documents, long Intents)> CountsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.QuerySingleAsync<(long, long, long)>(
            "select (select count(*) from submission where tenant_id = @tenant), (select count(*) from submission_document where tenant_id = @tenant), (select count(*) from upload_intent where tenant_id = @tenant)",
            new { tenant });
    }

    // ---- security 5: only a definite rollback deletes the tracked files ----------------------------------------------------------------

    [Fact]
    public void Only_an_answer_from_the_database_is_a_definite_rollback()
    {
        Assert.True(AttachmentService.IsDefiniteRollback(new PostgresException("boom", "ERROR", "ERROR", "40001")));
        Assert.True(AttachmentService.IsDefiniteRollback(new InvalidOperationException("wrapped", new PostgresException("boom", "ERROR", "ERROR", "23505"))));
        Assert.True(AttachmentService.IsDefiniteRollback(new AggregateException(new PostgresException("boom", "ERROR", "ERROR", "XX000"))));

        // The connection broke, the call timed out, the request was cancelled: the commit may or may not have happened.
        Assert.False(AttachmentService.IsDefiniteRollback(new NpgsqlException("connection lost", new IOException("reset"))));
        Assert.False(AttachmentService.IsDefiniteRollback(new IOException("reset")));
        Assert.False(AttachmentService.IsDefiniteRollback(new TimeoutException()));
        Assert.False(AttachmentService.IsDefiniteRollback(new OperationCanceledException()));
        Assert.False(AttachmentService.IsDefiniteRollback(new Exception("unknown")));
    }

    [Fact]
    public async Task A_commit_the_database_refuses_leaves_no_file_behind()
    {
        // A deferred constraint trigger that fails AT COMMIT for one marked name only: the one case where the rows never landed and the files must go.
        await PublicForms.EnsureSeededAsync(fx);
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        await using (var admin = await fx.OpenPrivilegedAsync())
            await admin.ExecuteAsync("""
                create or replace function zz_refuse_at_commit() returns trigger language plpgsql as $f$
                begin if new.data->>'legal_name' like 'CommitRefused %' then raise exception 'refused at commit'; end if; return null; end $f$;
                drop trigger if exists zz_refuse_at_commit_trg on submission;
                create constraint trigger zz_refuse_at_commit_trg after insert on submission deferrable initially deferred for each row execute function zz_refuse_at_commit();
                """);
        try
        {
            var client = fx.ClientFor(PublicForms.Slug);
            var page = await RenderedForm.GetAsync(client, "/register/commercial_registration");
            var dir = Path.Combine(Store.Root, tenant.ToString("D"));
            int Files() => Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length : 0;
            var before = Files();

            // The request FAILS (a 500, or the in-memory test server tearing the response down while it is being read: either is a failure, and
            // which one is a race in the test host, not something this test is about). What it is about is what is left on disk.
            HttpStatusCode? status = null;
            try
            {
                var response = await page.PostMultipartAsync(client, "/register/commercial_registration", PublicForms.ValidCommercial($"CommitRefused {Guid.NewGuid():N}"),
                    [new UploadPart("f.documents", "a.pdf", AttachmentUnitTests.PdfBytes())]);
                status = response.StatusCode;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }

            Assert.True(status is null or HttpStatusCode.InternalServerError, $"the request must fail, not succeed: {status}");
            for (var i = 0; i < 40 && Files() != before; i++) await Task.Delay(50);       // the cleanup runs as the request unwinds
            Assert.Equal(before, Files());
        }
        finally
        {
            await using var admin = await fx.OpenPrivilegedAsync();
            await admin.ExecuteAsync("drop trigger if exists zz_refuse_at_commit_trg on submission; drop function if exists zz_refuse_at_commit();");
        }
    }

    // ---- security 5: the reconcile pass ----------------------------------------------------------------

    private async Task<Guid> PrivateTenantAsync()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Reconcile Town') returning id", new { slug = $"rec-{Guid.NewGuid():N}"[..16] });
    }

    private string PlaceFile(Guid tenant, string key, TimeSpan age)
    {
        var path = Store.PathFor(tenant, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, AttachmentUnitTests.PdfBytes());
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private static string NewKey() => $"{Guid.NewGuid()}/{Guid.NewGuid()}";

    [Fact]
    public async Task A_file_older_than_48_hours_that_no_intent_and_no_document_names_is_removed_and_nothing_else_is()
    {
        var tenant = await PrivateTenantAsync();
        string orphanKey = NewKey(), youngKey = NewKey(), withIntentKey = NewKey(), withDocumentKey = NewKey();
        var orphan = PlaceFile(tenant, orphanKey, TimeSpan.FromHours(49));
        var young = PlaceFile(tenant, youngKey, TimeSpan.FromHours(47));              // no row either, but not old enough to be sure
        var withIntent = PlaceFile(tenant, withIntentKey, TimeSpan.FromHours(60));
        var withDocument = PlaceFile(tenant, withDocumentKey, TimeSpan.FromHours(60));
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync(
                "insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, expires_at) values (@tenant, @withIntentKey, 'application/pdf', 10, now() + interval '3 hours')",
                new { tenant, withIntentKey });
            var business = await db.ExecuteScalarAsync<Guid>("insert into business (tenant_id, legal_name) values (@tenant, 'Docs Owner') returning id", new { tenant });
            var form = await db.ExecuteScalarAsync<Guid>("insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'f', 1, 'F', true, '{\"sections\":[]}'::jsonb) returning id", new { tenant });
            var submission = await db.ExecuteScalarAsync<Guid>(
                "insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, idempotency_key) values (@tenant, @business, @form, 1, '{}'::jsonb, 'submitted', @key) returning id",
                new { tenant, business, form, key = $"rec-key-{Guid.NewGuid():N}" });
            await db.ExecuteAsync(
                "insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum) values (@tenant, @submission, 'd.pdf', 'application/pdf', 10, @withDocumentKey, @sum)",
                new { tenant, submission, withDocumentKey, sum = new string('a', 64) });
        }

        var result = await Sweep.RunOnceAsync(default);

        Assert.False(File.Exists(orphan), "an old file nothing refers to is removed");
        Assert.True(File.Exists(young), "a file under 48 hours old is kept even with no row");
        Assert.True(File.Exists(withIntent), "a file an intent row names is kept, however old");
        Assert.True(File.Exists(withDocument), "a file a document row names is kept, however old");
        Assert.True(result.OrphanFilesDeleted >= 1);
        Assert.Equal(0, (await Sweep.RunOnceAsync(default)).OrphanFilesDeleted);        // a second run finds nothing more
        Assert.True(File.Exists(withIntent) && File.Exists(withDocument) && File.Exists(young));
    }

    [Fact]
    public async Task The_reconcile_pass_never_looks_outside_a_tenants_own_directory_and_skips_names_the_store_did_not_issue()
    {
        var tenant = await PrivateTenantAsync();
        var dir = Path.Combine(Store.Root, tenant.ToString("D"));
        Directory.CreateDirectory(Path.Combine(dir, "not-a-uuid"));
        var stray = Path.Combine(dir, "not-a-uuid", "stray.txt");
        File.WriteAllText(stray, "not ours");
        File.SetLastWriteTimeUtc(stray, DateTime.UtcNow - TimeSpan.FromDays(10));

        try
        {
            await Sweep.RunOnceAsync(default);

            Assert.True(File.Exists(stray), "only files named like keys this system issues are candidates");
        }
        finally
        {
            // The storage root is shared by every test in the collection, and one of them asserts that every file under it is random-named.
            Directory.Delete(Path.Combine(dir, "not-a-uuid"), recursive: true);
        }
    }

    // ---- security 6: the storage root ----------------------------------------------------------------

    private string NewRoot(string name) => Path.Combine(_tmp, name);

    [Fact]
    public void A_root_owned_by_another_user_stops_startup()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot("owned");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var ex = Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore(root, Path.Combine(_tmp, "app"), ownerOf: _ => 4242u, effectiveUser: () => 1000u));

        Assert.Contains("owned by", ex.Message);
        Assert.Contains("4242", ex.Message);
    }

    [Fact]
    public void A_root_owned_by_the_process_user_starts()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot("mine");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var store = new LocalDiskAttachmentStore(root, Path.Combine(_tmp, "app"), ownerOf: _ => 1000u, effectiveUser: () => 1000u);

        Assert.Equal(Path.GetFullPath(root), store.Root);
    }

    [Fact]
    public void The_real_owner_check_accepts_a_directory_this_process_created()
    {
        if (OperatingSystem.IsWindows()) return;
        _ = new LocalDiskAttachmentStore(NewRoot("real"), Path.Combine(_tmp, "app"));          // default probes: it created the root, so it owns it
    }

    [Fact]
    public void An_existing_staging_directory_that_is_not_private_stops_startup()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = NewRoot("staged");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var staging = Path.Combine(root, "_staging");
        Directory.CreateDirectory(staging);
        File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

        var ex = Assert.Throws<InvalidOperationException>(() => new LocalDiskAttachmentStore(root, Path.Combine(_tmp, "app")));

        Assert.Contains("_staging", ex.Message);
        Assert.Contains("0700", ex.Message);
    }
}
