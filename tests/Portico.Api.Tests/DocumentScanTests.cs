// Contract item 7, the four fail-closed cases, through the real staff endpoints, the real database and a fake clamd:
//   unreachable           -> stays pending, download 403, an audit row
//   FOUND                 -> infected, download stays blocked
//   size exceeded         -> stays pending, download blocked
//   a second scan call on a terminal document raises (409 at the boundary)
// plus: only a clean file is ever served, and what is served cannot be run by the browser.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Features.Public.Attachments;
using Portico.Api.Features.Scanning;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class DocumentScanTests(PorticoFixture fx)
{
    private static readonly byte[] PdfBytes = AttachmentUnitTests.PdfBytes();

    private Portico.Api.Features.Scanning.PgNotifyScanWake Signal => (Portico.Api.Features.Scanning.PgNotifyScanWake)fx.Factory.Services.GetRequiredService<Portico.Api.Features.Scanning.IScanWake>();

    private ScanRunner Runner => fx.Scanner.Services.GetRequiredService<ScanRunner>();

    /// <summary>The worker's pass over this ONE document (the same code the hosted worker runs; the test host does not run the loop).</summary>
    private Task<ScanPass> ScanAsync(Guid id) => Runner.RunOnceAsync(default, new ScanScope(Document: id));

    private IAttachmentStore Store => fx.Factory.Services.GetRequiredService<IAttachmentStore>();
    private ClamdEndpointProvider Clamd => fx.Scanner.Services.GetRequiredService<ClamdEndpointProvider>();

    private void UseClamd(string endpoint, double timeoutSeconds = 5) =>
        Clamd.Current = ClamdEndpoint.Parse(endpoint, TimeSpan.FromSeconds(timeoutSeconds), AttachmentRules.HardMaxBytes);

    /// <summary>A pending document of the Lake Forest fixture tenant, with its file on disk (unless told not to).</summary>
    internal static string PdfSha256 => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(PdfBytes)).ToLowerInvariant();

    private async Task<Guid> NewDocumentAsync(string status = "pending", bool writeFile = true, Guid? tenant = null, string filename = "lease.pdf", string type = "application/pdf", string? checksum = null, byte[]? content = null)
    {
        var t = tenant ?? fx.LakeForestId;
        var key = $"{Guid.NewGuid()}/{Guid.NewGuid()}";
        await using var db = await fx.OpenPrivilegedAsync();
        // Any form row satisfies the foreign key. Lake Forest's fixture form is used for every tenant, so this never depends on
        // whether ANOTHER tenant happens to own a form (it must not: shared tenants are not assumed empty or populated).
        var form = await db.ExecuteScalarAsync<Guid>("select id from form_definition where tenant_id = @lake limit 1", new { lake = fx.LakeForestId });
        var submission = await db.ExecuteScalarAsync<Guid>(
            "insert into submission (tenant_id, form_definition_id, form_version, data) values (@t, @form, 1, '{}') returning id", new { t, form });
        var id = await db.ExecuteScalarAsync<Guid>(
            """
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
            values (@t, @submission, @filename, @type, @size, @key, @checksum, @status) returning id
            """, new { t, submission, filename, type, size = PdfBytes.Length, key, status, checksum = checksum ?? PdfSha256 });
        if (writeFile)
        {
            var path = Store.PathFor(t, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content ?? PdfBytes);
        }
        return id;
    }

    private async Task<(HttpClient Client, string Cookie)> StaffAsync(StaffSeed seed)
    {
        var client = fx.ClientFor("lakeforest");
        return (client, await StaffLogin.SignInAsync(client, seed));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string cookie, HttpMethod method, string path)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select scan_status from submission_document where id = @id", new { id }) ?? "";
    }

    private async Task<(string Action, string Outcome, string Detail)[]> AuditAsync(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.QueryAsync<(string, string?, string?)>(
            "select action, after->>'outcome', coalesce(after->>'detail', '') from audit_event where entity_id = @id order by id", new { id }))
            .Select(r => (r.Item1, r.Item2 ?? "", r.Item3 ?? "")).ToArray();
    }

    // ---- the four fail-closed cases ----------------------------------------------------------------

    [Fact]
    public async Task Clamd_unreachable_leaves_the_file_pending_blocks_the_download_with_403_and_writes_an_audit_row()
    {
        UseClamd(FakeClamd.ClosedEndpoint());
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("document_not_released", body);
        Assert.DoesNotContain("%PDF", body);
        Assert.Equal("pending", await StatusAsync(id));
        var audit = await AuditAsync(id);
        Assert.Contains(audit, a => a.Action == "document.scan_failed" && a.Outcome == "scan_failed" && a.Detail.StartsWith("unreachable"));
    }

    [Fact]
    public async Task FOUND_marks_the_file_infected_and_the_download_stays_blocked_now_and_later_without_asking_clamd_again()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: Eicar-Test-Signature FOUND" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var first = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");
        var connectionsAfterFirst = clamd.Connections;
        var second = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Equal("infected", await StatusAsync(id));
        Assert.Equal(connectionsAfterFirst, clamd.Connections);          // a terminal document is never scanned again
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_status_set" && a.Detail.Contains("Eicar-Test-Signature"));
    }

    [Fact]
    public async Task An_encrypted_PDF_verdict_from_clamd_is_never_clean_the_download_stays_blocked_and_the_audit_names_it()
    {
        // The scanner's own fail-closed wall (W2.7): the application's sniffer refuses an /Encrypt entry at upload; this is what the scanner does with the verdict clamd gives for a
        // password-protected PDF when AlertEncrypted is on (FOUND, so never clean). It does NOT show that clamd catches any spelling the sniffer might miss: that is not proven, only
        // the one canary PDF is (artifacts/w2/w2.4/final/real-clamd-encrypted.txt), and the scanner's startup canary checks the option is on.
        using var clamd = new FakeClamd { ReplyText = "stream: Heuristics.Encrypted.PDF FOUND" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.NotEqual("clean", await StatusAsync(id));
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_status_set" && a.Detail.Contains("Heuristics.Encrypted.PDF"));
    }

    [Fact]
    public async Task A_size_exceeded_reply_leaves_the_file_pending_and_the_download_blocked()
    {
        using var clamd = new FakeClamd { ReplyText = "INSTREAM size limit exceeded. ERROR" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("pending", await StatusAsync(id));
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_failed" && a.Detail.StartsWith("size_exceeded") );
    }

    [Fact]
    public async Task A_second_scan_of_a_terminal_document_is_refused_with_409_and_changes_nothing()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeReviewer);

        var wakesBefore = Signal.Wakes;
        var first = await SendAsync(client, cookie, HttpMethod.Post, $"/api/staff/documents/{id}/scan");
        Assert.Equal("pending", await StatusAsync(id));                         // the request did NOT scan: it asked the worker to
        await ScanAsync(id);                                                    // the worker's pass
        var second = await SendAsync(client, cookie, HttpMethod.Post, $"/api/staff/documents/{id}/scan");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(wakesBefore + 1, Signal.Wakes);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("scan_already_decided", await second.Content.ReadAsStringAsync());
        Assert.Equal("clean", await StatusAsync(id));
        Assert.Equal(1, clamd.Connections);
    }

    // ---- only a clean file is served ----------------------------------------------------------------

    [Fact]
    public async Task A_clean_scan_releases_the_file_and_it_is_served_as_an_attachment_that_cannot_be_sniffed_into_a_page()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(filename: "<script>alert(1)</script>.pdf");
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(PdfBytes, bytes);
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("attachment", response.Content.Headers.ContentDisposition?.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("<script>", response.Content.Headers.ContentDisposition?.ToString());
        Assert.Equal("clean", await StatusAsync(id));
    }

    [Fact]
    public async Task A_document_that_is_already_clean_is_served_without_asking_clamd_and_the_read_is_audited()
    {
        using var clamd = new FakeClamd();
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(status: "clean");
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, clamd.Connections);
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.downloaded");
    }

    [Theory]
    [InlineData("infected")]
    [InlineData("skipped")]
    public async Task A_document_in_any_other_state_is_never_served(string status)
    {
        using var clamd = new FakeClamd();
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(status: status);
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, clamd.Connections);
    }

    [Theory]
    [InlineData("../../etc/passwd.pdf")]
    [InlineData("..\\..\\windows\\evil.pdf")]
    [InlineData("a\r\nX-Injected: 1\r\n\r\n<html>.pdf")]
    [InlineData("tab\there\u0007bell\u202Ebidi.pdf")]
    public async Task A_hostile_stored_file_name_never_reaches_a_path_or_a_raw_header(string hostile)
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(filename: hostile);
        var (client, cookie) = await StaffAsync(fx.LakeViewer);
        var before = Directory.GetFiles(Store.Root, "*", SearchOption.AllDirectories).Length;

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");
        var disposition = string.Join(" ", response.Content.Headers.GetValues("Content-Disposition"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain('\r', disposition);
        Assert.DoesNotContain('\n', disposition);
        Assert.False(response.Headers.Contains("X-Injected"));
        Assert.DoesNotContain('/', disposition.Replace("attachment;", ""));
        Assert.DoesNotContain('\\', disposition);
        Assert.Equal(before, Directory.GetFiles(Store.Root, "*", SearchOption.AllDirectories).Length);   // nothing written anywhere
    }

    // ---- who may ask ----------------------------------------------------------------

    [Fact]
    public async Task No_session_is_401_and_a_viewer_cannot_force_a_scan()
    {
        var id = await NewDocumentAsync();
        var anonymous = fx.ClientFor("lakeforest");
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        var noSession = await StaffLogin.GetAsync(anonymous, $"/api/staff/documents/{id}/download", cookie: null);
        var viewerScan = await SendAsync(client, cookie, HttpMethod.Post, $"/api/staff/documents/{id}/scan");

        Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerScan.StatusCode);
        Assert.Equal("pending", await StatusAsync(id));
    }

    [Fact]
    public async Task Another_tenants_document_is_a_404_not_a_403()
    {
        var other = await NewDocumentAsync(status: "clean", tenant: fx.OtherCityId);
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{other}/download");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_document_whose_file_is_missing_is_not_served_and_stays_pending()
    {
        using var clamd = new FakeClamd();
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(writeFile: false);
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("pending", await StatusAsync(id));
    }

    [Fact]
    public async Task A_malformed_id_is_a_404()
    {
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        var response = await SendAsync(client, cookie, HttpMethod.Get, "/api/staff/documents/not-a-guid/download");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- W2.2 round 2, security 8 and QA 11 ----------------------------------------------------------------

    [Fact]
    public async Task A_clamd_that_never_answers_leaves_the_file_pending_403_and_audits_a_timeout()
    {
        using var clamd = new FakeClamd { Behaviour = FakeClamd.Mode.Hang };
        UseClamd(clamd.Endpoint, timeoutSeconds: 1);
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("document_not_released", await response.Content.ReadAsStringAsync());
        Assert.Equal("pending", await StatusAsync(id));
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_failed" && a.Detail.StartsWith("timeout"));
    }

    [Fact]
    public async Task Asking_to_scan_an_INFECTED_document_again_is_a_409_and_the_verdict_stays()
    {
        var id = await NewDocumentAsync(status: "infected");
        var (client, cookie) = await StaffAsync(fx.LakeReviewer);

        var response = await SendAsync(client, cookie, HttpMethod.Post, $"/api/staff/documents/{id}/scan");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("scan_already_decided", await response.Content.ReadAsStringAsync());
        Assert.Equal("infected", await StatusAsync(id));
    }

    [Fact]
    public async Task A_file_that_is_not_the_file_that_was_stored_is_never_cleared_even_when_clamd_says_OK()
    {
        // The bytes on disk are not the bytes whose SHA-256 was recorded at upload. clamd scanned SOMETHING and found nothing, but that is
        // not what was uploaded, so the document stays pending and blocked, and the audit row says why.
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(content: [.. PdfBytes, .. "tampered"u8.ToArray()]);
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("pending", await StatusAsync(id));
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_failed" && a.Detail.StartsWith("checksum_mismatch"));
    }

    [Fact]
    public async Task A_document_with_no_stored_checksum_cannot_be_cleared()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(checksum: "");
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("pending", await StatusAsync(id));
        Assert.Contains(await AuditAsync(id), a => a.Action == "document.scan_failed" && a.Detail.StartsWith("checksum_mismatch"));
    }

    [Fact]
    public async Task A_matching_checksum_and_an_OK_from_clamd_is_clean_and_served()
    {
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        await ScanAsync(id);
        var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("clean", await StatusAsync(id));
    }

    [Fact]
    public async Task Two_workers_that_reach_one_pending_file_together_decide_it_once_and_the_loser_is_not_an_error()
    {
        // Two worker instances (a rolling deploy, a second node) scan the same document at the same moment. The database decides once: the row is
        // locked, pending -> terminal only. The loser's verdict is refused as rejected_terminal, which the worker reads as "decided elsewhere".
        // A LATCH decides when the scans overlap: the daemon answers neither until BOTH have sent their whole file, so the two verdicts really are in flight together.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clamd = new FakeClamd { ReplyText = "stream: OK", ReplyGate = gate };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync();

        var running = Enumerable.Range(0, 2).Select(_ => Task.Run(() => ScanAsync(id))).ToList();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Volatile.Read(ref clamd.AtGate) < 2 && DateTime.UtcNow < until) await Task.Delay(10);
        Assert.Equal(2, Volatile.Read(ref clamd.AtGate));
        gate.SetResult();
        var passes = await Task.WhenAll(running);

        Assert.Equal("clean", await StatusAsync(id));
        Assert.Equal(1, passes.Sum(p => p.Clean));                                  // one worker's verdict applied ...
        Assert.Equal(1, passes.Sum(p => p.LostRace));                               // ... the other found it already decided
        var audit = await AuditAsync(id);
        Assert.Equal(1, audit.Count(a => a.Action == "document.scan_status_set"));
        Assert.Equal(1, audit.Count(a => a.Action == "document.scan_status_rejected" && a.Outcome == "rejected_terminal"));
    }

    // ---- W2.2 round 3, database 9: a scan that keeps failing is audited once, then given up on ----------------------------------------------------------------

    private ScanFailureLedger Ledger => fx.Scanner.Services.GetRequiredService<ScanFailureLedger>();

    [Fact]
    public async Task A_scan_that_cannot_run_is_audited_once_however_often_the_file_is_asked_for()
    {
        UseClamd(FakeClamd.ClosedEndpoint());
        var id = await NewDocumentAsync();
        var (client, cookie) = await StaffAsync(fx.LakeViewer);

        for (var i = 0; i < 4; i++)
        {
            await ScanAsync(id);                                                     // four passes of the worker (and four requests for the file)
            var response = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.Equal(1, (await AuditAsync(id)).Count(a => a.Action == "document.scan_failed"));
        Assert.Equal("pending", await StatusAsync(id));
    }

    [Fact]
    public async Task After_five_DETERMINISTIC_failures_the_document_is_given_up_on_as_skipped_and_audited_as_such()
    {
        // A file that is not the file that was stored will never become scannable: five attempts are enough to be sure, and then it is 'skipped' (not
        // checked, never released). The ledger's clock moves two hours a step, past the growing pause between attempts.
        using var clamd = new FakeClamd { ReplyText = "stream: OK" };
        UseClamd(clamd.Endpoint);
        var id = await NewDocumentAsync(content: [.. PdfBytes, .. "swapped"u8.ToArray()]);
        var (client, cookie) = await StaffAsync(fx.LakeViewer);
        var clock = DateTime.UtcNow;
        var before = Ledger.Clock;
        Ledger.Clock = () => clock;
        try
        {
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                await ScanAsync(id);
                clock = clock.AddHours(2);
            }

            Assert.Equal("skipped", await StatusAsync(id));
            var audit = await AuditAsync(id);
            Assert.Equal(5, audit.Count(a => a.Action == "document.scan_failed"));
            Assert.Contains(audit, a => a.Action == "document.scan_status_set" && a.Detail.StartsWith("scan_unavailable: gave up after 5"));
            var after = await SendAsync(client, cookie, HttpMethod.Get, $"/api/staff/documents/{id}/download");
            Assert.Equal(HttpStatusCode.Forbidden, after.StatusCode);
            Assert.Contains("was not checked", await after.Content.ReadAsStringAsync());
        }
        finally { Ledger.Clock = before; }
    }

    [Fact]
    public async Task A_clamd_outage_never_gives_a_document_up_however_many_attempts_it_stays_pending()
    {
        // The outage is not the document's fault: eight attempts spread over a day, and it is still pending (and will be scanned when clamd is back).
        UseClamd(FakeClamd.ClosedEndpoint());
        var id = await NewDocumentAsync();
        var clock = DateTime.UtcNow;
        var before = Ledger.Clock;
        Ledger.Clock = () => clock;
        try
        {
            for (var attempt = 1; attempt <= 8; attempt++)
            {
                var pass = await ScanAsync(id);
                Assert.Equal(1, pass.Examined);
                clock = clock.AddHours(3);                                        // past even the longest pause
            }

            Assert.Equal("pending", await StatusAsync(id));
            Assert.DoesNotContain(await AuditAsync(id), a => a.Action == "document.scan_status_set");
            using var clamd = new FakeClamd { ReplyText = "stream: OK" };          // clamd comes back
            UseClamd(clamd.Endpoint);
            await ScanAsync(id);
            Assert.Equal("clean", await StatusAsync(id));
        }
        finally { Ledger.Clock = before; }
    }

    [Fact]
    public async Task Asking_for_a_scan_of_a_skipped_document_says_it_was_not_checked_not_that_it_was()
    {
        var id = await NewDocumentAsync(status: "skipped");
        var (client, cookie) = await StaffAsync(fx.LakeReviewer);

        var response = await SendAsync(client, cookie, HttpMethod.Post, $"/api/staff/documents/{id}/scan");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("scan_already_decided", body);
        Assert.Contains("was not checked", body);
        Assert.DoesNotContain("has already been checked", body);
    }
}
