// W4.2 additions to GET /api/staff/submissions/{id}, which the split-view queue UI reads:
//
//   allowed_decisions  the statuses THIS staff member may move THIS submission to right now.
//                      Empty for a viewer and for a decided submission. The UI draws its decision
//                      buttons from this and never holds a copy of the transition table or the role rule.
//   audit              the submission's history: its creation and each decision, oldest first, with who
//                      did it, the status before and after, and the decision note. submission.read rows
//                      are NOT part of it: every view would add itself to the list it shows.
using System.Net;
using System.Text.Json;
using Dapper;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffSubmissionDetailTests(PorticoFixture fx)
{
    private const string Path = "/api/staff/submissions";

    [Fact]
    public async Task A_viewer_is_offered_no_decisions()
    {
        var id = await NewSubmission(fx.LakeForestId, "submitted");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var body = await Detail(client, cookie, id);

        Assert.Equal(0, body.GetProperty("allowed_decisions").GetArrayLength());
    }

    [Theory]
    [InlineData("submitted", new[] { "in_review", "needs_info", "accepted", "declined" })]
    [InlineData("in_review", new[] { "needs_info", "accepted", "declined" })]
    [InlineData("needs_info", new[] { "in_review", "accepted", "declined" })]
    [InlineData("accepted", new string[0])]
    [InlineData("declined", new string[0])]
    public async Task A_reviewer_is_offered_exactly_the_legal_transitions(string status, string[] expected)
    {
        var id = await NewSubmission(fx.LakeForestId, status);
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var body = await Detail(client, cookie, id);

        Assert.Equal(expected, body.GetProperty("allowed_decisions").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task Every_offered_decision_is_one_the_API_then_accepts()
    {
        // The two halves of the contract cannot drift: what the detail offers, the PATCH takes.
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        foreach (var status in new[] { "submitted", "in_review", "needs_info" })
        {
            var offered = (await Detail(client, cookie, await NewSubmission(fx.LakeForestId, status)))
                .GetProperty("allowed_decisions").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.NotEmpty(offered);
            foreach (var target in offered)
            {
                var id = await NewSubmission(fx.LakeForestId, status);
                var etag = (await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie)).Headers.ETag!.Tag;
                using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Path}/{id}")
                {
                    Content = new StringContent($$"""{"status":"{{target}}"}""", System.Text.Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("Cookie", cookie);
                request.Headers.TryAddWithoutValidation("If-Match", etag);
                Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
            }
        }
    }

    [Fact]
    public async Task The_audit_trail_lists_the_creation_and_each_decision_oldest_first_with_who_and_why()
    {
        var id = await NewSubmission(fx.LakeForestId, "submitted");
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            await db.ExecuteAsync("""
                insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, created_at)
                values (@t, 'system', 'submission.created', 'submission', @id, '{"status":"submitted"}'::jsonb, now() - interval '1 hour')
                """, new { t = fx.LakeForestId, id });
        }
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        await Decide(client, cookie, id, """{"status":"needs_info","note":"Please attach the lease."}""");
        await Decide(client, cookie, id, """{"status":"accepted"}""");

        var audit = (await Detail(client, cookie, id)).GetProperty("audit").EnumerateArray().ToList();

        Assert.Equal(3, audit.Count);   // created, decided, decided: the reads of this very test are not listed
        Assert.Equal("submission.created", audit[0].GetProperty("action").GetString());
        Assert.Equal("system", audit[0].GetProperty("actor").GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.Null, audit[0].GetProperty("actor").GetProperty("name").ValueKind);

        Assert.Equal("submission.decided", audit[1].GetProperty("action").GetString());
        Assert.Equal("staff", audit[1].GetProperty("actor").GetProperty("type").GetString());
        Assert.Equal(fx.LakeReviewer.Email, audit[1].GetProperty("actor").GetProperty("name").GetString());   // display_name is the email in the fixture
        Assert.Equal("submitted", audit[1].GetProperty("from_status").GetString());
        Assert.Equal("needs_info", audit[1].GetProperty("to_status").GetString());
        Assert.Equal("Please attach the lease.", audit[1].GetProperty("note").GetString());

        Assert.Equal("needs_info", audit[2].GetProperty("from_status").GetString());
        Assert.Equal("accepted", audit[2].GetProperty("to_status").GetString());
        Assert.Equal(JsonValueKind.Null, audit[2].GetProperty("note").ValueKind);

        var times = audit.Select(a => a.GetProperty("at").GetDateTime()).ToList();
        Assert.Equal(times.Order(), times);
    }

    [Fact]
    public async Task The_audit_trail_holds_only_this_submissions_events()
    {
        var mine = await NewSubmission(fx.LakeForestId, "submitted");
        var theirs = await NewSubmission(fx.LakeForestId, "submitted");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        await Decide(client, cookie, theirs, """{"status":"declined"}""");

        var audit = (await Detail(client, cookie, mine)).GetProperty("audit");

        Assert.Equal(0, audit.GetArrayLength());
    }

    [Fact]
    public async Task A_submission_with_no_recorded_events_has_an_empty_audit_array_not_a_missing_one()
    {
        var id = await NewSubmission(fx.LakeForestId, "submitted");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var body = await Detail(client, cookie, id);

        Assert.Equal(JsonValueKind.Array, body.GetProperty("audit").ValueKind);
        Assert.Equal(0, body.GetProperty("audit").GetArrayLength());
    }

    private static async Task<JsonElement> Detail(HttpClient client, string cookie, Guid id)
    {
        var response = await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static async Task Decide(HttpClient client, string cookie, Guid id, string body)
    {
        var etag = (await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie)).Headers.ETag!.Tag;
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"{Path}/{id}")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Cookie", cookie);
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        var response = await client.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<Guid> NewSubmission(Guid tenantId, string status)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status)
            select f.tenant_id, f.id, f.version, '{}'::jsonb, @status
            from form_definition f where f.tenant_id = @tenantId and f.key = 'commercial_registration' and f.is_active
            returning id
            """, new { tenantId, status });
        Assert.NotEqual(Guid.Empty, id);
        return id;
    }
}
