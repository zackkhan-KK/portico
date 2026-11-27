// Integration tests for the staff review queue (W4.1):
//   GET   /api/staff/submissions        keyset list, status/form filters, submission.read per record
//   GET   /api/staff/submissions/{id}   detail, submission.read, 404 for another tenant
//   PATCH /api/staff/submissions/{id}   decision: transition table, If-Match, audit before/after
//
// Declared choices these tests pin:
//   illegal transition -> 409 invalid_transition
//   stale If-Match     -> 412 precondition_failed (missing header -> 428 precondition_required)
//   unknown body field -> 400 unknown_field
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class StaffSubmissionsTests(PorticoFixture fx)
{
    private const string Path = "/api/staff/submissions";
    private static readonly Guid Missing = Guid.Parse("00000000-0000-4000-8000-000000000000");

    // ---- authentication and tenant isolation ---------------------------------------------------

    [Theory]
    [InlineData("GET", Path)]
    [InlineData("GET", Path + "/00000000-0000-4000-8000-000000000000")]
    [InlineData("PATCH", Path + "/00000000-0000-4000-8000-000000000000")]
    public async Task Request_with_no_session_gets_401(string method, string path)
    {
        var response = await Send(fx.ClientFor("lakeforest"), new HttpMethod(method), path, cookie: null, body: """{"status":"in_review"}""");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthenticated", await StaffBusinessesTests.ErrorCode(response));
    }

    [Fact]
    public async Task A_cross_tenant_id_gets_404_identical_to_an_id_that_does_not_exist()
    {
        var other = await NewSubmission(fx.OtherCityId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var cross = await StaffLogin.GetAsync(client, $"{Path}/{other}", cookie);
        var absent = await StaffLogin.GetAsync(client, $"{Path}/{Missing}", cookie);

        Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        Assert.Equal("not_found", await StaffBusinessesTests.ErrorCode(cross));
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal(await absent.Content.ReadAsStringAsync(), await cross.Content.ReadAsStringAsync());   // no existence oracle
        Assert.Equal(0, await ReadAuditCount(other));
    }

    [Fact]
    public async Task A_cross_tenant_PATCH_gets_404_and_changes_nothing()
    {
        var other = await NewSubmission(fx.OtherCityId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, other, """{"status":"accepted"}""", ifMatch: "\"1\"");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(other));
    }

    [Fact]
    public async Task The_list_shows_only_this_tenants_submissions()
    {
        var mine = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var theirs = await NewSubmission(fx.OtherCityId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var ids = (await Json(await StaffLogin.GetAsync(client, Path + "?limit=100", cookie)))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

        Assert.Contains(mine, ids);
        Assert.DoesNotContain(theirs, ids);
    }

    // ---- authorisation -------------------------------------------------------------------------

    [Fact]
    public async Task A_viewer_can_read_but_a_viewer_PATCH_gets_403_and_changes_nothing()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);
        var etag = await ETagOf(client, cookie, id);

        var response = await Patch(client, cookie, id, """{"status":"accepted"}""", etag);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("forbidden", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
        Assert.Equal(0, await DecidedAuditCount(id));
    }

    // ---- the decision --------------------------------------------------------------------------

    [Fact]
    public async Task A_reviewer_PATCH_gets_200_sets_reviewer_fields_and_audits_before_and_after()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var etag = await ETagOf(client, cookie, id);

        var response = await Patch(client, cookie, id, """{"status":"accepted","note":"Lease on file."}""", etag);

        var body = await Json(response);
        Assert.Equal("accepted", body.GetProperty("status").GetString());
        Assert.Equal(fx.LakeReviewer.Id, body.GetProperty("reviewed_by").GetGuid());
        Assert.NotEqual(etag, response.Headers.ETag!.Tag);   // the version moved

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync("select status, reviewed_by, reviewed_at from submission where id = @id", new { id });
        Assert.Equal("accepted", (string)row.status);
        Assert.Equal(fx.LakeReviewer.Id, (Guid)row.reviewed_by);
        Assert.NotNull(row.reviewed_at);

        var audit = (await db.QueryAsync("""
            select tenant_id, actor_type, actor_id, entity_type,
                   before->>'status' as before_status, before->>'reviewed_by' as before_by,
                   after->>'status' as after_status, after->>'reviewed_by' as after_by
            from audit_event where action = 'submission.decided' and entity_id = @id
            """, new { id })).ToList();
        var a = Assert.Single(audit);
        Assert.Equal(fx.LakeForestId, (Guid)a.tenant_id);
        Assert.Equal("staff", (string)a.actor_type);
        Assert.Equal(fx.LakeReviewer.Id, (Guid)a.actor_id);
        Assert.Equal("submission", (string)a.entity_type);
        Assert.Equal("submitted", (string)a.before_status);
        Assert.Null((string?)a.before_by);
        Assert.Equal("accepted", (string)a.after_status);
        Assert.Equal(fx.LakeReviewer.Id.ToString(), (string)a.after_by);

        var note = (await db.QueryAsync("select author_id, body, visibility, tenant_id from submission_note where submission_id = @id", new { id })).Single();
        Assert.Equal("Lease on file.", (string)note.body);
        Assert.Equal("internal", (string)note.visibility);
        Assert.Equal(fx.LakeReviewer.Id, (Guid)note.author_id);
        Assert.Equal(fx.LakeForestId, (Guid)note.tenant_id);
    }

    [Theory]
    [InlineData("in_review")]
    [InlineData("needs_info")]
    public async Task A_working_status_does_not_set_reviewed_by_or_reviewed_at(string status)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, $$"""{"status":"{{status}}"}""", await ETagOf(client, cookie, id));

        var body = await Json(response);
        Assert.Equal(status, body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("reviewed_by").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("reviewed_at").ValueKind);

        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync("select reviewed_by, reviewed_at from submission where id = @id", new { id });
        Assert.Null((Guid?)row.reviewed_by);
        Assert.Null((DateTime?)row.reviewed_at);
        var audit = await db.QuerySingleAsync("select after->>'reviewed_by' as by, after->>'status' as status from audit_event where action = 'submission.decided' and entity_id = @id", new { id });
        Assert.Null((string?)audit.by);
        Assert.Equal(status, (string)audit.status);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("declined")]
    public async Task A_final_decision_sets_reviewed_by_and_reviewed_at(string status)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration", status: "in_review");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var body = await Json(await Patch(client, cookie, id, $$"""{"status":"{{status}}"}""", await ETagOf(client, cookie, id)));

        Assert.Equal(fx.LakeReviewer.Id, body.GetProperty("reviewed_by").GetGuid());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("reviewed_at").ValueKind);
        await using var db = await fx.OpenPrivilegedAsync();
        var row = await db.QuerySingleAsync("select reviewed_by, reviewed_at from submission where id = @id", new { id });
        Assert.Equal(fx.LakeReviewer.Id, (Guid)row.reviewed_by);
        Assert.NotNull(row.reviewed_at);
    }

    [Fact]
    public async Task A_decision_without_a_note_writes_no_note()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, """{"status":"in_review"}""", await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select count(*) from submission_note where submission_id = @id", new { id }));
    }

    [Fact]
    public async Task If_the_audit_insert_fails_no_decision_persists()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var etag = await ETagOf(client, cookie, id);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await Patch(client, cookie, id, """{"status":"accepted","note":"approved"}""", etag);
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal("internal_error", await StaffBusinessesTests.ErrorCode(response));
            Assert.DoesNotContain("audit_event", text);   // no database detail leaks
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }

        var row = await db.QuerySingleAsync("select status, reviewed_by, reviewed_at from submission where id = @id", new { id });
        Assert.Equal("submitted", (string)row.status);
        Assert.Null((Guid?)row.reviewed_by);
        Assert.Null((DateTime?)row.reviewed_at);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select count(*) from submission_note where submission_id = @id", new { id }));
    }

    [Fact]
    public async Task If_the_audit_insert_fails_a_detail_read_returns_no_data()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie);
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain(id.ToString(), text);
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }
    }

    [Theory]
    [InlineData("submitted", "submitted")]
    [InlineData("in_review", "in_review")]
    [InlineData("in_review", "submitted")]
    [InlineData("needs_info", "submitted")]
    [InlineData("accepted", "in_review")]
    [InlineData("accepted", "declined")]
    [InlineData("declined", "accepted")]
    [InlineData("declined", "in_review")]
    public async Task An_illegal_transition_gets_409_and_changes_nothing(string from, string to)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration", status: from);
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, $$"""{"status":"{{to}}","note":"x"}""", await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("invalid_transition", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal(from, await StatusOf(id));
        Assert.Equal(0, await DecidedAuditCount(id));
        Assert.Equal(0, await NoteCount(id));   // the note on a refused decision is not kept
    }

    [Theory]
    [InlineData("submitted", "in_review")]
    [InlineData("submitted", "needs_info")]
    [InlineData("submitted", "accepted")]
    [InlineData("submitted", "declined")]
    [InlineData("in_review", "needs_info")]
    [InlineData("in_review", "accepted")]
    [InlineData("in_review", "declined")]
    [InlineData("needs_info", "in_review")]
    [InlineData("needs_info", "accepted")]
    [InlineData("needs_info", "declined")]
    public async Task Every_legal_transition_is_accepted(string from, string to)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration", status: from);
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, $$"""{"status":"{{to}}"}""", await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(to, await StatusOf(id));
    }

    [Fact]
    public async Task A_stale_version_gets_412_and_the_second_writer_changes_nothing()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var stale = await ETagOf(client, cookie, id);

        Assert.Equal(HttpStatusCode.OK, (await Patch(client, cookie, id, """{"status":"in_review"}""", stale)).StatusCode);
        var lost = await Patch(client, cookie, id, """{"status":"declined","note":"lost update"}""", stale);

        Assert.Equal(HttpStatusCode.PreconditionFailed, lost.StatusCode);
        Assert.Equal("precondition_failed", await StaffBusinessesTests.ErrorCode(lost));
        Assert.Equal("in_review", await StatusOf(id));
        Assert.Equal(1, await DecidedAuditCount(id));
        Assert.Equal(0, await NoteCount(id));   // the lost update's note is not kept
    }

    [Fact]
    public async Task A_decision_waits_on_the_row_lock_then_sees_the_new_version_and_gets_412()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var etag = await ETagOf(client, cookie, id);

        // Someone else holds the row. Without SELECT ... FOR UPDATE in the decision, it would read the
        // old version at once, pass the check, and only its UPDATE would wait; it would then overwrite.
        await using var other = await fx.OpenPrivilegedAsync();
        await using var tx = await other.BeginTransactionAsync();
        await other.ExecuteAsync("select 1 from submission where id = @id for update", new { id }, tx);

        var decision = Patch(client, cookie, id, """{"status":"declined","note":"loser"}""", etag);
        var first = await Task.WhenAny(decision, Task.Delay(500));
        Assert.False(ReferenceEquals(first, decision), "the decision must still be waiting on the row lock");

        await other.ExecuteAsync("update submission set status = status where id = @id", new { id }, tx);   // new xmin
        await tx.CommitAsync();

        var response = await decision.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        Assert.Equal("precondition_failed", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
        Assert.Equal(0, await DecidedAuditCount(id));
        Assert.Equal(0, await NoteCount(id));   // the loser wrote no note
    }

    [Fact]
    public async Task Two_simultaneous_decisions_on_one_version_let_exactly_one_win()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var etag = await ETagOf(client, cookie, id);

        var results = await Task.WhenAll(
            Patch(client, cookie, id, """{"status":"accepted","note":"a"}""", etag),
            Patch(client, cookie, id, """{"status":"declined","note":"b"}""", etag));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.PreconditionFailed], results.Select(r => r.StatusCode).Order());
        Assert.Equal(1, await DecidedAuditCount(id));
        Assert.Equal(1, await NoteCount(id));
    }

    [Fact]
    public async Task A_PATCH_without_If_Match_gets_428()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, """{"status":"in_review"}""", ifMatch: null);

        Assert.Equal(HttpStatusCode.PreconditionRequired, response.StatusCode);
        Assert.Equal("precondition_required", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Theory]
    [InlineData("""{"status":"in_review","assigned_to":"00000000-0000-4000-8000-000000000001"}""", "assigned_to")]
    [InlineData("""{"status":"in_review","reviewed_by":"00000000-0000-4000-8000-000000000001"}""", "reviewed_by")]
    [InlineData("""{"status":"in_review","tenant_id":"00000000-0000-4000-8000-000000000001"}""", "tenant_id")]
    [InlineData("""{"status":"in_review","Note":"case differs"}""", "Note")]
    public async Task An_unknown_field_gets_400_and_is_never_silently_stripped(string body, string field)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, body, await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error");
        Assert.Equal("unknown_field", error.GetProperty("code").GetString());
        // the API serialises dictionary keys snake_case, like every other body
        Assert.True(error.GetProperty("fields").TryGetProperty(JsonNamingPolicy.SnakeCaseLower.ConvertName(field), out _));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Theory]
    [InlineData("""{}""", "validation_failed")]
    [InlineData("""{"note":"no status"}""", "validation_failed")]
    [InlineData("""{"status":"submitted_again"}""", "validation_failed")]
    [InlineData("""{"status":7}""", "validation_failed")]
    [InlineData("""{"status":"in_review","note":"   "}""", "validation_failed")]
    [InlineData("""{"status":"in_review","note":5}""", "validation_failed")]
    [InlineData("""[]""", "invalid_body")]
    [InlineData("""not json""", "invalid_body")]
    [InlineData("""{"status":"in_review","status":"accepted"}""", "invalid_body")]
    public async Task A_malformed_decision_gets_400_with_a_stable_code(string body, string code)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, body, await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Theory]
    [InlineData("*")]                // If-Match: * is not supported; the version must be named
    [InlineData("abc")]
    [InlineData("\"abc\"")]
    [InlineData("\"\"")]
    [InlineData("\"-1\"")]
    [InlineData("\"4294967296\"")]
    public async Task An_If_Match_this_API_did_not_issue_gets_400_invalid_if_match(string ifMatch)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, """{"status":"in_review"}""", ifMatch);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_if_match", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Fact]
    public async Task A_body_over_16_KB_gets_400_invalid_body()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var etag = await ETagOf(client, cookie, id);
        var body = JsonSerializer.Serialize(new { status = "in_review", note = new string('x', 16 * 1024 + 1) });

        var response = await Patch(client, cookie, id, body, etag);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_body", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
        Assert.Equal(0, await NoteCount(id));
    }

    [Fact]
    public async Task A_NUL_in_the_note_gets_400_validation_failed_not_a_500()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        // The backslash-u escape reaches the server as text; Postgres text cannot hold the character it decodes to.
        var response = await Patch(client, cookie, id, """{"status":"in_review","note":"before\u0000after"}""", await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
        Assert.Equal(0, await NoteCount(id));
    }

    [Theory]
    [InlineData("""{"status":"in_review","note":"\ud800"}""")]         // lone high surrogate
    [InlineData("""{"status":"in_review","note":"\udc00x"}""")]        // lone low surrogate
    [InlineData("""{"status":"in_review","\ud800":"x"}""")]            // in a member name
    public async Task A_lone_surrogate_gets_400_invalid_body_not_a_500(string body)
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id, body, await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_body", await StaffBusinessesTests.ErrorCode(response));
        Assert.Equal("submitted", await StatusOf(id));
    }

    [Fact]
    public async Task An_over_long_note_gets_400()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var response = await Patch(client, cookie, id,
            JsonSerializer.Serialize(new { status = "in_review", note = new string('x', 2001) }), await ETagOf(client, cookie, id));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await StaffBusinessesTests.ErrorCode(response));
    }

    [Fact]
    public async Task A_non_guid_id_gets_404_with_the_error_envelope()
    {
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeReviewer);

        var get = await StaffLogin.GetAsync(client, $"{Path}/not-a-guid", cookie);
        var patch = await Send(client, HttpMethod.Patch, $"{Path}/not-a-guid", cookie, """{"status":"in_review"}""", "\"1\"");

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal("not_found", await StaffBusinessesTests.ErrorCode(get));
        Assert.Equal(HttpStatusCode.NotFound, patch.StatusCode);
        Assert.Equal("not_found", await StaffBusinessesTests.ErrorCode(patch));
    }

    // ---- detail --------------------------------------------------------------------------------

    [Fact]
    public async Task Detail_returns_data_form_key_version_and_document_metadata_but_never_storage_details()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration", data: """{"legal_name":"Acme Widgets","employees":3}""");
        var docId = await NewDocument(fx.LakeForestId, id, "lease.pdf");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var response = await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie);
        var text = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(text).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.ETag);
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal("submitted", body.GetProperty("status").GetString());
        Assert.Equal("commercial_registration", body.GetProperty("form_key").GetString());
        Assert.Equal(1, body.GetProperty("form_version").GetInt32());
        Assert.Equal("Acme Widgets", body.GetProperty("data").GetProperty("legal_name").GetString());
        Assert.Equal(3, body.GetProperty("data").GetProperty("employees").GetInt32());

        var doc = Assert.Single(body.GetProperty("documents").EnumerateArray());
        Assert.Equal(docId, doc.GetProperty("id").GetGuid());
        Assert.Equal("lease.pdf", doc.GetProperty("filename").GetString());
        Assert.Equal("application/pdf", doc.GetProperty("content_type").GetString());
        Assert.Equal(2048, doc.GetProperty("byte_size").GetInt64());
        Assert.Equal("pending", doc.GetProperty("scan_status").GetString());
        Assert.DoesNotContain("storage_key", text);
        Assert.DoesNotContain("checksum", text);
        Assert.DoesNotContain("tenant_id", text);
    }

    [Fact]
    public async Task Detail_writes_exactly_one_submission_read_audit_row()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        Assert.Equal(HttpStatusCode.OK, (await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie)).StatusCode);

        await using var db = await fx.OpenPrivilegedAsync();
        var rows = (await db.QueryAsync("""
            select tenant_id, actor_type, actor_id, entity_type from audit_event
            where action = 'submission.read' and entity_id = @id
            """, new { id })).ToList();
        var row = Assert.Single(rows);
        Assert.Equal(fx.LakeForestId, (Guid)row.tenant_id);
        Assert.Equal("staff", (string)row.actor_type);
        Assert.Equal(fx.LakeViewer.Id, (Guid)row.actor_id);
        Assert.Equal("submission", (string)row.entity_type);
    }

    // ---- the list ------------------------------------------------------------------------------

    [Fact]
    public async Task The_cursor_walks_every_row_once_in_submitted_at_then_id_order()
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Viewer);

        var seen = new List<(Guid Id, DateTime At)>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = $"{Path}?limit=40" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var page = await Json(await StaffLogin.GetAsync(client, url, cookie));
            foreach (var item in page.GetProperty("items").EnumerateArray())
                seen.Add((item.GetProperty("id").GetGuid(), item.GetProperty("submitted_at").GetDateTime()));
            cursor = page.GetProperty("next_cursor").GetString();
            pages++;
        } while (cursor is not null && pages < 10);

        Assert.Equal(4, pages);   // 40 + 40 + 40 + 10
        Assert.Equal(q.AllIds.Count, seen.Count);
        Assert.Equal(seen.Count, seen.Select(s => s.Id).Distinct().Count());
        Assert.Equal(q.AllIds.Order(), seen.Select(s => s.Id).Order());

        await using var db = await fx.OpenPrivilegedAsync();
        var expected = (await db.QueryAsync<Guid>(
            "select id from submission where tenant_id = @t order by submitted_at desc, id desc", new { t = q.TenantId })).ToList();
        Assert.Equal(expected, seen.Select(s => s.Id).ToList());   // includes the tied timestamps
    }

    [Fact]
    public async Task Limit_defaults_to_50_and_is_capped_at_100()
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Viewer);

        var def = await Json(await StaffLogin.GetAsync(client, Path, cookie));
        var big = await Json(await StaffLogin.GetAsync(client, Path + "?limit=500", cookie));

        Assert.Equal(50, def.GetProperty("items").GetArrayLength());
        Assert.Equal(100, big.GetProperty("items").GetArrayLength());
        Assert.NotEqual(JsonValueKind.Null, big.GetProperty("next_cursor").ValueKind);
    }

    [Fact]
    public async Task A_list_read_writes_exactly_one_submission_read_audit_row_per_record_returned()
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Reviewer);
        var before = await DbNow();

        var ids = (await Json(await StaffLogin.GetAsync(client, Path + "?limit=37", cookie)))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

        await using var db = await fx.OpenPrivilegedAsync();
        var rows = (await db.QueryAsync("""
            select tenant_id, actor_type, actor_id, entity_id, entity_type from audit_event
            where action = 'submission.read' and actor_id = @actor and created_at >= @before
            """, new { actor = q.Reviewer.Id, before })).ToList();

        Assert.Equal(37, ids.Count);
        Assert.Equal(ids.Order(), rows.Select(r => (Guid)r.entity_id).Order());   // one each, none extra
        Assert.All(rows, r =>
        {
            Assert.Equal(q.TenantId, (Guid)r.tenant_id);
            Assert.Equal("staff", (string)r.actor_type);
            Assert.Equal("submission", (string)r.entity_type);
        });
    }

    [Fact]
    public async Task A_list_that_returns_no_rows_writes_no_audit_rows()
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Reviewer);
        var before = await DbNow();

        var none = await Json(await StaffLogin.GetAsync(client, Path + "?status=in_review&form=form_c", cookie));   // form_c exists, holds nothing

        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, none.GetProperty("next_cursor").ValueKind);
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where action = 'submission.read' and actor_id = @a and created_at >= @before",
            new { a = q.Reviewer.Id, before }));
    }

    [Theory]
    [InlineData("submitted", null)]
    [InlineData("in_review", "form_a")]
    [InlineData("needs_info", "form_b")]
    [InlineData(null, "form_b")]
    [InlineData("accepted", "form_a")]
    public async Task The_status_and_form_filters_return_exactly_the_matching_rows(string? status, string? form)
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Viewer);
        var query = string.Join('&', new[] { status is null ? null : $"status={status}", form is null ? null : $"form={form}", "limit=100" }.Where(x => x is not null));

        var items = (await Json(await StaffLogin.GetAsync(client, $"{Path}?{query}", cookie))).GetProperty("items").EnumerateArray().ToList();

        await using var db = await fx.OpenPrivilegedAsync();
        var expected = await db.ExecuteScalarAsync<int>("""
            select least(100, count(*)) from submission s join form_definition f on f.id = s.form_definition_id
            where s.tenant_id = @t and (@status::text is null or s.status = @status) and (@form::text is null or f.key = @form)
            """, new { t = q.TenantId, status, form });
        Assert.True(expected > 0, "fixture must have rows for this filter");
        Assert.Equal(expected, items.Count);
        Assert.All(items, i =>
        {
            if (status is not null) Assert.Equal(status, i.GetProperty("status").GetString());
            if (form is not null) Assert.Equal(form, i.GetProperty("form_key").GetString());
        });
    }

    [Theory]
    [InlineData("?cursor=not-a-cursor", "invalid_cursor")]
    [InlineData("?limit=0", "invalid_limit")]
    [InlineData("?limit=abc", "invalid_limit")]
    [InlineData("?status=approved", "invalid_status")]
    [InlineData("?status=IN_REVIEW", "invalid_status")]
    [InlineData("?status=submitted'%20or%20'1'='1", "invalid_status")]
    [InlineData("?form=no_such_form", "invalid_form")]
    [InlineData("?form=commercial_registration", "invalid_form")]   // another tenant's form key is unknown here
    public async Task Bad_query_parameters_get_400(string query, string code)
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Viewer);

        var response = await StaffLogin.GetAsync(client, Path + query, cookie);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, await StaffBusinessesTests.ErrorCode(response));
    }

    [Theory]
    [InlineData("?statuss=in_review", "statuss")]               // a typo must not silently widen an audited read
    [InlineData("?status=in_review&tenant_id=x", "tenant_id")]
    [InlineData("?limit=5&Limit=6", null)]                      // names are case-sensitive
    [InlineData("?page=2", "page")]
    public async Task An_unknown_query_parameter_gets_400_and_reads_and_audits_nothing(string query, string? name)
    {
        var q = await Queue();
        var client = fx.ClientFor("queuecity");
        var cookie = await StaffLogin.SignInAsync(client, q.Reviewer);
        var before = await DbNow();

        var response = await StaffLogin.GetAsync(client, Path + query, cookie);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error");
        Assert.Equal("unknown_parameter", error.GetProperty("code").GetString());
        if (name is not null) Assert.True(error.GetProperty("fields").TryGetProperty(name, out _));
        await using var db = await fx.OpenPrivilegedAsync();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where action = 'submission.read' and actor_id = @a and created_at >= @before",
            new { a = q.Reviewer.Id, before }));
    }

    [Fact]
    public async Task If_the_audit_insert_fails_the_list_fails_and_returns_no_data()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var cookie = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        await using var db = await fx.OpenPrivilegedAsync();
        await db.ExecuteAsync("revoke insert on audit_event from portico_app");
        try
        {
            var response = await StaffLogin.GetAsync(client, Path, cookie);
            var text = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain(id.ToString(), text);
        }
        finally
        {
            await db.ExecuteAsync("grant insert on audit_event to portico_app");
        }
    }

    [Fact]
    public async Task Every_staff_response_is_no_store_and_varies_on_cookie()
    {
        var id = await NewSubmission(fx.LakeForestId, "commercial_registration");
        var client = fx.ClientFor("lakeforest");
        var reviewer = await StaffLogin.SignInAsync(client, fx.LakeReviewer);
        var viewer = await StaffLogin.SignInAsync(client, fx.LakeViewer);

        var list = await StaffLogin.GetAsync(client, Path, reviewer);
        var detail = await StaffLogin.GetAsync(client, $"{Path}/{id}", reviewer);
        var patch = await Patch(client, reviewer, id, """{"status":"in_review"}""", detail.Headers.ETag!.Tag);
        var denied = await Patch(client, viewer, id, """{"status":"accepted"}""", "\"1\"");
        var missing = await StaffLogin.GetAsync(client, $"{Path}/{Missing}", reviewer);

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        foreach (var response in new[] { list, detail, patch, denied, missing })
        {
            Assert.Equal("no-store", string.Join(", ", response.Headers.GetValues("Cache-Control")));
            Assert.Equal("Cookie", string.Join(", ", response.Headers.GetValues("Vary")));
        }
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static async Task<HttpResponseMessage> Patch(HttpClient client, string cookie, Guid id, string body, string? ifMatch) =>
        await Send(client, HttpMethod.Patch, $"{Path}/{id}", cookie, body, ifMatch);

    private static async Task<HttpResponseMessage> Send(
        HttpClient client, HttpMethod method, string path, string? cookie, string? body = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task<string> ETagOf(HttpClient client, string cookie, Guid id)
    {
        var response = await StaffLogin.GetAsync(client, $"{Path}/{id}", cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private async Task<Guid> NewSubmission(Guid tenantId, string formKey, string status = "submitted", string data = "{}")
    {
        // The shared fixture defines forms for one tenant only. Without a definition the insert below selects no row and,
        // unchecked, every cross-tenant test would be asserting about Guid.Empty: the one idempotent fixture helper makes sure it is there.
        await fx.EnsureFormDefinitionAsync(tenantId, formKey);
        await using var db = await fx.OpenPrivilegedAsync();
        // The shared fixture gives only lakeforest a form. Give any other tenant the same one, once, so a
        // cross-tenant id is a real row and not an empty insert.
        await db.ExecuteAsync("""
            insert into form_definition (tenant_id, key, version, title, schema, is_active)
            values (@tenantId, @formKey, 1, @formKey, '{"fields":[]}', true)
            on conflict do nothing
            """, new { tenantId, formKey });
        var id = await db.ExecuteScalarAsync<Guid?>("""
            insert into submission (tenant_id, form_definition_id, form_version, data, status, submitter_email)
            select f.tenant_id, f.id, f.version, @data::jsonb, @status, 'submitter@example.test'
            from form_definition f where f.tenant_id = @tenantId and f.key = @formKey and f.is_active
            returning id
            """, new { tenantId, formKey, status, data });
        return id ?? throw new InvalidOperationException($"No submission was created for tenant {tenantId}, form {formKey}.");
    }

    private async Task<Guid> NewDocument(Guid tenantId, Guid submissionId, string filename)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<Guid>("""
            insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum)
            values (@tenantId, @submissionId, @filename, 'application/pdf', 2048, 'tests/' || gen_random_uuid()::text, repeat('a', 64))
            returning id
            """, new { tenantId, submissionId, filename });
    }

    private async Task<string> StatusOf(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<string>("select status from submission where id = @id", new { id }) ?? "";
    }

    private async Task<int> NoteCount(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<int>("select count(*) from submission_note where submission_id = @id", new { id });
    }

    private async Task<int> DecidedAuditCount(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'submission.decided' and entity_id = @id", new { id });
    }

    private async Task<int> ReadAuditCount(Guid id)
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return await db.ExecuteScalarAsync<int>("select count(*) from audit_event where action = 'submission.read' and entity_id = @id", new { id });
    }

    private async Task<DateTime> DbNow()
    {
        await using var db = await fx.OpenPrivilegedAsync();
        return (await db.ExecuteScalarAsync<DateTime>("select clock_timestamp() - interval '100 milliseconds'"));
    }

    // ---- a tenant with a queue worth paging ----------------------------------------------------

    private sealed record QueueSeed(Guid TenantId, StaffSeed Viewer, StaffSeed Reviewer, IReadOnlyList<Guid> AllIds);

    private static readonly SemaphoreSlim QueueGate = new(1, 1);
    private static QueueSeed? _queue;

    /// <summary>
    /// Tenant 'queuecity': 130 submissions over two forms and all five statuses, with timestamps
    /// that collide in groups of five so the (submitted_at, id) tie-break is exercised. Built once.
    /// Staff here are dedicated to these tests so their audit rows can be counted exactly.
    /// </summary>
    private async Task<QueueSeed> Queue()
    {
        await QueueGate.WaitAsync();
        try
        {
            return _queue ??= await BuildQueue();
        }
        finally
        {
            QueueGate.Release();
        }
    }

    private async Task<QueueSeed> BuildQueue()
    {
        Guid tenant;
        await using (var db = await fx.OpenPrivilegedAsync())
        {
            tenant = await db.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values ('queuecity', 'City of Queue') returning id");
            await db.ExecuteAsync("""
                insert into form_definition (tenant_id, key, version, title, schema, is_active)
                values (@t, 'form_a', 1, 'Form A', '{"fields":[]}', true),
                       (@t, 'form_b', 1, 'Form B', '{"fields":[]}', true),
                       (@t, 'form_c', 1, 'Form C', '{"fields":[]}', true)
                """, new { t = tenant });
            await db.ExecuteAsync("""
                insert into submission (tenant_id, form_definition_id, form_version, data, status, submitted_at)
                select @t,
                       (select id from form_definition where tenant_id = @t and key = case when g % 2 = 0 then 'form_a' else 'form_b' end),
                       1, '{}'::jsonb,
                       (array['submitted','in_review','needs_info','accepted','declined'])[1 + (g % 5)],
                       timestamptz '2026-06-01 12:00:00+00' - ((g / 5) || ' minutes')::interval
                from generate_series(1, 130) g
                """, new { t = tenant });
        }

        var hasher = fx.Factory.Services.GetRequiredService<IPasswordHasher>();
        var totp = fx.Factory.Services.GetRequiredService<TotpService>();
        var viewer = await SeedStaff(hasher, totp, tenant, "viewer@queuecity.test", "staff_viewer");
        var reviewer = await SeedStaff(hasher, totp, tenant, "reviewer@queuecity.test", "staff_reviewer");

        await using var read = await fx.OpenPrivilegedAsync();
        var ids = (await read.QueryAsync<Guid>("select id from submission where tenant_id = @t", new { t = tenant })).ToList();
        return new QueueSeed(tenant, viewer, reviewer, ids);
    }

    private async Task<StaffSeed> SeedStaff(IPasswordHasher hasher, TotpService totp, Guid tenantId, string email, string role)
    {
        var secret = totp.GenerateSecret();
        await using var db = await fx.OpenPrivilegedAsync();
        var id = await db.ExecuteScalarAsync<Guid>("""
            insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
            values (@tenantId, @email, @hash, @email, @role, @mfa, now())
            returning id
            """, new { tenantId, email, hash = hasher.Hash(PorticoFixture.StaffPassword), role, mfa = totp.ProtectSecret(secret) });
        return new StaffSeed(id, tenantId, email, secret);
    }
}
