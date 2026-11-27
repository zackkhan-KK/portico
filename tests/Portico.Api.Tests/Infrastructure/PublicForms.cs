// Test support for the public registration pages: a tenant that carries the REAL
// Lake Forest seed (both forms, branding) under a different slug, and a tiny
// client that does what a browser does with the antiforgery cookie and hidden fields.
//
// Why a different slug: PorticoFixture seeds its own 'lakeforest' tenant with a stub form
// for the isolation tests, and the two cannot share a database. The seed file is read
// from db/seed/001_lakeforest.sql, not copied, so a change to either form is tested.
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Portico.Api.Tests.Infrastructure;

public static class PublicForms
{
    public const string Slug = "sampletown";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, Guid> Seeded = [];

    /// <summary>Loads db/seed/001_lakeforest.sql into this database under <see cref="Slug"/>, once.</summary>
    public static async Task<Guid> EnsureSeededAsync(PorticoFixture fx)
    {
        await Gate.WaitAsync();
        try
        {
            if (Seeded.TryGetValue(fx.PrivilegedConnectionString, out var existing)) return existing;
            await using var db = await fx.OpenPrivilegedAsync();
            var sql = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "db", "seed", "001_lakeforest.sql"));
            await db.ExecuteAsync(sql.Replace("'lakeforest'", $"'{Slug}'"));
            var id = await db.ExecuteScalarAsync<Guid>("select id from tenant where slug = @Slug", new { Slug });
            Seeded[fx.PrivilegedConnectionString] = id;
            return id;
        }
        finally { Gate.Release(); }
    }

    public const string EmptySlug = "noformtown";

    /// <summary>
    /// A tenant that owns NO forms, made by these tests and used by no other. Tests about "a form that belongs to
    /// another tenant" must not borrow a fixture tenant such as othercity: another test class may give that
    /// tenant a form of the same key (W4's staff tests do), and the result then depends on test order.
    /// </summary>
    public static async Task<string> EnsureEmptyTenantAsync(PorticoFixture fx)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("insert into tenant (slug, name) values (@EmptySlug, 'Town With No Forms') on conflict (slug) do nothing", new { EmptySlug });
        if (await db.ExecuteScalarAsync<long>("select count(*) from form_definition f join tenant t on t.id = f.tenant_id where t.slug = @EmptySlug", new { EmptySlug }) != 0)
            throw new InvalidOperationException($"{EmptySlug} must own no forms.");
        return EmptySlug;
    }

    public const string BrandSlug = "brandtown";
    public const string BrandPortalTitle = "Brandtown Portal";

    /// <summary>
    /// THE one place the shared 'brandtown' tenant is made: a tenant with branding, for tests about "another tenant's host".
    /// Idempotent, and the branding is set every time, so it does not matter which test (or which earlier version of one) created
    /// the slug first. Tests that need a form on it publish their own, under a key of their own.
    /// </summary>
    public static async Task<Guid> EnsureBrandTenantAsync(PorticoFixture fx)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>(
            """
            insert into tenant (slug, name, branding)
            values (@BrandSlug, 'Town of Brand', jsonb_build_object('primary', '#0a4d8c', 'ink', '#101820', 'portal_title', @BrandPortalTitle, 'support_email', 'help@brandtown.example'))
            on conflict (slug) do update set branding = excluded.branding
            returning id
            """, new { BrandSlug, BrandPortalTitle });
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Portico.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Portico.slnx not found above test output");
    }

    public static async Task<string> SchemaJsonAsync(NpgsqlConnection db, Guid tenant, string key) =>
        await db.ExecuteScalarAsync<string>(
            "select schema::text from form_definition where tenant_id = @tenant and key = @key and is_active",
            new { tenant, key }) ?? throw new InvalidOperationException($"no active form {key}");

    // Values that satisfy each seeded form. Field keys belong to the TEST, which knows the seed.
    public static Dictionary<string, string> ValidCommercial(string name) => new()
    {
        ["legal_name"] = name,
        ["business_type"] = "Retail",
        ["address_line1"] = "25550 Commercentre Dr",
        ["city"] = "Lake Forest",
        ["state"] = "CA",
        ["postal_code"] = "92630",
        ["contact_name"] = "Pat Example",
        ["contact_email"] = $"pat+{Guid.NewGuid():N}@example.test",
        ["employees"] = "4",
        ["start_date"] = "2024-03-01",
        ["website"] = "https://example.test",
    };

    public static Dictionary<string, string> ValidHomeOccupancy(string name) => new()
    {
        ["legal_name"] = name,
        ["business_type"] = "Consulting",
        ["address_line1"] = "1 Example Way",
        ["city"] = "Lake Forest",
        ["postal_code"] = "92630",
        ["contact_name"] = "Sam Example",
        ["contact_email"] = $"sam+{Guid.NewGuid():N}@example.test",
        ["cert_no_employees"] = "on",
        ["cert_no_signage"] = "on",
        ["cert_no_customers"] = "on",
        ["cert_ordinance"] = "on",
    };
}

/// <param name="Field">The multipart part name, for example "f.documents".</param>
public sealed record UploadPart(string Field, string FileName, byte[] Bytes, string ContentType = "application/pdf");

/// <summary>A form page as a browser holds it: HTML, the antiforgery cookie, and the hidden fields.</summary>
public sealed record RenderedForm(HttpStatusCode Status, string Html, string Cookie, string? Token, string? IdempotencyKey, string? Version)
{
    public string Text => WebUtility.HtmlDecode(Html);

    public static async Task<RenderedForm> GetAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? string.Join("; ", values.Select(v => v.Split(';', 2)[0]))
            : "";
        return new RenderedForm(response.StatusCode, html, cookie,
            Hidden(html, "__RequestVerificationToken"), Hidden(html, "idempotency_key"), Hidden(html, "form_version"));
    }

    /// <summary>
    /// The same post as a browser makes for a form with a file input: multipart/form-data, the hidden
    /// fields and `f.&lt;key&gt;` text parts, and file parts named `f.&lt;key&gt;`.
    /// </summary>
    public async Task<HttpResponseMessage> PostMultipartAsync(HttpClient client, string path, IDictionary<string, string> fields,
        IEnumerable<UploadPart> files, string? idempotencyKey = null, Func<MultipartFormDataContent, Task<HttpContent>>? wrap = null)
    {
        var content = new MultipartFormDataContent();
        if (Token is not null) content.Add(new StringContent(Token), "__RequestVerificationToken");
        content.Add(new StringContent(idempotencyKey ?? IdempotencyKey ?? ""), "idempotency_key");
        content.Add(new StringContent(Version ?? ""), "form_version");
        foreach (var (k, v) in fields) content.Add(new StringContent(v), $"f.{k}");
        foreach (var f in files)
        {
            var part = new ByteArrayContent(f.Bytes);
            part.Headers.ContentType = new(f.ContentType);
            if (f.FileName.Length == 0)
            {
                // Exactly what a browser sends for a file input with nothing chosen: a part with filename="" and no
                // bytes. MultipartFormDataContent.Add refuses an empty file name, so the header is written by hand.
                part.Headers.ContentDisposition = new("form-data") { Name = $"\"{f.Field}\"", FileName = "\"\"" };
                content.Add(part);
            }
            else content.Add(part, f.Field, f.FileName);
        }
        // `wrap` lets a test choose HOW the finished body is sent (a body that stalls half way, say) without changing what is in it.
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = wrap is null ? content : await wrap(content) };
        if (Cookie.Length > 0) request.Headers.Add("Cookie", Cookie);
        return await client.SendAsync(request);
    }

    /// <summary>Posts fields as `f.&lt;key&gt;`, the way the page names its controls.</summary>
    public async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, IDictionary<string, string> fields,
        string? idempotencyKey = null, bool withToken = true, IDictionary<string, string>? raw = null)
    {
        var body = new List<KeyValuePair<string, string>>();
        if (withToken && Token is not null) body.Add(new("__RequestVerificationToken", Token));
        body.Add(new("idempotency_key", idempotencyKey ?? IdempotencyKey ?? ""));
        body.Add(new("form_version", Version ?? ""));
        foreach (var (k, v) in fields) body.Add(new($"f.{k}", v));
        if (raw is not null) foreach (var (k, v) in raw) body.Add(new(k, v));

        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(body) };
        if (Cookie.Length > 0) request.Headers.Add("Cookie", Cookie);
        return await client.SendAsync(request);
    }

    public static string? Hidden(string html, string name)
    {
        var tag = Regex.Match(html, $"""<input[^>]*name="{Regex.Escape(name)}"[^>]*>""");
        if (!tag.Success) return null;
        var value = Regex.Match(tag.Value, """"value="([^"]*)"""");
        return value.Success ? WebUtility.HtmlDecode(value.Groups[1].Value) : null;
    }
}
