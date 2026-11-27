// W2.2 round 4, security 2 and 3, through the REAL page flow (no seeded rows standing in for traffic):
//   * the quota counts what real submissions leave behind, so the 51st upload of one source inside the hour is a 429 page;
//   * a request that cannot get its tenant's lock answers "try again later" within about three seconds (never a 500, never a hang),
//     every file is on disk BEFORE the first intent is asked for (so the lock is not held while a body is still being received), and a staff
//     request is not held up by any of it.
using System.Diagnostics;
using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round4QuotaTests(PorticoFixture fx)
{
    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();

    private static string FormSchema(int maxFiles) =>
        $$"""{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":{{maxFiles}},"max_bytes":1048576}]}]}""";

    /// <summary>A tenant of its own with a one-field form that takes files (R2: no test depends on what another left in a shared tenant).</summary>
    private async Task<(Guid Tenant, string Slug)> NewTenantAsync(int maxFiles = 5)
    {
        var slug = $"r4q-{Guid.NewGuid():N}"[..18];
        await using var db = await fx.OpenPrivilegedAsync();
        var tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Round Four Town') returning id", new { slug });
        await db.ExecuteAsync("insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'docs', 1, 'Docs', true, @schema::jsonb)",
            new { tenant, schema = FormSchema(maxFiles) });
        return (tenant, slug);
    }

    private HttpClient ClientFrom(string slug, string ip)
    {
        var client = fx.ClientFor(slug);
        client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", ip);          // the in-memory server has no client address: the test chooses the source
        return client;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, int files, string? name = null)
    {
        var page = await RenderedForm.GetAsync(client, "/register/docs");
        var parts = Enumerable.Range(0, files).Select(i => new UploadPart("f.proof", $"doc{i}.pdf", AttachmentUnitTests.PdfBytes())).ToList();
        return await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = name ?? $"Visitor {Guid.NewGuid():N}" }, parts);
    }

    private async Task<(long Submissions, long Documents, long Intents)> CountsAsync(Guid tenant)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.QuerySingleAsync<(long, long, long)>(
            "select (select count(*) from submission where tenant_id = @tenant), (select count(*) from submission_document where tenant_id = @tenant), (select count(*) from upload_intent where tenant_id = @tenant)",
            new { tenant });
    }

    // ---- security 3: the quota counts real traffic ----------------------------------------------------------------

    [Fact]
    public async Task The_51st_submission_of_one_source_inside_the_hour_is_a_429_page_and_another_source_is_not_affected()
    {
        var (tenant, slug) = await NewTenantAsync(maxFiles: 1);
        var source = ClientFrom(slug, "203.0.113.50");
        for (var i = 1; i <= 50; i++)
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(source, 1)).StatusCode);
        Assert.Equal((50, 50, 50), await CountsAsync(tenant));                 // 50 real submissions; every intent consumed in the transaction that issued it

        var over = await PostAsync(source, 1);
        var html = WebUtility.HtmlDecode(await over.Content.ReadAsStringAsync());
        var other = await PostAsync(ClientFrom(slug, "203.0.113.51"), 1);

        Assert.Equal((HttpStatusCode)429, over.StatusCode);
        Assert.Contains("Nothing was saved", html);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal((51, 51, 51), await CountsAsync(tenant));                 // the refused one left nothing: 50 + the other source's one
    }

    // ---- security 2: the lock convoy ----------------------------------------------------------------

    /// <summary>Holds the tenant's quota lock in an open transaction, the way a slow request holding it would.</summary>
    private async Task<IAsyncDisposable> HoldTenantLockAsync(Guid tenant)
    {
        var conn = await fx.OpenPrivilegedAsync();
        var tx = await conn.BeginTransactionAsync();
        await conn.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended('portico.upload_quota:' || @t, 0))", new { t = tenant.ToString() }, tx);
        return new LockHolder(conn, tx);
    }

    /// <summary>Waits until at least this many sessions are blocked on an advisory lock (the requests are waiting for the tenant's quota lock): a CONDITION, not a sleep.</summary>
    private async Task WaitForLockWaitersAsync(int waiters, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        await using var db = await fx.OpenPrivilegedAsync();
        while (DateTime.UtcNow < until)
        {
            if (await db.ExecuteScalarAsync<long>("select count(*) from pg_locks where locktype = 'advisory' and not granted") >= waiters) return;
            await Task.Delay(20);
        }
        Assert.Fail($"fewer than {waiters} requests were waiting for the tenant lock after {seconds} s");
    }

    private sealed class LockHolder(NpgsqlConnection conn, NpgsqlTransaction tx) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { await tx.RollbackAsync(); await conn.DisposeAsync(); }
    }

    [Fact]
    public async Task Posts_that_cannot_get_the_tenant_lock_answer_429_within_seconds_and_a_staff_request_still_completes()
    {
        var (tenant, slug) = await NewTenantAsync();
        var before = await CountsAsync(tenant);
        var visitors = Enumerable.Range(0, 6).Select(i => ClientFrom(slug, $"198.51.100.{10 + i}")).ToList();

        HttpResponseMessage[] responses;
        TimeSpan elapsed, staffElapsed;
        HttpStatusCode staffStatus;
        await using (await HoldTenantLockAsync(tenant))
        {
            var clock = Stopwatch.StartNew();
            var posts = visitors.Select(v => Task.Run(() => PostAsync(v, 5))).ToList();

            // While every one of them is waiting for the lock (observed in pg_locks, not assumed after a sleep), a staff member asks for something else.
            await WaitForLockWaitersAsync(visitors.Count);
            var staff = fx.ClientFor("lakeforest");
            var cookie = await StaffLogin.SignInAsync(staff, fx.LakeViewer);
            var staffClock = Stopwatch.StartNew();
            var staffResponse = await StaffLogin.GetAsync(staff, "/api/staff/businesses", cookie);
            staffElapsed = staffClock.Elapsed;
            staffStatus = staffResponse.StatusCode;

            responses = await Task.WhenAll(posts);
            elapsed = clock.Elapsed;
        }

        Assert.All(responses, r => Assert.Equal((HttpStatusCode)429, r.StatusCode));        // never a 500, never a hang
        Assert.InRange(elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(15));        // they waited for the lock, but for three seconds, not for ever
        Assert.Equal(HttpStatusCode.OK, staffStatus);
        Assert.True(staffElapsed < TimeSpan.FromSeconds(2), $"the staff request took {staffElapsed.TotalSeconds:N1} s while visitors waited");
        Assert.Equal(before, await CountsAsync(tenant));                                     // nothing was saved, nothing left behind

        var after = await PostAsync(visitors[0], 5);                                         // the lock is free again: the same visitor gets in
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task Every_file_of_a_request_is_on_disk_before_its_first_intent_is_asked_for()
    {
        // The lock is taken by the FIRST intent and held to the commit. If files were staged one at a time between intents, a request would hold the
        // lock while it was still receiving its later files. Held by an outsider, the lock makes the first intent wait: at that moment all five must already be staged.
        var (tenant, slug) = await NewTenantAsync();
        var client = ClientFrom(slug, "198.51.100.99");
        var stagingDir = Path.Combine(Store.Root, "_staging");
        var already = Directory.GetFiles(stagingDir).ToHashSet();

        int stagedWhileWaiting;
        await using (await HoldTenantLockAsync(tenant))
        {
            var post = Task.Run(() => PostAsync(client, 5));
            await WaitForLockWaitersAsync(1);                                                // it is waiting for the lock: its first intent has been asked for
            stagedWhileWaiting = Directory.GetFiles(stagingDir).Count(f => !already.Contains(f));
            Assert.Equal((HttpStatusCode)429, (await post).StatusCode);
        }

        Assert.Equal(5, stagedWhileWaiting);
        Assert.Empty(Directory.GetFiles(stagingDir).Where(f => !already.Contains(f)));       // and the refused request cleaned up all five
    }

    [Fact]
    public void A_lock_timeout_is_the_visitors_try_again_later_and_nothing_else_is()
    {
        Assert.True(AttachmentService.IsLockTimeout(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", "55P03")));
        Assert.False(AttachmentService.IsLockTimeout(new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01")));
        Assert.False(AttachmentService.IsLockTimeout(new InvalidOperationException("55P03")));
    }
}
