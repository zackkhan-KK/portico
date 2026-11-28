// The demo profile of tests/E2eProvision (`--profile demo`, DemoProfile.cs): it provisions, it creates what docs/design/demo-walkthrough.md
// needs for flows 1 to 6, it is synthetic and reserved-domain only, and a second run adds nothing.
//
// The provisioning code under test is the very file the tool runs (compiled into this project, see the csproj). What is NOT run here is the
// tool's guard (loopback host and the database marker): that is Program.cs, unchanged, and bin/demo-seed-proof.sh runs the whole tool,
// refusal included.
//
// The database is the real migrations plus the real db/seed/001_lakeforest.sql, in a database of its own inside the fixture's container
// (the fixture's 'lakeforest' is a test fixture with an empty form schema, not the product seed).
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;
using Portico.E2eProvision;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class DemoProfileTests(PorticoFixture fx)
{
    private const string DatabaseName = "portico_demo_seed_t";

    private sealed record Provisioned(string ConnectionString, DemoResult First, DemoResult Second, Snapshot AfterFirst, Snapshot AfterSecond, TotpService Totp, IPasswordHasher Hasher);

    private sealed record Snapshot(int Tenants, int Staff, int Accounts, int Businesses, int Submissions, int Notes, int Audit, int Forms);

    // One database and two runs for the whole class (migrations take seconds); each test reads what it needs.
    private static Task<Provisioned>? _run;
    private static readonly object Gate = new();

    private Task<Provisioned> Run()
    {
        lock (Gate) return _run ??= ProvisionTwiceAsync();
    }

    private async Task<Provisioned> ProvisionTwiceAsync()
    {
        var cs = await DemoDb.CreateAsync(fx, DatabaseName);
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();

        var keys = Directory.CreateTempSubdirectory("portico-demo-keys-");
        var protection = DataProtectionProvider.Create(keys, o => o.SetApplicationName("portico"));
        var hasher = new Argon2idPasswordHasher();
        var totp = new TotpService(protection);

        var first = await DemoProfile.RunAsync(conn, hasher, totp);
        var afterFirst = await TakeAsync(conn);
        var second = await DemoProfile.RunAsync(conn, hasher, totp);
        var afterSecond = await TakeAsync(conn);
        return new Provisioned(cs, first, second, afterFirst, afterSecond, totp, hasher);
    }

    private static Task<Snapshot> TakeAsync(NpgsqlConnection c) => c.QuerySingleAsync<Snapshot>("""
        select (select count(*) from tenant)::int            as Tenants,
               (select count(*) from staff_user)::int        as Staff,
               (select count(*) from business_account)::int  as Accounts,
               (select count(*) from business)::int          as Businesses,
               (select count(*) from submission)::int        as Submissions,
               (select count(*) from submission_note)::int   as Notes,
               (select count(*) from audit_event)::int       as Audit,
               (select count(*) from form_definition)::int   as Forms
        """);

    private static async Task<NpgsqlConnection> OpenAsync(Provisioned p)
    {
        var c = new NpgsqlConnection(p.ConnectionString);
        await c.OpenAsync();
        return c;
    }

    [Fact]
    public async Task It_provisions_a_fictional_city_with_an_admin_a_reviewer_and_a_viewer_who_can_sign_in()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var tenant = await c.QuerySingleAsync<(string Slug, string Name, string Title, string Email)>(
            "select slug, name, branding->>'portal_title', branding->>'support_email' from tenant where id = @id", new { id = p.First.TenantId });
        Assert.Equal(("larkmoor", "City of Larkmoor", "Larkmoor Business Registration", "economicdevelopment@larkmoor.example.org"), tenant);

        var roles = (await c.QueryAsync<(string Email, string Role, string Hash, string? Mfa, bool Enrolled, string Status)>(
                "select email::text, role, password_hash, mfa_secret, mfa_enrolled_at is not null, status from staff_user where tenant_id = @id order by role", new { id = p.First.TenantId }))
            .ToList();
        Assert.Equal(["staff_admin", "staff_reviewer", "staff_viewer"], roles.Select(r => r.Role));
        Assert.All(roles, r => { Assert.True(r.Enrolled); Assert.Equal("active", r.Status); });

        // What is printed is what the app accepts: the password verifies against the stored hash, the TOTP secret reads back from the stored protected value.
        foreach (var cred in p.Second.Staff)
        {
            var row = roles.Single(r => r.Email == cred.Email);
            Assert.True(p.Hasher.Verify(cred.Password, row.Hash), $"{cred.Email}: the printed password does not verify");
            Assert.Equal(cred.TotpSecret, p.Totp.UnprotectSecret(row.Mfa!));
        }
        var owner = await c.QuerySingleAsync<(string Hash, string Status)>("select password_hash, status from business_account where tenant_id = @id and email = @e", new { id = p.First.TenantId, e = p.Second.BusinessOwner.Email });
        Assert.True(p.Hasher.Verify(p.Second.BusinessOwner.Password, owner.Hash));
        Assert.Equal("active", owner.Status);
    }

    [Fact]
    public async Task Passwords_are_generated_per_run_never_the_e2e_constants_and_never_stored_in_a_readable_form()
    {
        var p = await Run();
        var all = p.First.Staff.Append(p.First.BusinessOwner).Concat(p.Second.Staff).Append(p.Second.BusinessOwner).ToList();

        Assert.All(all, c => Assert.Matches(@"^[A-HJ-NP-Za-km-z2-9]{5}(-[A-HJ-NP-Za-km-z2-9]{5}){3}$", c.Password));
        Assert.All(all, c => Assert.DoesNotContain("E2e", c.Password, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(all.Count, all.Select(c => c.Password).Distinct().Count()); // nothing repeats, within a run or between the two runs

        // The rows hold an Argon2id hash and a protected secret, not the text.
        await using var c = await OpenAsync(p);
        var stored = string.Join('\n', await c.QueryAsync<string>(
            "select password_hash || ' ' || coalesce(mfa_secret, '') from staff_user union all select password_hash from business_account"));
        Assert.All(all, cred => Assert.DoesNotContain(cred.Password, stored, StringComparison.Ordinal));
        Assert.All(p.Second.Staff, cred => Assert.DoesNotContain(cred.TotpSecret, stored, StringComparison.Ordinal));
    }

    [Fact]
    public async Task It_creates_what_the_walkthrough_needs_with_exact_counts_and_states()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        // Eight businesses: one claimed by its owner, seven that no one has claimed.
        Assert.Equal(8, p.First.Businesses);
        Assert.Equal(1, p.First.ClaimedBusinesses);
        Assert.Equal(7, p.First.UnclaimedBusinesses);
        // Seven applications, in every state the staff queue and its filters show.
        Assert.Equal(new Dictionary<string, int> { ["submitted"] = 3, ["in_review"] = 1, ["needs_info"] = 1, ["accepted"] = 1, ["declined"] = 1 }.OrderBy(k => k.Key), p.First.SubmissionsByStatus.OrderBy(k => k.Key));
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("select count(*) from form_definition where tenant_id = @id and is_active", new { id = p.First.TenantId }));
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("select count(distinct form_definition_id) from submission where tenant_id = @id", new { id = p.First.TenantId }));
    }

    [Fact]
    public async Task Flow_2_has_an_unclaimed_migrated_business_with_a_contact_email_and_an_accepted_application()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var row = await c.QuerySingleAsync<(string Name, string Source, Guid? Account, string? Email, string Status, Guid? ReviewedBy)>("""
            select b.legal_name, b.source, b.account_id, b.contact_email::text, s.status, s.reviewed_by
            from business b join submission s on s.business_id = b.id
            where b.tenant_id = @id and b.source = 'migration' and s.status = 'accepted'
            """, new { id = p.First.TenantId });
        Assert.Equal("Juniper & Thread Studio", row.Name);
        Assert.Null(row.Account);
        Assert.Equal("hello@juniper-thread.example.com", row.Email);
        Assert.NotNull(row.ReviewedBy);

        // Nobody holds that mailbox yet, so the claim page can create the account (a held one says "You already have an account").
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from business_account where tenant_id = @id and email = @e", new { id = p.First.TenantId, e = row.Email }));
        // The record the demo script names by id is in the printed summary.
        Assert.Contains(p.First.Records, r => r.Name == row.Name && r.Status == "accepted" && r.Reference is not null);
    }

    [Fact]
    public async Task Flow_3_has_a_submitted_application_for_a_claimed_business_with_a_reference_and_a_creation_event()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var row = await c.QuerySingleAsync<(Guid Id, string Reference, string Name, Guid? Account, string Submitter)>("""
            select s.id, s.reference, b.legal_name, b.account_id, s.submitter_email::text
            from submission s join business b on b.id = s.business_id
            where s.tenant_id = @id and s.status = 'submitted' and s.form_definition_id = (select id from form_definition where tenant_id = @id and key = 'commercial_registration')
            order by s.submitted_at desc limit 1
            """, new { id = p.First.TenantId });
        Assert.Equal("Pennywhistle Lane Café LLC", row.Name);
        Assert.NotNull(row.Account);
        Assert.Matches(@"^\d{4}-\d{6}$", row.Reference);
        Assert.Equal(DemoProfile.OwnerEmail, row.Submitter);
        Assert.Equal(1, await c.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where entity_id = @id and action = 'submission.created' and actor_type = 'system' and after->>'reference' = @r", new { row.Id, r = row.Reference }));
    }

    [Fact]
    public async Task Decided_applications_carry_the_audit_trail_and_notes_the_staff_history_shows()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var decided = (await c.QueryAsync<(string Status, string? Note, string Before, string After, string Actor)>("""
            select s.status, n.body, a.before->>'status', a.after->>'status', u.display_name
            from submission s
            join audit_event a on a.entity_id = s.id and a.action = 'submission.decided' and a.actor_type = 'staff'
            join staff_user u on u.id = a.actor_id
            left join submission_note n on n.id = nullif(a.after->>'note_id', '')::uuid
            where s.tenant_id = @id order by s.status
            """, new { id = p.First.TenantId })).ToList();

        // One decision each for the four decided states, none for the three untouched ones, all by the reviewer, status in the event matching the row.
        Assert.Equal(["accepted", "declined", "in_review", "needs_info"], decided.Select(d => d.Status));
        Assert.All(decided, d => { Assert.Equal("submitted", d.Before); Assert.Equal(d.Status, d.After); Assert.Equal("Larkmoor Reviewer", d.Actor); });
        Assert.Equal("Please attach a current certificate of insurance.", decided.Single(d => d.Status == "needs_info").Note);
        Assert.Null(decided.Single(d => d.Status == "in_review").Note);
        // The two final states record who decided and when; the open ones do not.
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("select count(*) from submission where tenant_id = @id and reviewed_by is not null and reviewed_at is not null", new { id = p.First.TenantId }));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from submission where tenant_id = @id and status in ('submitted','in_review','needs_info') and (reviewed_by is not null or reviewed_at is not null)", new { id = p.First.TenantId }));
    }

    [Fact]
    public async Task The_forms_are_a_copy_of_Lake_Forests_with_the_city_renamed_and_nothing_in_the_demo_tenant_says_Lake_Forest()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var keys = (await c.QueryAsync<string>("select key from form_definition where tenant_id = @id and is_active order by key", new { id = p.First.TenantId })).ToList();
        var lakeKeys = (await c.QueryAsync<string>("select f.key from form_definition f join tenant t on t.id = f.tenant_id where t.slug = 'lakeforest' and f.is_active order by f.key")).ToList();
        Assert.Equal(lakeKeys, keys);
        Assert.Equal(["commercial_registration", "home_occupancy"], keys);

        // Same fields; the schemas differ only by the city's name.
        var same = await c.ExecuteScalarAsync<bool>("""
            select bool_and(replace(l.schema::text, 'Lake Forest', 'Larkmoor')::jsonb = d.schema)
            from form_definition d
            join form_definition l on l.key = d.key and l.is_active
            join tenant lt on lt.id = l.tenant_id and lt.slug = 'lakeforest'
            where d.tenant_id = @id
            """, new { id = p.First.TenantId });
        Assert.True(same);

        var text = string.Join('\n', await c.QueryAsync<string>("""
            select t.name || t.config::text || t.branding::text from tenant t where t.id = @id
            union all select f.title || f.schema::text from form_definition f where f.tenant_id = @id
            union all select s.data::text from submission s where s.tenant_id = @id
            union all select b.legal_name || coalesce(b.contact_name,'') || coalesce(b.address_line1,'') || coalesce(b.city,'') from business b where b.tenant_id = @id
            """, new { id = p.First.TenantId }));
        Assert.DoesNotContain("lake forest", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("lakeforest", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("e2e", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("The City of Larkmoor does not issue business licenses.", text);
    }

    [Fact]
    public async Task Everything_is_synthetic_every_address_is_on_a_reserved_domain_and_every_phone_is_in_the_reserved_range()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var emails = (await c.QueryAsync<string>("""
            select email::text from staff_user where tenant_id = @id
            union all select email::text from business_account where tenant_id = @id
            union all select contact_email::text from business where tenant_id = @id and contact_email is not null
            union all select submitter_email::text from submission where tenant_id = @id and submitter_email is not null
            union all select s.data->>'contact_email' from submission s where s.tenant_id = @id
            union all select branding->>'support_email' from tenant where id = @id
            """, new { id = p.First.TenantId })).ToList();
        Assert.NotEmpty(emails);
        Assert.All(emails, e => Assert.Matches(@"@([a-z0-9-]+\.)*example\.(com|org)$", e));

        var phones = (await c.QueryAsync<string>("""
            select contact_phone from business where tenant_id = @id and contact_phone is not null
            union all select branding->>'support_phone' from tenant where id = @id
            """, new { id = p.First.TenantId })).ToList();
        Assert.NotEmpty(phones);
        Assert.All(phones, ph => Assert.Matches(@"^\(555\) 010-01\d\d$", ph));

        // None of the e2e profile's rows, and none of its words, are in this tenant; and the Lake Forest tenant was not written to.
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from business where legal_name ilike 'E2E%'"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>(
            "select (select count(*) from staff_user u join tenant t on t.id = u.tenant_id where t.slug = 'lakeforest') + (select count(*) from business b join tenant t on t.id = b.tenant_id where t.slug = 'lakeforest')"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from tenant where slug in ('othercity', 'docscity')"));
    }

    [Fact]
    public async Task A_second_run_adds_no_rows_but_issues_new_passwords_and_secrets()
    {
        var p = await Run();

        Assert.Equal(p.AfterFirst, p.AfterSecond);
        Assert.Equal(p.First.TenantId, p.Second.TenantId);
        Assert.Equal(p.First.Records.Select(r => (r.BusinessId, r.SubmissionId, r.Reference)), p.Second.Records.Select(r => (r.BusinessId, r.SubmissionId, r.Reference)));
        Assert.Equal(
            p.First.Staff.Select(s => s.Email),
            p.Second.Staff.Select(s => s.Email));
        Assert.All(p.First.Staff.Zip(p.Second.Staff), pair =>
        {
            Assert.NotEqual(pair.First.Password, pair.Second.Password);
            Assert.NotEqual(pair.First.TotpSecret, pair.Second.TotpSecret);
        });
        Assert.Equal(2, p.AfterSecond.Tenants); // lakeforest (the source of the forms) and larkmoor, nothing else
        Assert.Equal(3, p.AfterSecond.Staff);
        Assert.Equal(1, p.AfterSecond.Accounts);
        Assert.Equal(8, p.AfterSecond.Businesses);
        Assert.Equal(7, p.AfterSecond.Submissions);
        Assert.Equal(3, p.AfterSecond.Notes); // needs_info, accepted and declined carry a note; in_review does not
        Assert.Equal(4, p.AfterSecond.Forms); // two in lakeforest, two copies
    }

    [Fact]
    public async Task Every_seeded_audit_row_is_marked_as_demo_data_and_nothing_else_is_in_the_tenants_audit_log()
    {
        var p = await Run();
        await using var c = await OpenAsync(p);

        var marked = await c.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where tenant_id = @id and after->>'seeded' = 'demo'", new { id = p.First.TenantId });
        var all = await c.ExecuteScalarAsync<int>("select count(*) from audit_event where tenant_id = @id", new { id = p.First.TenantId });
        Assert.Equal(11, marked); // seven creations and four decisions
        Assert.Equal(marked, all);
        // The marker is an extra key: the staff history reads status and note_id and is not disturbed by it.
        Assert.Equal(4, await c.ExecuteScalarAsync<int>(
            "select count(*) from audit_event where tenant_id = @id and action = 'submission.decided' and after->>'seeded' = 'demo' and after->>'status' is not null", new { id = p.First.TenantId }));
    }

    [Fact]
    public async Task The_summary_prints_exactly_three_totp_secrets_and_four_passwords_each_once()
    {
        var p = await Run();
        var lines = DemoProfile.Describe(p.First, "localhost", "7443").ToList();

        var totp = lines.Where(l => l.TrimStart().StartsWith("TOTP ", StringComparison.Ordinal)).ToList();
        var passwords = lines.Where(l => l.TrimStart().StartsWith("password ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, totp.Count);
        Assert.Equal(4, passwords.Count); // three staff and the business owner
        foreach (var cred in p.First.Staff)
        {
            Assert.Single(totp, l => l.EndsWith(cred.TotpSecret, StringComparison.Ordinal));
            Assert.Single(passwords, l => l.EndsWith(cred.Password, StringComparison.Ordinal));
        }
        Assert.Single(passwords, l => l.EndsWith(p.First.BusinessOwner.Password, StringComparison.Ordinal));
        // No secret appears anywhere else in the text (a second mention would be a second place it is shown).
        var text = string.Join('\n', lines);
        foreach (var secret in p.First.Staff.SelectMany(s => new[] { s.Password, s.TotpSecret }).Append(p.First.BusinessOwner.Password))
            Assert.Equal(1, text.Split(secret).Length - 1);
    }
}
