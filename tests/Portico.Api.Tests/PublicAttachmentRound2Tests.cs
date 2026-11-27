// W2.2 review round 1 (docs/reviews/W2.2-round1.md), the server side of: accessibility 11, 12, 14, 15 and
// QA 17 and 18. What needs a real browser (reflow at 320 px, aria-disabled while submitting, keyboard submit, the
// script-driven file states, JS off) is in tests/e2e/public-attachments.spec.ts.
using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class PublicAttachmentRound2Tests(PorticoFixture fx)
{
    private const string Commercial = "/register/commercial_registration";
    private const string Field = "f.documents";

    private async Task<(HttpClient Client, Guid Tenant)> ClientAsync()
    {
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        return (fx.ClientFor(PublicForms.Slug), tenant);
    }

    private static UploadPart Pdf(string name, byte[]? bytes = null) => new(Field, name, bytes ?? AttachmentUnitTests.PdfBytes());

    /// <summary>A valid PDF (it starts and ends like one) of EXACTLY this many bytes.</summary>
    private static byte[] PdfOfSize(int size)
    {
        var head = "%PDF-1.4\n"u8.ToArray();
        var tail = "\n%%EOF\n"u8.ToArray();
        var bytes = new byte[size];
        head.CopyTo(bytes, 0);
        Array.Fill(bytes, (byte)' ', head.Length, size - head.Length - tail.Length);
        tail.CopyTo(bytes, size - tail.Length);
        return bytes;
    }

    private string Root => ((Portico.Api.Features.Public.Attachments.IAttachmentStore)fx.Factory.Services.GetService(typeof(Portico.Api.Features.Public.Attachments.IAttachmentStore))!).Root;

    private int FilesUnder(Guid tenant)
    {
        var dir = Path.Combine(Root, tenant.ToString("D"));
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length : 0;
    }

    private int StagedCount() => Directory.GetFiles(Path.Combine(Root, "_staging")).Length;

    private async Task<long> SubmissionsNamedAsync(string legalName)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<long>("select count(*) from submission where data->>'legal_name' = @legalName", new { legalName });
    }

    private static string Decode(string html) => WebUtility.HtmlDecode(html);

    private static string Between(string html, string startMarker, string endMarker)
    {
        var a = html.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(a >= 0, $"{startMarker} not found");
        var b = html.IndexOf(endMarker, a, StringComparison.Ordinal);
        return html[a..(b < 0 ? html.Length : b)];
    }

    // ---- QA 17: one helper for the shared brand tenant ----------------------------------------------------------------

    [Fact]
    public async Task The_brand_tenant_helper_always_carries_the_branding_whoever_created_the_slug_first()
    {
        // The two classes that used 'brandtown' made it differently (one with branding, one without) and kept whichever got
        // there first. The helper makes the branding a property of the tenant, however the row came to exist.
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("insert into tenant (slug, name) values ('brandtown', 'Town of Brand') on conflict (slug) do update set branding = '{}'::jsonb");

        var brand = await PublicForms.EnsureBrandTenantAsync(fx);

        await using var check = await fx.OpenPrivilegedAsync();
        var branding = await check.ExecuteScalarAsync<string>("select branding::text from tenant where id = @brand", new { brand });
        Assert.Contains("Brandtown Portal", branding);
        Assert.Equal(brand, await PublicForms.EnsureBrandTenantAsync(fx));   // idempotent
    }

    // ---- QA 18: the size cap, at the edges ----------------------------------------------------------------

    [Fact]
    public async Task Five_files_of_exactly_ten_MB_each_are_accepted_with_five_documents()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Five Big Files LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (filesBefore, stagedBefore) = (FilesUnder(tenant), StagedCount());
        var ten = PdfOfSize(10 * 1024 * 1024);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name),
            Enumerable.Range(1, 5).Select(i => Pdf($"big-{i}.pdf", ten)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        var sizes = (await db.QueryAsync<long>(
            "select d.byte_size from submission_document d join submission s on s.id = d.submission_id where s.idempotency_key = @key", new { key = page.IdempotencyKey })).ToList();
        Assert.Equal(5, sizes.Count);
        Assert.All(sizes, s => Assert.Equal(10L * 1024 * 1024, s));
        Assert.Equal(filesBefore + 5, FilesUnder(tenant));
        Assert.Equal(stagedBefore, StagedCount());
    }

    [Fact]
    public async Task A_57_MB_post_is_a_413_in_plain_words_and_leaves_no_submission_file_or_staging_entry()
    {
        var (client, tenant) = await ClientAsync();
        var name = $"Too Big LLC {Guid.NewGuid():N}";
        var page = await RenderedForm.GetAsync(client, Commercial);
        var (filesBefore, stagedBefore) = (FilesUnder(tenant), StagedCount());
        await using var before = await fx.OpenPrivilegedAsync();
        var docsBefore = await before.ExecuteScalarAsync<long>("select count(*) from submission_document where tenant_id = @tenant", new { tenant });

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name),
            [Pdf("huge.pdf", PdfOfSize(57 * 1024 * 1024))]);

        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("too large", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nothing was saved", html);
        Assert.Equal(0, await SubmissionsNamedAsync(name));
        Assert.Equal(docsBefore, await before.ExecuteScalarAsync<long>("select count(*) from submission_document where tenant_id = @tenant", new { tenant }));
        Assert.Equal(filesBefore, FilesUnder(tenant));
        Assert.Equal(stagedBefore, StagedCount());
    }

    [Fact]
    public async Task Exactly_five_small_files_are_accepted_and_a_sixth_is_refused_with_nothing_stored()
    {
        var (client, tenant) = await ClientAsync();
        var stagedBefore = StagedCount();
        var page5 = await RenderedForm.GetAsync(client, Commercial);
        var name5 = $"Five Small LLC {Guid.NewGuid():N}";

        var five = await page5.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name5),
            Enumerable.Range(1, 5).Select(i => Pdf($"small-{i}.pdf")));

        Assert.Equal(HttpStatusCode.OK, five.StatusCode);
        Assert.Equal(1, await SubmissionsNamedAsync(name5));
        await using (var docs = await fx.OpenPrivilegedAsync())
            Assert.Equal(5, await docs.ExecuteScalarAsync<long>(
                "select count(*) from submission_document d join submission s on s.id = d.submission_id where s.idempotency_key = @key", new { key = page5.IdempotencyKey }));
        Assert.Equal(stagedBefore, StagedCount());

        var filesBefore = FilesUnder(tenant);
        var page6 = await RenderedForm.GetAsync(client, Commercial);
        var name6 = $"Six Small LLC {Guid.NewGuid():N}";
        var six = await page6.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial(name6),
            Enumerable.Range(1, 6).Select(i => Pdf($"small-{i}.pdf")));

        Assert.Equal(HttpStatusCode.BadRequest, six.StatusCode);
        Assert.Equal(0, await SubmissionsNamedAsync(name6));
        Assert.Equal(filesBefore, FilesUnder(tenant));
        Assert.Equal(stagedBefore, StagedCount());                     // the refused set left nothing in staging either
    }

    // ---- accessibility 15: the wording of too many ----------------------------------------------------------------

    [Fact]
    public async Task Too_many_files_says_how_many_to_choose_again_and_never_says_remove_some()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial($"Too Many LLC {Guid.NewGuid():N}"),
            Enumerable.Range(1, 6).Select(i => Pdf($"f{i}.pdf")));

        var html = Decode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Choose up to 5 files again", html);
        Assert.DoesNotContain("Remove some", html);
    }

    // ---- accessibility 11 and 12: the problem is on the field, every message of it ----------------------------------------------------------------

    [Fact]
    public async Task Every_problem_file_gets_its_own_message_beside_the_field_and_the_input_points_at_them()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);

        var response = await page.PostMultipartAsync(client, Commercial, PublicForms.ValidCommercial($"Two Bad LLC {Guid.NewGuid():N}"),
            [new UploadPart(Field, "program.exe", AttachmentUnitTests.ExeBytes(), "application/octet-stream"), Pdf("empty.pdf", [])]);

        var html = Decode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var input = Regex.Match(html, "<input[^>]*type=\"file\"[^>]*>").Value;
        Assert.Contains("aria-invalid=\"true\"", input);
        Assert.Matches("aria-describedby=\"[^\"]*field-documents-error", input);
        // Both messages are in the element the input points at, not only the first.
        var inline = Between(html, "id=\"field-documents-error\"", "</div>\n</div>");
        Assert.Contains("program.exe is not a type we accept", inline);
        Assert.Contains("empty.pdf is empty", inline);
    }

    // ---- accessibility 14: the summary follows the form, and the files link goes to the files ----------------------------------------------------------------

    [Fact]
    public async Task The_summary_lists_problems_in_the_order_of_the_form_and_not_the_order_they_were_found()
    {
        // A form whose FILE field comes before its text fields. The server checks text first and files after, so found-order
        // would list the name before the proof; the form order is the other way round, and that is what a reader follows.
        var tenant = await PublicForms.EnsureSeededAsync(fx);
        var key = $"ord_{Guid.NewGuid():N}"[..20];
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync(
                "insert into form_definition (tenant_id, key, version, title, is_active, schema) values (@tenant, @key, 1, 'Order Form', true, @schema::jsonb)",
                new
                {
                    tenant, key,
                    schema = """
                        {"sections":[{"title":"Proof first","fields":[
                          {"key":"proof","label":"Proof of address","type":"file_multi","required":true,"accept":["application/pdf"],"max_files":2,"max_bytes":1048576}]},
                         {"title":"Then you","fields":[
                          {"key":"legal_name","label":"Your name","type":"text","required":true,"maps_to":"business.legal_name"},
                          {"key":"nickname","label":"Nickname","type":"text","required":true}]}]}
                        """,
                });
        var client = fx.ClientFor(PublicForms.Slug);
        var page = await RenderedForm.GetAsync(client, $"/register/{key}");

        var response = await page.PostMultipartAsync(client, $"/register/{key}", new Dictionary<string, string> { ["legal_name"] = "", ["nickname"] = "" },
            [new UploadPart("f.proof", "program.exe", AttachmentUnitTests.ExeBytes(), "application/octet-stream")]);

        var html = Decode(await response.Content.ReadAsStringAsync());
        var summary = Between(html, "id=\"error-summary\"", "<h1");
        var targets = Regex.Matches(summary, "href=\"#(field-[a-z_]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["field-proof", "field-legal_name", "field-nickname"], targets.Distinct().ToList());
    }

    [Fact]
    public async Task Choose_your_files_again_links_to_the_file_field_and_is_also_shown_beside_it()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var fields = PublicForms.ValidCommercial($"Files Again LLC {Guid.NewGuid():N}");
        fields["contact_email"] = "nope";     // the problem is NOT the file; the file was fine and is lost anyway

        var response = await page.PostMultipartAsync(client, Commercial, fields, [Pdf("lease.pdf")]);

        var html = Decode(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Matches("<a href=\"#field-documents\">[^<]*Choose your files again", html);
        var inline = Between(html, "id=\"field-documents-error\"", "</div>\n</div>");
        Assert.Contains("Choose your files again", inline);
    }

    // ---- accessibility 10: reflow ----------------------------------------------------------------

    [Fact]
    public async Task The_stylesheet_lets_a_long_file_name_wrap_in_the_file_list_and_the_summary()
    {
        var (client, _) = await ClientAsync();
        var page = await RenderedForm.GetAsync(client, Commercial);
        var href = Regex.Match(page.Html, "<link[^>]*rel=\"stylesheet\"[^>]*href=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(href);

        var css = await client.GetStringAsync(href);

        Assert.Matches(@"\.file-list li[^{}]*\{[^}]*overflow-wrap:\s*anywhere", css);
        Assert.Matches(@"\.error-summary li[^{}]*\{[^}]*overflow-wrap:\s*anywhere", css);
    }
}
