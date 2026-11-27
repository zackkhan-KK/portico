// W2.2 + 011 round 3: database 2 / security 1 (the quota race), QA F1 and F9 (what a refused or LOST commit does to files), database 5 (the quota
// SQLSTATE is matched with its message), database 9 (a failing scan is audited once, then given up on), accessibility 1, 4 and 5.
using System.Net;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round3QaTests(PorticoFixture fx)
{
    // ---- the quota race ----------------------------------------------------------------

    private async Task<Guid> TenantWithIntentsAsync(int count, string? ip = null)
    {
        Guid tenant;
        await using var db = await fx.OpenPrivilegedAsync();
        tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Race Town') returning id", new { slug = $"race-{Guid.NewGuid():N}"[..18] });
        await db.ExecuteAsync(
            "insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, expires_at) select @tenant, 'r-' || g || '-' || @tenant::text, 'application/pdf', 10, case when @ip is null then 'src-' || g else @ip end, now() + interval '24 hours' from generate_series(1, @count) g",
            new { tenant, count, ip });
        return tenant;
    }

    /// <summary>One request's worth of work: its own connection and transaction as the application role, tenant established, one intent issued.</summary>
    private async Task<string> IssueOneAsync(Guid tenant, string? ip)
    {
        await using var conn = new NpgsqlConnection(fx.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select set_config('app.tenant_id', @t, true), set_config('app.actor_type', '', true)", new { t = tenant.ToString() }, tx);
        try
        {
            await conn.ExecuteScalarAsync<string>("select storage_key from issue_upload_intent(@tenant, 'application/pdf', 10, @ip)", new { tenant, ip }, tx);
            await tx.CommitAsync();
            return "ok";
        }
        catch (PostgresException e) { return e.SqlState + ":" + e.MessageText; }
    }

    [Fact]
    public async Task Eight_requests_racing_for_the_last_tenant_slot_get_exactly_one_between_them()
    {
        var tenant = await TenantWithIntentsAsync(1999);
        using var go = new ManualResetEventSlim();

        var racers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => { go.Wait(); return await IssueOneAsync(tenant, null); })).ToList();
        go.Set();
        var results = await Task.WhenAll(racers);

        Assert.Equal(1, results.Count(r => r == "ok"));
        Assert.Equal(7, results.Count(r => r == "54000:upload_quota_exceeded"));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(2000, await db.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant", new { tenant }));
    }

    [Fact]
    public async Task Eight_requests_racing_for_the_last_slot_of_one_source_get_exactly_one_between_them()
    {
        var tenant = await TenantWithIntentsAsync(49, ip: "one-source");
        using var go = new ManualResetEventSlim();

        var racers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => { go.Wait(); return await IssueOneAsync(tenant, "one-source"); })).ToList();
        go.Set();
        var results = await Task.WhenAll(racers);

        Assert.Equal(1, results.Count(r => r == "ok"));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(50, await db.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant and ip_hash = 'one-source'", new { tenant }));
    }

    // ---- the quota SQLSTATE is matched with its message ----------------------------------------------------------------

    [Fact]
    public void Only_54000_with_the_quota_message_is_the_quota()
    {
        Assert.True(AttachmentService.IsUploadQuota(new PostgresException("upload_quota_exceeded", "ERROR", "ERROR", "54000", "upload_quota_exceeded")));
        Assert.False(AttachmentService.IsUploadQuota(new PostgresException("statement too complex", "ERROR", "ERROR", "54001", "statement too complex")));
        Assert.False(AttachmentService.IsUploadQuota(new PostgresException("program limit exceeded: something else", "ERROR", "ERROR", "54000", "program limit exceeded: something else")));
        Assert.False(AttachmentService.IsUploadQuota(new PostgresException("upload_quota_exceeded", "ERROR", "ERROR", "53400", "upload_quota_exceeded")));
        Assert.False(AttachmentService.IsUploadQuota(new InvalidOperationException("upload_quota_exceeded")));
    }

    // ---- QA F1 and F9: files, a refused commit, and a lost one ----------------------------------------------------------------

    /// <summary>The real store, and a record of what the application asked of it.</summary>
    private sealed class RecordingStore(IAttachmentStore inner) : IAttachmentStore
    {
        public List<string> Committed { get; } = [];
        public List<string> Deleted { get; } = [];
        public string Root => inner.Root;
        public Task<StagedFile> StageAsync(Stream content, CancellationToken ct) => inner.StageAsync(content, ct);
        public async Task CommitAsync(StagedFile staged, Guid tenantId, string storageKey, CancellationToken ct) { await inner.CommitAsync(staged, tenantId, storageKey, ct); lock (Committed) Committed.Add(storageKey); }
        public Task DiscardAsync(StagedFile staged) => inner.DiscardAsync(staged);
        public async Task DeleteAsync(Guid tenantId, string storageKey) { lock (Deleted) Deleted.Add(storageKey); await inner.DeleteAsync(tenantId, storageKey); }
        public Task<int> SweepStagingAsync(TimeSpan olderThan) => inner.SweepStagingAsync(olderThan);
        public string PathFor(Guid tenantId, string storageKey) => inner.PathFor(tenantId, storageKey);
        public IEnumerable<StoredFileInfo> EnumerateTenantFiles(Guid tenantId) => inner.EnumerateTenantFiles(tenantId);
    }

    private async Task<(HttpClient Client, RecordingStore Store, Guid Tenant)> RecordingClientAsync()
    {
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        var store = new RecordingStore(fx.Factory.Services.GetRequiredService<IAttachmentStore>());
        var factory = fx.Factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IAttachmentStore>();
            s.AddSingleton<IAttachmentStore>(store);
        }));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"https://{PublicForms.Slug}.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
        return (client, store, tenant);
    }

    private async Task InstallCommitTriggerAsync(string function, string body)
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync($$"""
            create or replace function {{function}}() returns trigger language plpgsql as $f$
            begin {{body}} return null; end $f$;
            drop trigger if exists {{function}}_trg on submission;
            create constraint trigger {{function}}_trg after insert on submission deferrable initially deferred for each row execute function {{function}}();
            """);
    }

    private async Task RemoveCommitTriggerAsync(string function)
    {
        await using var admin = await fx.OpenPrivilegedAsync();
        await admin.ExecuteAsync($"drop trigger if exists {function}_trg on submission; drop function if exists {function}();");
    }

    private static async Task<HttpStatusCode?> PostAsync(HttpClient client, string legalName)
    {
        var page = await RenderedForm.GetAsync(client, "/register/commercial_registration");
        try
        {
            var response = await page.PostMultipartAsync(client, "/register/commercial_registration", PublicForms.ValidCommercial(legalName), [new UploadPart("f.documents", "a.pdf", AttachmentUnitTests.PdfBytes())]);
            return response.StatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { return null; }
    }

    [Fact]
    public async Task A_commit_the_database_refuses_removes_the_file_that_was_written_and_a_control_post_keeps_its_file()
    {
        var (client, store, tenant) = await RecordingClientAsync();
        await InstallCommitTriggerAsync("zz_refuse_at_commit", "if new.data->>'legal_name' like 'CommitRefused %' then raise exception 'refused at commit'; end if;");
        try
        {
            // CONTROL: the same post with a name the trigger ignores succeeds, writes one file and deletes nothing. So the next case fails BECAUSE of the trigger.
            var control = await PostAsync(client, $"CommitFine {Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.OK, control);
            Assert.Single(store.Committed);
            Assert.Empty(store.Deleted);

            var refusedName = $"CommitRefused {Guid.NewGuid():N}";
            var refused = await PostAsync(client, refusedName);

            Assert.True(refused is null or HttpStatusCode.InternalServerError, $"the request must fail: {refused}");
            Assert.Equal(2, store.Committed.Count);                                     // the file WAS written before the commit refused it ...
            var written = store.Committed[1];
            // ... and removed again: the condition is awaited, not a fixed number of milliseconds
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (File.Exists(store.PathFor(tenant, written)) && DateTime.UtcNow < deadline) await Task.Delay(25);
            Assert.False(File.Exists(store.PathFor(tenant, written)), "the file of the refused commit is still on disk");
            Assert.Contains(written, store.Deleted);
            Assert.True(File.Exists(store.PathFor(tenant, store.Committed[0])), "the control post's file must still be there: only the refused one is removed");
            Assert.DoesNotContain(store.Committed[0], store.Deleted);                   // and only that one
            await using var admin = await fx.OpenPrivilegedAsync();
            Assert.Equal(0, await admin.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @n", new { n = refusedName }));   // nothing was committed
        }
        finally { await RemoveCommitTriggerAsync("zz_refuse_at_commit"); }
    }

    [Fact]
    public async Task A_commit_whose_outcome_is_not_known_keeps_the_files()
    {
        // The connection is killed AT commit: the application cannot know whether the rows landed. Removing the files could orphan real documents,
        // so they stay; the reconcile pass (which asks the database) decides later.
        var (client, store, tenant) = await RecordingClientAsync();
        await InstallCommitTriggerAsync("zz_lose_at_commit", "if new.data->>'legal_name' like 'CommitLost %' then perform pg_terminate_backend(pg_backend_pid()); end if;");
        try
        {
            var lostName = $"CommitLost {Guid.NewGuid():N}";
            var lost = await PostAsync(client, lostName);

            Assert.True(lost is null or HttpStatusCode.InternalServerError, $"the request must fail: {lost}");
            Assert.Single(store.Committed);
            // No fixed wait for "any cleanup to have run": a LATER request through the same host is the barrier. By the time it has been answered, everything the
            // lost request could have scheduled has had its turn, and a cleanup that was going to run would have run.
            Assert.Equal(HttpStatusCode.OK, await PostAsync(client, $"CommitFine {Guid.NewGuid():N}"));
            Assert.Empty(store.Deleted);
            Assert.True(File.Exists(store.PathFor(tenant, store.Committed[0])), "the file of a commit whose outcome is unknown must stay on disk");
            await using var admin = await fx.OpenPrivilegedAsync();
            Assert.Equal(0, await admin.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @n", new { n = lostName }));      // the rows are absent
        }
        finally { await RemoveCommitTriggerAsync("zz_lose_at_commit"); }
    }
}
