// W2.4 round 5: scanner availability (security 4, database 11), the docx and ZIP closures (security 7, 8), and the small items (security 6, 10, 11).
using System.IO.Compression;
using System.Net;
using System.Text;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Infrastructure.Db;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class Round5ScannerTests(PorticoFixture fx)
{
    private static readonly byte[] PdfBytes = AttachmentUnitTests.PdfBytes();
    private static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();
    private ClamdEndpointProvider Clamd => fx.Factory.Services.GetRequiredService<ClamdEndpointProvider>();
    private void UseClamd(string endpoint, double seconds = 5) => Clamd.Current = ClamdEndpoint.Parse(endpoint, TimeSpan.FromSeconds(seconds), AttachmentRules.HardMaxBytes);

    private ScanRunner Runner(ScanFailureLedger ledger, Dictionary<string, string?>? config = null) =>
        new(fx.Factory.Services.GetRequiredService<ScannerDbFactory>(), Store, fx.Factory.Services.GetRequiredService<ClamdClient>(), ledger,
            new ConfigurationBuilder().AddInMemoryCollection(config ?? []).Build(), NullLogger<ScanRunner>.Instance);

    private async Task<Guid> TenantAsync(string prefix)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values (@s, 'Scanner Town') returning id", new { s = $"{prefix}-{Guid.NewGuid():N}"[..14] });
    }

    private async Task<Guid> DocumentAsync(Guid tenant, byte[]? content = null, bool writeFile = true, string age = "0 seconds")
    {
        var bytes = content ?? PdfBytes;
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using var db = await fx.OpenPrivilegedAsync();
        var form = await db.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
        var submission = await db.ExecuteScalarAsync<Guid>("insert into submission (tenant_id, form_definition_id, form_version, data) values (@tenant, @form, 1, '{}') returning id", new { tenant, form });
        var id = await db.ExecuteScalarAsync<Guid>($"""
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status, uploaded_at)
            values (@tenant, @submission, 'r5.pdf', 'application/pdf', @size, @key, @sum, 'pending', now() - interval '{age}') returning id
            """, new { tenant, submission, size = bytes.Length, key, sum = Sha(bytes) });
        if (writeFile)
        {
            var path = Store.PathFor(tenant, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
        }
        return id;
    }

    private async Task<(string Status, string Detail)> StateAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var status = await db.ExecuteScalarAsync<string>("select scan_status from submission_document where id = @id", new { id }) ?? "";
        var detail = await db.ExecuteScalarAsync<string>("select coalesce(after->>'detail', '') from audit_event where entity_id = @id and action = 'document.scan_status_set' order by id desc limit 1", new { id }) ?? "";
        return (status, detail);
    }

    // ---- security 4: one document that keeps timing out, while the rest scan fine, is given up on ----------------------------------------------------------------

    [Fact]
    public async Task A_document_that_times_out_three_passes_running_while_other_files_scan_fine_is_skipped_as_not_checked()
    {
        var tenant = await TenantAsync("tmo");
        var big = new byte[PdfBytes.Length + 600];                                    // the one stream this daemon never answers (it is longer than everything else)
        PdfBytes.CopyTo(big, 0);
        using var clamd = new FakeClamd { ReplyText = "stream: OK", HangIfStreamOver = PdfBytes.Length + 100 };
        UseClamd(clamd.Endpoint, seconds: 1);
        var stuck = await DocumentAsync(tenant, big);
        var ledger = new ScanFailureLedger();
        var clock = DateTime.UtcNow;
        ledger.Clock = () => clock;
        var runner = Runner(ledger);

        for (var pass = 1; pass <= 3; pass++)
        {
            await DocumentAsync(tenant);                                              // a healthy file in every pass: the daemon is up, THIS file is the problem
            var result = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            Assert.Equal(1, result.Clean);
            clock = clock.AddHours(3);
        }

        var (status, detail) = await StateAsync(stuck);
        Assert.Equal("skipped", status);
        Assert.StartsWith("scan_unavailable: timed out", detail);
    }

    [Fact]
    public async Task When_the_whole_daemon_hangs_no_document_is_given_up_on_however_many_times_it_times_out()
    {
        var tenant = await TenantAsync("hng");
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        UseClamd(clamd.Endpoint, seconds: 1);
        var doc = await DocumentAsync(tenant);
        var ledger = new ScanFailureLedger();
        var clock = DateTime.UtcNow;
        ledger.Clock = () => clock;
        var runner = Runner(ledger);

        for (var pass = 1; pass <= 5; pass++)
        {
            await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));
            clock = clock.AddHours(3);
        }

        Assert.Equal("pending", (await StateAsync(doc)).Status);                       // an outage is not the document's fault
    }

    [Fact]
    public async Task One_document_gets_a_time_budget_of_its_own_and_a_slow_daemon_cannot_hold_a_pass_past_it()
    {
        var tenant = await TenantAsync("bud");
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        UseClamd(clamd.Endpoint, seconds: 60);                                         // the daemon's own timeout is a minute; the budget is a second
        var doc = await DocumentAsync(tenant);
        var runner = Runner(new ScanFailureLedger(), new Dictionary<string, string?> { ["Scanner:Worker:DocumentSeconds"] = "1" });

        var started = DateTime.UtcNow;
        var result = await runner.RunOnceAsync(default, new ScanScope(Tenant: tenant));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "the pass ended at the document's budget");
        Assert.Equal(1, result.Failed);
        Assert.Equal("pending", (await StateAsync(doc)).Status);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.StartsWith("timeout", await db.ExecuteScalarAsync<string>("select after->>'detail' from audit_event where entity_id = @doc and action = 'document.scan_failed'", new { doc }));
    }

    [Fact]
    public async Task Tenants_take_turns_so_the_first_one_cannot_use_up_every_pass()
    {
        var a = await TenantAsync("rra"); var b = await TenantAsync("rrb"); var c = await TenantAsync("rrc");
        var docs = new Dictionary<Guid, List<Guid>>();
        foreach (var t in new[] { a, b, c }) { docs[t] = []; for (var i = 0; i < 3; i++) docs[t].Add(await DocumentAsync(t)); }
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var runner = Runner(new ScanFailureLedger(), new Dictionary<string, string?> { ["Scanner:Worker:MaxPerPass"] = "1", ["Scanner:Worker:BatchPerTenant"] = "1" });
        var scope = new ScanScope(Tenants: [a, b, c]);

        var firstTenantsSeen = new List<Guid>();
        for (var pass = 0; pass < 3; pass++)
        {
            var before = docs.Values.SelectMany(x => x).Count(d => StateAsync(d).Result.Status != "pending");
            await runner.RunOnceAsync(default, scope);
            var decided = docs.Where(kv => kv.Value.Any(d => StateAsync(d).Result.Status != "pending")).Select(kv => kv.Key).ToList();
            firstTenantsSeen = decided;
            Assert.Equal(before + 1, docs.Values.SelectMany(x => x).Count(d => StateAsync(d).Result.Status != "pending"));
        }

        Assert.Equal(3, firstTenantsSeen.Count);                                       // after three one-document passes every tenant has been served once
    }

    // ---- database 11 / security 4: a missing file is given up on ----------------------------------------------------------------

    [Fact]
    public async Task A_missing_file_is_skipped_after_five_attempts()
    {
        var tenant = await TenantAsync("mis");
        var doc = await DocumentAsync(tenant, writeFile: false);
        var ledger = new ScanFailureLedger();
        var clock = DateTime.UtcNow;
        ledger.Clock = () => clock;
        var runner = Runner(ledger);

        for (var attempt = 1; attempt <= 4; attempt++) { await runner.RunOnceAsync(default, new ScanScope(Document: doc)); clock = clock.AddHours(3); }
        Assert.Equal("pending", (await StateAsync(doc)).Status);                        // four is not yet five
        await runner.RunOnceAsync(default, new ScanScope(Document: doc));

        var (status, detail) = await StateAsync(doc);
        Assert.Equal("skipped", status);
        Assert.StartsWith("scan_unavailable: the stored file is missing", detail);
    }

    [Fact]
    public async Task A_missing_file_of_a_document_more_than_a_day_old_is_skipped_after_two_attempts()
    {
        var tenant = await TenantAsync("old");
        var doc = await DocumentAsync(tenant, writeFile: false, age: "2 days");
        var ledger = new ScanFailureLedger();
        var clock = DateTime.UtcNow;
        ledger.Clock = () => clock;
        var runner = Runner(ledger);

        await runner.RunOnceAsync(default, new ScanScope(Document: doc));
        Assert.Equal("pending", (await StateAsync(doc)).Status);
        clock = clock.AddHours(3);
        await runner.RunOnceAsync(default, new ScanScope(Document: doc));

        Assert.Equal("skipped", (await StateAsync(doc)).Status);
    }

    // ---- security 10: wakes are coalesced ----------------------------------------------------------------

    [Fact]
    public void Wakes_cannot_start_passes_closer_together_than_two_seconds()
    {
        var t0 = DateTime.UtcNow;
        Assert.Equal(TimeSpan.FromSeconds(2), ScanWorker.GapRemaining(t0, t0));
        Assert.Equal(TimeSpan.FromMilliseconds(500), ScanWorker.GapRemaining(t0, t0 + TimeSpan.FromMilliseconds(1500)));
        Assert.Equal(TimeSpan.Zero, ScanWorker.GapRemaining(t0, t0 + TimeSpan.FromSeconds(5)));
    }

    // ---- security 11 and 6: what is served ----------------------------------------------------------------

    [Theory]
    [InlineData("evil\u202Efdp.exe")]
    [InlineData("../../etc/passwd")]
    [InlineData("a\u200Bb\u0007c.pdf")]
    public void The_download_name_is_the_sanitized_display_name_and_nothing_else(string stored)
    {
        Assert.Equal(FileNames.Sanitize(stored) is var s && s.Length > 100 ? s[..100] : FileNames.Sanitize(stored), DocumentEndpoints.DownloadName(stored));
    }

    [Fact]
    public async Task A_clean_file_whose_bytes_no_longer_match_what_was_uploaded_is_not_served()
    {
        var tenant = fx.LakeForestId;
        var id = await DocumentAsync(tenant);
        await using (var db = await fx.OpenPrivilegedAsync())
            await db.ExecuteAsync("update submission_document set scan_status = 'clean' where id = @id", new { id });
        string path;
        await using (var db = await fx.OpenPrivilegedAsync())
            path = Store.PathFor(tenant, await db.ExecuteScalarAsync<string>("select storage_key from submission_document where id = @id", new { id }) ?? "");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        using var good = new HttpRequestMessage(HttpMethod.Get, $"/api/staff/documents/{id}/download"); good.Headers.Add("Cookie", cookie);
        var served = await client.SendAsync(good);
        await File.WriteAllBytesAsync(path, [.. PdfBytes, .. "tampered after the scan"u8.ToArray()]);
        using var again = new HttpRequestMessage(HttpMethod.Get, $"/api/staff/documents/{id}/download"); again.Headers.Add("Cookie", cookie);
        var refused = await client.SendAsync(again);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("document_not_released", await refused.Content.ReadAsStringAsync());
    }
}

public sealed class Round5DocxTests
{
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    private const string TypeBase = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private static string? Sniff(byte[] bytes) => FileSniffer.Sniff(new MemoryStream(bytes));

    private static byte[] Build(string documentXml = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>", string? rels = null, params string[] extraEntries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text) { using var s = zip.CreateEntry(name).Open(); s.Write(Encoding.UTF8.GetBytes(text)); }
            Add("[Content_Types].xml", DocxFixtures.ContentTypesXml);
            Add("word/document.xml", documentXml);
            if (rels is not null) Add("word/_rels/document.xml.rels", rels);
            foreach (var name in extraEntries) Add(name, "x");
        }
        return ms.ToArray();
    }

    private static string Rels(string type) => $"<?xml version=\"1.0\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r\" Type=\"{TypeBase}{type}\" Target=\"part.bin\"/></Relationships>";

    /// <summary>
    /// Why the recheck after the ZipArchive is built (its entry count against the one the walk vouched for) is a tripwire and not a guard with an input of its own: the framework
    /// itself refuses an archive whose directory holds a different number of entries than its end record declares (NumEntriesWrong), before any caller sees an entry. Pinned here, so
    /// that if a framework version stops refusing it, THIS test goes red and the recheck becomes the only guard (and gets a test of its own).
    /// </summary>
    [Fact]
    public void The_framework_itself_refuses_a_directory_with_a_different_number_of_entries_than_its_end_record_declares()
    {
        var bytes = Build(extraEntries: ["word/extra.xml"]);
        var end = bytes.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
        Assert.True(end > 0);
        var declared = BitConverter.ToUInt16(bytes, end + 10);
        var lie = (ushort)(declared - 1);
        BitConverter.GetBytes(lie).CopyTo(bytes, end + 8);        // entries on this disk
        BitConverter.GetBytes(lie).CopyTo(bytes, end + 10);       // entries in all

        Assert.ThrowsAny<InvalidDataException>(() => { using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read); _ = zip.Entries.Count; });
        Assert.Null(Sniff(bytes));                                // and so, through the walk that comes first, is the sniffer
    }

    [Theory]
    [InlineData("aFChunk")]
    [InlineData("subDocument")]
    [InlineData("externalLink")]
    [InlineData("activeXControlBinary")]
    public void A_relationship_that_pulls_in_another_document_or_a_control_is_refused(string type) => Assert.Null(Sniff(Build(rels: Rels(type))));

    [Fact]
    public void Two_entries_with_one_name_are_refused_because_the_reader_and_a_scanner_may_pick_different_ones()
    {
        Assert.Null(Sniff(Build(extraEntries: ["word/media/image1.png", "word/media/image1.png"])));
    }

    [Theory]
    [InlineData("<w:p><w:r><w:instrText xml:space=\"preserve\"> DDEAUTO c:\\\\windows\\\\system32\\\\cmd.exe \"/k calc.exe\" </w:instrText></w:r></w:p>")]
    [InlineData("<w:p><w:r><w:instrText>DDE \"calc\" \"x\"</w:instrText></w:r></w:p>")]
    [InlineData("<w:p><w:fldSimple w:instr=\" DDEAUTO calc \"><w:r><w:t>x</w:t></w:r></w:fldSimple></w:p>")]
    [InlineData("<w:p><w:r><w:instrText> dde calc </w:instrText></w:r></w:p>")]
    public void A_dynamic_data_exchange_field_is_refused(string body)
    {
        var xml = $"<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>{body}</w:body></w:document>";
        Assert.Null(Sniff(Build(xml)));
    }

    [Fact]
    public void An_ordinary_field_page_numbers_and_a_hyperlink_field_are_still_accepted()
    {
        var xml = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:instrText> PAGE </w:instrText></w:r><w:fldSimple w:instr=\" HYPERLINK &quot;https://example.test/&quot; \"><w:r><w:t>x</w:t></w:r></w:fldSimple></w:p></w:body></w:document>";
        Assert.Equal(Docx, Sniff(Build(xml)));
    }
}
