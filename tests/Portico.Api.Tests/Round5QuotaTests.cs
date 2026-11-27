// W2.4 round 5, security 1 and 2 and QA 3, through the real page flow:
//   * a refused upload says which window it waited on: Retry-After is an hour for a count cap, a day for a byte cap, a minute for a lock wait, and the page says so;
//   * every refusal is logged (tenant, hashed source, reason) and audited (upload.refused), the audit once per source and reason per ten minutes;
//   * a request with NO client address is one fixed "unknown" source (fail closed), not an unlimited one;
//   * the per-source BYTE cap holds over the whole 24 hours: 200 MiB uploaded two hours ago still fills today (the Q10 mutant of the SQL, seen from the visitor).
using System.Net;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round5QuotaTests(PorticoFixture fx)
{
    private static string FormSchema(int maxFiles = 1, int maxBytes = 1048576) =>
        $$"""{"sections":[{"title":"You","fields":[{"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},{"key":"proof","label":"Proof","type":"file_multi","required":false,"accept":["application/pdf"],"max_files":{{maxFiles}},"max_bytes":{{maxBytes}}}]}]}""";

    private async Task<(Guid Tenant, string Slug)> NewTenantAsync(int maxBytes = 1048576)
    {
        var slug = $"r5q-{Guid.NewGuid():N}"[..18];
        await using var db = await fx.OpenPrivilegedAsync();
        var tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@slug, 'Round Five Town') returning id", new { slug });
        await db.ExecuteAsync("insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, 'docs', 1, 'Docs', true, @schema::jsonb)", new { tenant, schema = FormSchema(1, maxBytes) });
        return (tenant, slug);
    }

    private HttpClient Client(string slug, string? ip)
    {
        var client = fx.ClientFor(slug);
        if (ip is not null) client.DefaultRequestHeaders.Add("X-Test-Remote-Ip", ip);      // "none": no client address at all
        return client;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, byte[]? pdf = null)
    {
        var page = await RenderedForm.GetAsync(client, "/register/docs");
        return await page.PostMultipartAsync(client, "/register/docs", new Dictionary<string, string> { ["legal_name"] = $"Visitor {Guid.NewGuid():N}" },
            [new UploadPart("f.proof", "a.pdf", pdf ?? AttachmentUnitTests.PdfBytes())]);
    }

    private async Task<long> RefusalAuditsAsync(Guid tenant, string reason)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from audit_event where tenant_id = @tenant and action = 'upload.refused' and after->>'reason' = @reason", new { tenant, reason });
    }

    private async Task SeedAsync(Guid tenant, string? ipHash, int count, long bytes, string age)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync($"""
            insert into upload_intent (tenant_id, storage_key, declared_type, max_bytes, ip_hash, created_at, expires_at, consumed_at)
            select @tenant, 'r5-' || g || '-' || gen_random_uuid(), 'application/pdf', @bytes, @ip, now() - interval '{age}', now() + interval '24 hours' - interval '{age}', now() - interval '{age}'
            from generate_series(1, @count) g
            """, new { tenant, ip = ipHash, count, bytes });
    }

    // ---- security 2: an honest refusal ----------------------------------------------------------------

    [Fact]
    public async Task A_count_cap_refusal_says_an_hour_and_is_logged_and_audited_once_per_source_and_reason()
    {
        var (tenant, slug) = await NewTenantAsync();
        var secret = fx.Factory.Services.GetRequiredService<IpHashSecret>();
        var source = "203.0.113.91";
        await SeedAsync(tenant, IpHasher.Hash(secret.Value, tenant, source), 50, 10, "5 minutes");
        var client = Client(slug, source);

        var first = await PostAsync(client);
        var second = await PostAsync(client);
        var html = WebUtility.HtmlDecode(await first.Content.ReadAsStringAsync());

        Assert.Equal((HttpStatusCode)429, first.StatusCode);
        Assert.Equal("3600", first.Headers.RetryAfter?.Delta?.TotalSeconds.ToString("0"));
        Assert.Contains("about an hour", html);
        Assert.DoesNotContain("5 minutes", html);
        Assert.Equal((HttpStatusCode)429, second.StatusCode);
        Assert.Equal(1, await RefusalAuditsAsync(tenant, "source_count_1h"));              // two refusals, one audit row inside the window
        var logs = fx.Factory.CapturedLogs().Where(l => l.Contains("Upload refused") && l.Contains(tenant.ToString()) && l.Contains("source_count_1h")).ToList();
        Assert.True(logs.Count >= 2, "both refusals are logged with the tenant and the reason");
        Assert.DoesNotContain(source, string.Join("\n", logs));                              // the address itself is never logged, only its hash
    }

    [Fact]
    public async Task A_byte_cap_refusal_says_tomorrow_and_a_day()
    {
        // The tenant's 5 GiB of the last 24 hours is used (512 x 10 MiB, three hours ago, from nobody in particular).
        var (tenant, slug) = await NewTenantAsync();
        await SeedAsync(tenant, "elsewhere", 512, 10485760, "3 hours");

        var response = await PostAsync(Client(slug, "203.0.113.92"));
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Equal("86400", response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString("0"));
        Assert.Contains("tomorrow", html);
        Assert.Equal(1, await RefusalAuditsAsync(tenant, "tenant_bytes_24h"));
    }

    [Fact]
    public async Task The_per_source_byte_window_is_the_whole_day_200_MiB_from_two_hours_ago_still_fill_it()
    {
        // 20 x 10 MiB from this source, committed two hours ago: outside the hour that counts uploads, inside the 24 hours that count bytes.
        var (tenant, slug) = await NewTenantAsync(maxBytes: 10485760);
        var secret = fx.Factory.Services.GetRequiredService<IpHashSecret>();
        var source = "203.0.113.93";
        await SeedAsync(tenant, IpHasher.Hash(secret.Value, tenant, source), 20, 10485760, "2 hours");

        var refused = await PostAsync(Client(slug, source));
        var otherSource = await PostAsync(Client(slug, "203.0.113.94"));

        Assert.Equal((HttpStatusCode)429, refused.StatusCode);
        Assert.Equal("86400", refused.Headers.RetryAfter?.Delta?.TotalSeconds.ToString("0"));
        Assert.Equal(1, await RefusalAuditsAsync(tenant, "source_bytes_24h"));
        Assert.Equal(HttpStatusCode.OK, otherSource.StatusCode);                             // another visitor is not affected

        await using var db = await fx.OpenPrivilegedAsync();                                // and a day later the same visitor is welcome again
        await db.ExecuteAsync("update upload_intent set created_at = now() - interval '25 hours' where tenant_id = @tenant and ip_hash is not null and created_at < now() - interval '1 hour'", new { tenant });
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(Client(slug, source))).StatusCode);
    }

    // ---- security 1: no client address is one fixed source, not an unlimited one ----------------------------------------------------------------

    [Fact]
    public async Task A_request_with_no_client_address_shares_one_unknown_source_and_the_51st_is_a_429()
    {
        var (tenant, slug) = await NewTenantAsync();
        var client = Client(slug, "none");
        for (var i = 1; i <= 50; i++) Assert.Equal(HttpStatusCode.OK, (await PostAsync(client)).StatusCode);

        var over = await PostAsync(client);

        Assert.Equal((HttpStatusCode)429, over.StatusCode);
        Assert.Equal(1, await RefusalAuditsAsync(tenant, "source_count_1h"));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("select count(distinct ip_hash) from upload_intent where tenant_id = @tenant", new { tenant }));   // one bucket, and it is not null
        Assert.Equal(0, await db.ExecuteScalarAsync<long>("select count(*) from upload_intent where tenant_id = @tenant and ip_hash is null", new { tenant }));
    }

    [Fact]
    public async Task A_lock_timeout_refusal_says_a_minute_and_is_audited()
    {
        var (tenant, slug) = await NewTenantAsync();
        await using var holder = await fx.OpenPrivilegedAsync();
        await using var tx = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("select pg_advisory_xact_lock(hashtextextended('portico.upload_quota:' || @t, 0))", new { t = tenant.ToString() }, tx);

        var response = await PostAsync(Client(slug, "203.0.113.95"));
        await tx.RollbackAsync();

        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Equal("60", response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString("0"));
        Assert.Equal(1, await RefusalAuditsAsync(tenant, "lock_timeout"));
    }
}
