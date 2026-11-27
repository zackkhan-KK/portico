// PILOT-READINESS gap 22 (W2.4 database review): an upload in flight must not pin a database connection of the application's pool while it is still arriving or being written.
// The pool of the application login is small (a test makes it 4 and the wait for a connection 3 seconds), twelve visitors upload at once, and the claims are measured on the
// DATABASE (pg_stat_activity: connections of that login that are in a transaction or running something, after the pool's idle connections are cleared), not inferred from the code:
//   * while twelve bodies are half sent, the server holds ZERO connections of that login (antiforgery reads the whole body before the page, and the page's connection, opens);
//   * while twelve requests are inside the staging of their files (a gate in the store), it holds zero too: the connection is taken for the intents, the rename, the
//     submission and the commit, not for the time spent writing the files;
//   * in both, a staff request (which needs a connection of that same pool) completes at once;
//   * and a request whose files cannot be written (a full disk) hands its connection back like any other.
using System.Net;
using Dapper;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

/// <summary>Delays the staging of every file until the gate opens, counts how many requests are inside it, and can be told to fail (a full disk).</summary>
public sealed class SlowUploadGatedStore(IAttachmentStore inner, TaskCompletionSource gate) : IAttachmentStore
{
    public int Staging;
    public int Calls;
    public volatile bool Fail;
    public int FailOnCall = 1;                      // while Fail is set, the call with this number (and every later one) throws
    public Func<Task>? DuringStaging;               // runs while the request holds NO connection (the test uses it to take the pool's only one)
    public string Root => inner.Root;

    public async Task<StagedFile> StageAsync(Stream content, CancellationToken ct)
    {
        Interlocked.Increment(ref Staging);
        if (Fail && Interlocked.Increment(ref Calls) >= FailOnCall) throw new IOException("the disk is full");
        if (DuringStaging is not null) await DuringStaging();
        await gate.Task.WaitAsync(ct);
        return await inner.StageAsync(content, ct);
    }

    public Task CommitAsync(StagedFile staged, Guid tenantId, string storageKey, CancellationToken ct) => inner.CommitAsync(staged, tenantId, storageKey, ct);
    public Task DiscardAsync(StagedFile staged) => inner.DiscardAsync(staged);
    public Task DeleteAsync(Guid tenantId, string storageKey) => inner.DeleteAsync(tenantId, storageKey);
    public Task<int> SweepStagingAsync(TimeSpan olderThan) => inner.SweepStagingAsync(olderThan);
    public string PathFor(Guid tenantId, string storageKey) => inner.PathFor(tenantId, storageKey);
    public IEnumerable<StoredFileInfo> EnumerateTenantFiles(Guid tenantId) => inner.EnumerateTenantFiles(tenantId);
}

[Collection(PorticoCollection.Name)]
public sealed class SlowUploadConnectionTests(PorticoFixture fx)
{
    private const int Uploads = 12;
    private const int PoolSize = 4;

    private static string FormSchema() =>
        """{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":5,"max_bytes":1048576}]}]}""";

    private async Task<string> NewTenantAsync()
    {
        var slug = $"slow-{Guid.NewGuid():N}"[..18];
        await using var db = await fx.OpenPrivilegedAsync();
        var tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Slow Town') returning id", new { slug });
        await db.ExecuteAsync("insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'docs', 1, 'Docs', true, @schema::jsonb)", new { tenant, schema = FormSchema() });
        return slug;
    }

    /// <summary>The application's connection string with a small pool, a 3 second wait for a connection, and a name only this host's connections carry.</summary>
    private string SmallPool(string appName, int size = PoolSize) =>
        new NpgsqlConnectionStringBuilder(fx.AppConnectionString) { MaxPoolSize = size, Timeout = 3, ApplicationName = appName }.ConnectionString;

    /// <summary>The connections of that login that a request HOLDS: in a transaction or running something. A connection the pool keeps idle (state 'idle', nobody's) is not held by anyone,
    /// and the pool is emptied of those first; one that is returned a moment after the clearing would otherwise be counted as if a request still had it.</summary>
    private async Task<long> AppConnectionsAsync(string appName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from pg_stat_activity where usename = 'portico_app' and application_name = @appName and state is distinct from 'idle'", new { appName });
    }

    /// <summary>What the held connections are doing, for the message of a failed assertion.</summary>
    private async Task<string> DescribeAsync(string appName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var rows = await db.QueryAsync<(string State, string Query)>("select coalesce(state, '?'), left(coalesce(query, ''), 90) from pg_stat_activity where usename = 'portico_app' and application_name = @appName and state is distinct from 'idle'", new { appName });
        return string.Join(" | ", rows.Select(r => $"{r.State}: {r.Query}"));
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string slug, string? ip = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"https://{slug}.portico.test"), HandleCookies = false, AllowAutoRedirect = false });
        if (ip is not null) client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", ip);
        return client;
    }

    /// <summary>A finished body that is sent in two halves, and does not send the second until the gate opens: a visitor on a slow line.</summary>
    private sealed class HalfSentContent(byte[] bytes, TaskCompletionSource gate, Action halfSent) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var half = bytes.Length / 2;
            await stream.WriteAsync(bytes.AsMemory(0, half));
            await stream.FlushAsync();
            halfSent();
            await gate.Task;
            await stream.WriteAsync(bytes.AsMemory(half));
        }

        protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
    }

    private static HttpContent WithHeadersOf(HttpContent target, HttpContent source)
    {
        target.Headers.Clear();
        foreach (var h in source.Headers) target.Headers.TryAddWithoutValidation(h.Key, h.Value);   // the multipart boundary is in the Content-Type
        return target;
    }

    /// <summary>Watches the application login's connections for a moment, taking the highest count seen. A bound on the observation, not a wait for something to happen.</summary>
    private async Task<long> HighestAppConnectionsAsync(string appName, int samples = 30)
    {
        long highest = 0;
        for (var i = 0; i < samples; i++)
        {
            highest = Math.Max(highest, await AppConnectionsAsync(appName));
            if (highest > 0) break;
            await Task.Delay(50);
        }
        return highest;
    }

    private async Task<(HttpStatusCode Status, TimeSpan Took)> StaffRequestAsync(WebApplicationFactory<Program> factory)
    {
        var staff = Client(factory, "lakeforest");
        var cookie = await StaffLogin.SignInAsync(staff, fx.LakeViewer);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var response = await StaffLogin.GetAsync(staff, "/api/staff/businesses", cookie);
        return (response.StatusCode, clock.Elapsed);
    }

    private static WebApplicationFactory<Program> WithStore(PorticoApiFactory baseFactory, Func<SlowUploadGatedStore> make) =>
        baseFactory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IAttachmentStore>();
            s.AddSingleton<IAttachmentStore>(_ => make());
        }));

    private static IAttachmentStore DiskStore() => new LocalDiskAttachmentStore(Path.Combine(Path.GetTempPath(), $"portico-slow-{Guid.NewGuid():N}"), AppContext.BaseDirectory);

    [Fact]
    public async Task Twelve_visitors_with_bodies_half_sent_hold_no_application_connection_and_a_staff_request_completes()
    {
        var slug = await NewTenantAsync();
        var appName = $"slowbody-{Guid.NewGuid():N}";
        using var factory = new PorticoApiFactory(SmallPool(appName));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var halfSent = 0;

        // every visitor has the page (a GET: a connection, handed back) and is about to send a file
        var visitors = new List<(HttpClient Client, RenderedForm Page)>();
        for (var i = 0; i < Uploads; i++)
        {
            var client = Client(factory, slug, $"198.51.100.{20 + i}");
            visitors.Add((client, await RenderedForm.GetAsync(client, "/register/docs")));
        }

        var posts = visitors.Select((v, i) => Task.Run(() => v.Page.PostMultipartAsync(v.Client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = $"Slow Visitor {i}" },
            [new UploadPart("f.proof", $"doc{i}.pdf", AttachmentUnitTests.PdfBytes())],
            wrap: async content => WithHeadersOf(new HalfSentContent(await content.ReadAsByteArrayAsync(), gate, () => Interlocked.Increment(ref halfSent)), content)))).ToList();
        try
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (Volatile.Read(ref halfSent) < Uploads && DateTime.UtcNow < until) await Task.Delay(10);
            Assert.Equal(Uploads, Volatile.Read(ref halfSent));

            NpgsqlConnection.ClearAllPools();                       // the idle connections the page loads left in the pool: what remains is what is IN USE
            var held = await HighestAppConnectionsAsync(appName);
            Assert.True(held == 0, $"{held} connections held while twelve bodies were half sent: {await DescribeAsync(appName)}");   // twelve bodies are arriving, and the pool of four is not touched by them

            var (staffStatus, staffTook) = await StaffRequestAsync(factory);
            Assert.Equal(HttpStatusCode.OK, staffStatus);
            Assert.True(staffTook < TimeSpan.FromSeconds(2), $"the staff request took {staffTook.TotalSeconds:N1} s while twelve uploads were arriving");
        }
        finally { gate.TrySetResult(); }

        var responses = await Task.WhenAll(posts);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));       // and once the rest of every body arrives, every submission is received
    }

    [Fact]
    public async Task Twelve_visitors_whose_files_are_being_written_hold_no_application_connection_and_a_staff_request_completes()
    {
        var slug = await NewTenantAsync();
        var appName = $"slowstage-{Guid.NewGuid():N}";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var baseFactory = new PorticoApiFactory(SmallPool(appName));
        SlowUploadGatedStore? store = null;
        using var factory = WithStore(baseFactory, () => store = new SlowUploadGatedStore(DiskStore(), gate));

        var visitors = new List<(HttpClient Client, RenderedForm Page)>();
        for (var i = 0; i < Uploads; i++)
        {
            var client = Client(factory, slug, $"198.51.100.{60 + i}");
            visitors.Add((client, await RenderedForm.GetAsync(client, "/register/docs")));
        }

        var posts = visitors.Select((v, i) => Task.Run(() => v.Page.PostMultipartAsync(v.Client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = $"Staging Visitor {i}" },
            [new UploadPart("f.proof", $"doc{i}.pdf", AttachmentUnitTests.PdfBytes())]))).ToList();
        try
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while ((store is null || Volatile.Read(ref store.Staging) < Uploads) && DateTime.UtcNow < until) await Task.Delay(10);
            var inside = store is null ? 0 : Volatile.Read(ref store.Staging);
            NpgsqlConnection.ClearAllPools();
            var held = await HighestAppConnectionsAsync(appName);
            // Not only "zero": all twelve got as far as staging, which twelve requests cannot do if each holds one of a pool of four while it gets there.
            Assert.True(inside == Uploads && held == 0, $"{inside} of {Uploads} requests reached the staging of their files, and the application login held {held} connections while they were there: {await DescribeAsync(appName)}");

            var (staffStatus, staffTook) = await StaffRequestAsync(factory);
            Assert.Equal(HttpStatusCode.OK, staffStatus);
            Assert.True(staffTook < TimeSpan.FromSeconds(2), $"the staff request took {staffTook.TotalSeconds:N1} s while twelve uploads were being written");
        }
        finally { gate.TrySetResult(); }

        var responses = await Task.WhenAll(posts);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
    }

    [Fact]
    public async Task A_request_whose_files_cannot_be_written_hands_its_connection_back_and_the_next_one_succeeds()
    {
        var slug = await NewTenantAsync();
        var appName = $"slowfail-{Guid.NewGuid():N}";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        using var baseFactory = new PorticoApiFactory(SmallPool(appName, size: 2));
        SlowUploadGatedStore? store = null;
        using var factory = WithStore(baseFactory, () => store = new SlowUploadGatedStore(DiskStore(), gate));
        var client = Client(factory, slug, "198.51.100.200");

        async Task<HttpStatusCode?> PostOneAsync(int i)
        {
            var page = await RenderedForm.GetAsync(client, "/register/docs");
            try
            {
                // two files: when the second cannot be written the first IS on disk, and has to be taken off again
                var r = await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = $"Visitor {i}" },
                    [new UploadPart("f.proof", $"doc{i}a.pdf", AttachmentUnitTests.PdfBytes()), new UploadPart("f.proof", $"doc{i}b.pdf", AttachmentUnitTests.PdfBytes())]);
                return r.StatusCode;
            }
            catch (Exception e) when (e is IOException or HttpRequestException) { return null; }      // the in-memory server hands an unhandled exception to the caller
        }

        Assert.Equal(HttpStatusCode.OK, await PostOneAsync(0));                                     // builds the host and the store
        store!.Fail = true;
        store.FailOnCall = 2;
        // More failures than the pool has connections (two): if a failed request kept its connection, the pool would be spent and the next request would time out.
        for (var i = 1; i <= 5; i++)
        {
            Volatile.Write(ref store.Calls, 0);
            Assert.NotEqual(HttpStatusCode.OK, await PostOneAsync(i));
        }
        store.Fail = false;
        // and nothing the failed requests had already written is left in the staging area
        var staging = Path.Combine(store.Root, "_staging");
        Assert.Empty(Directory.Exists(staging) ? Directory.GetFiles(staging) : []);

        Assert.Equal(HttpStatusCode.OK, await PostOneAsync(99));
        NpgsqlConnection.ClearAllPools();
        Assert.Equal(0, await HighestAppConnectionsAsync(appName, samples: 5));
    }

    [Fact]
    public async Task A_resume_that_cannot_get_a_connection_fails_the_request_cleanly_nothing_staged_nothing_written_and_no_tenant_left_in_the_pool()
    {
        var slug = await NewTenantAsync();
        var appName = $"slowresume-{Guid.NewGuid():N}";
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetResult();
        using var baseFactory = new PorticoApiFactory(SmallPool(appName, size: 1));
        SlowUploadGatedStore? store = null;
        using var factory = WithStore(baseFactory, () => store = new SlowUploadGatedStore(DiskStore(), gate));
        var client = Client(factory, slug, "198.51.100.210");
        var page = await RenderedForm.GetAsync(client, "/register/docs");
        var source = factory.Services.GetRequiredService<NpgsqlDataSource>();
        NpgsqlConnection? held = null;
        store!.DuringStaging = async () => held ??= await source.OpenConnectionAsync();       // the request has let go of its connection: somebody else takes the only one

        HttpStatusCode? status = null;
        try
        {
            var response = await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = "Starved Visitor" },
                [new UploadPart("f.proof", "doc.pdf", AttachmentUnitTests.PdfBytes())]);
            status = response.StatusCode;
        }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException) { /* the in-memory server hands an unhandled exception to the caller: a failed request */ }
        finally { if (held is not null) await held.DisposeAsync(); }

        Assert.True(status is null or HttpStatusCode.InternalServerError, $"status {status}");           // a failed request (the in-memory host throws, a real one answers 500): never a 200, never a 429
        var staging = Path.Combine(store.Root, "_staging");
        Assert.Empty(Directory.Exists(staging) ? Directory.GetFiles(staging) : []);          // the file it had written was taken off again
        await using var admin = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await admin.ExecuteScalarAsync<long>("select count(*) from submission s join tenant t on t.id = s.tenant_id where t.slug = @slug", new { slug }));   // no row was written
        await using var next = await source.OpenConnectionAsync();                           // the next pooled connection carries no tenant
        Assert.True(string.IsNullOrEmpty(await next.ExecuteScalarAsync<string>("select current_setting('app.tenant_id', true)")));
    }
}
