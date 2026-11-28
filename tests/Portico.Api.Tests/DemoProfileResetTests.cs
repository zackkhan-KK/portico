// A re-run of the demo profile restores the demo after a rehearsal, and touches nothing outside the demo tenant.
//
// The rehearsal is simulated with the rows the real flows leave: flow 2's claim (an account, the link to it, a consumed claim token, an edit of the
// business), flow 3's decision (status, reviewer, note, audit event), and time passing (every submission a few months older). Outside the demo tenant
// the test plants the rows a naive reset would take with it: an account that LOOKS like a claim-created one, a claim token, a decided submission with a
// note and an audit event, in Lake Forest and in a second tenant. A fingerprint of every such table, taken before and after, must be identical.
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Portico.Api.Infrastructure.Auth;
using Portico.Api.Tests.Infrastructure;
using Portico.E2eProvision;

namespace Portico.Api.Tests;

[Collection(PorticoCollection.Name)]
public sealed class DemoProfileResetTests(PorticoFixture fx)
{
    private static readonly string[] TenantTables =
    [
        "staff_user", "business_account", "business", "claim_token", "form_definition", "submission", "submission_note",
        "submission_document", "audit_event", "login_attempt", "app_session", "auth_token", "upload_intent",
    ];

    /// <summary>An md5 per table of every row that is NOT the demo tenant's, as text, in a fixed order, plus the tenant rows themselves.</summary>
    private static async Task<string> FingerprintOutsideAsync(NpgsqlConnection c, Guid demoTenant)
    {
        var parts = new List<string>
        {
            "tenant=" + await c.ExecuteScalarAsync<string>("select coalesce(md5(string_agg(t::text, '|' order by t.id)), '-') from tenant t where t.id <> @demoTenant", new { demoTenant }),
        };
        foreach (var table in TenantTables)
            parts.Add($"{table}=" + await c.ExecuteScalarAsync<string>(
                $"select coalesce(md5(string_agg(x::text, '|' order by x::text)), '-') from {table} x where x.tenant_id <> @demoTenant", new { demoTenant }));
        return string.Join('\n', parts);
    }

    [Fact]
    public async Task A_rerun_after_a_rehearsal_restores_flow_2_and_flow_3_and_changes_no_row_outside_the_demo_tenant()
    {
        var cs = await DemoDb.CreateAsync(fx, "portico_demo_reset_t");
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        var keys = Directory.CreateTempSubdirectory("portico-demo-keys-");
        var hasher = new Argon2idPasswordHasher();
        var totp = new TotpService(DataProtectionProvider.Create(keys, o => o.SetApplicationName("portico")));

        var first = await DemoProfile.RunAsync(c, hasher, totp);
        var demo = first.TenantId;

        // ---- rows outside the demo tenant that a careless reset would take: same shapes, other tenants ----
        var lake = await c.ExecuteScalarAsync<Guid>("select id from tenant where slug = 'lakeforest'");
        var elsewhere = await c.ExecuteScalarAsync<Guid>("insert into tenant (slug, name) values ('othercity', 'City of Elsewhere') returning id");
        foreach (var tenant in new[] { lake, elsewhere })
        {
            var account = await c.ExecuteScalarAsync<Guid>(
                "insert into business_account (tenant_id, email, password_hash, email_verified_at, status) values (@tenant, 'owner@e2e.example.test', 'x', now(), 'active') returning id", new { tenant });
            var biz = await c.ExecuteScalarAsync<Guid>(
                "insert into business (tenant_id, account_id, legal_name, contact_email, source) values (@tenant, @account, 'E2E Owned Coffee LLC', 'owner@e2e.example.test', 'portal') returning id", new { tenant, account });
            await c.ExecuteAsync("insert into claim_token (tenant_id, business_id, token_hash, expires_at, consumed_at) values (@tenant, @biz, md5(random()::text), now() + interval '1 day', now())", new { tenant, biz });
            var staff = await c.ExecuteScalarAsync<Guid>(
                "insert into staff_user (tenant_id, email, password_hash, display_name, role) values (@tenant, 'reviewer@e2e.example.test', 'x', 'Rae Reviewer', 'staff_reviewer') returning id", new { tenant });
            if (tenant == lake)
            {
                var sub = await c.ExecuteScalarAsync<Guid>("""
                    insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, reviewed_by, reviewed_at, submitted_at)
                    select @tenant, @biz, f.id, f.version, '{"legal_name":"E2E Owned Coffee LLC"}'::jsonb, 'accepted', @staff, now() - interval '3 days', now() - interval '9 days'
                    from form_definition f where f.tenant_id = @tenant and f.key = 'commercial_registration' and f.is_active
                    returning id
                    """, new { tenant, biz, staff });
                await c.ExecuteAsync("insert into submission_note (tenant_id, submission_id, author_id, body) values (@tenant, @sub, @staff, 'kept')", new { tenant, sub, staff });
                await c.ExecuteAsync("insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, after) values (@tenant, 'staff', @staff, 'submission.decided', 'submission', @sub, '{\"status\":\"accepted\"}'::jsonb)", new { tenant, sub, staff });
            }
        }
        var outsideBefore = await FingerprintOutsideAsync(c, demo);

        // ---- the rehearsal, inside the demo tenant ----
        var juniper = await c.QuerySingleAsync<(Guid Id, string Email)>("select id, contact_email::text from business where tenant_id = @demo and legal_name = 'Juniper & Thread Studio'", new { demo });
        var juniperAccount = await c.ExecuteScalarAsync<Guid>(
            "insert into business_account (tenant_id, email, password_hash, email_verified_at, status) values (@demo, @email, 'x', now(), 'active') returning id", new { demo, email = juniper.Email });
        await c.ExecuteAsync("update business set account_id = @juniperAccount, contact_phone = '(555) 010-0199' where id = @id", new { juniperAccount, juniper.Id });
        await c.ExecuteAsync("insert into claim_token (tenant_id, business_id, token_hash, expires_at, consumed_at) values (@demo, @id, md5('a'), now() + interval '1 day', now())", new { demo, juniper.Id });
        var foxglove = await c.ExecuteScalarAsync<Guid>("select id from business where tenant_id = @demo and legal_name = 'Foxglove Flower Stall'", new { demo });
        await c.ExecuteAsync("insert into claim_token (tenant_id, business_id, token_hash, expires_at) values (@demo, @foxglove, md5('b'), now() + interval '1 day')", new { demo, foxglove });
        await c.ExecuteAsync("insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id) values (@demo, 'business', 'claim.consumed', 'business', @id)", new { demo, juniper.Id });

        var reviewer = await c.ExecuteScalarAsync<Guid>("select id from staff_user where tenant_id = @demo and role = 'staff_reviewer'", new { demo });
        var pennywhistle = await c.QuerySingleAsync<(Guid Id, string Reference)>(
            "select s.id, s.reference from submission s join business b on b.id = s.business_id where s.tenant_id = @demo and b.legal_name = 'Pennywhistle Lane Café LLC'", new { demo });
        await c.ExecuteAsync("update submission set status = 'accepted', reviewed_by = @reviewer, reviewed_at = now() where id = @id", new { reviewer, pennywhistle.Id });
        await c.ExecuteAsync("insert into submission_note (tenant_id, submission_id, author_id, body) values (@demo, @id, @reviewer, 'rehearsal')", new { demo, reviewer, pennywhistle.Id });
        await c.ExecuteAsync("insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, before, after) values (@demo, 'staff', @reviewer, 'submission.decided', 'submission', @id, '{\"status\":\"submitted\"}'::jsonb, '{\"status\":\"accepted\"}'::jsonb)", new { demo, reviewer, pennywhistle.Id });
        await c.ExecuteAsync("update submission set submitted_at = submitted_at - interval '90 days' where tenant_id = @demo", new { demo });
        // Flow 2's precondition really is broken now, so the assertions below prove the restore and not the absence of the problem.
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("select count(*) from business_account where tenant_id = @demo and email = @email", new { demo, email = juniper.Email }));

        var second = await DemoProfile.RunAsync(c, hasher, totp);

        // ---- flow 2 is clean again ----
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from business_account where tenant_id = @demo and email = @email", new { demo, email = juniper.Email }));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("select count(*) from business_account where tenant_id = @demo", new { demo })); // only the owner
        Assert.Null(await c.ExecuteScalarAsync<Guid?>("select account_id from business where id = @id", new { juniper.Id }));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from claim_token where tenant_id = @demo", new { demo }));
        Assert.Equal("(555) 010-0105", await c.ExecuteScalarAsync<string>("select contact_phone from business where id = @id", new { juniper.Id }));
        Assert.Equal("accepted", await c.ExecuteScalarAsync<string>("select s.status from submission s where s.business_id = @id", new { juniper.Id }));

        // ---- flow 3 is open again, and the seeded states are the seeded states ----
        Assert.Equal(("submitted", null, null), await c.QuerySingleAsync<(string, Guid?, DateTime?)>("select status, reviewed_by, reviewed_at from submission where id = @id", new { pennywhistle.Id }));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("select count(*) from submission_note where submission_id = @id", new { pennywhistle.Id }));
        Assert.Equal(pennywhistle.Reference, await c.ExecuteScalarAsync<string>("select reference from submission where id = @id", new { pennywhistle.Id }));
        Assert.Equal(first.SubmissionsByStatus.OrderBy(k => k.Key), second.SubmissionsByStatus.OrderBy(k => k.Key));
        Assert.Equal(3, await c.ExecuteScalarAsync<int>("select count(*) from submission_note where tenant_id = @demo", new { demo }));
        Assert.Equal(11, await c.ExecuteScalarAsync<int>("select count(*) from audit_event where tenant_id = @demo and entity_type = 'submission'", new { demo }));
        Assert.Equal(first.Records.Select(r => (r.BusinessId, r.SubmissionId, r.Reference)), second.Records.Select(r => (r.BusinessId, r.SubmissionId, r.Reference)));

        // ---- the clock is refreshed: "6 hours ago" is 6 hours ago again, not 90 days and 6 hours ----
        var ageHours = await c.ExecuteScalarAsync<double>("select extract(epoch from now() - submitted_at) / 3600 from submission where id = @id", new { pennywhistle.Id });
        Assert.InRange(ageHours, 5.5, 6.5);

        // ---- nothing outside the demo tenant moved ----
        Assert.Equal(outsideBefore, await FingerprintOutsideAsync(c, demo));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("select count(*) from business_account where tenant_id = @lake and email = 'owner@e2e.example.test'", new { lake }));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("select count(*) from claim_token where tenant_id = @lake", new { lake }));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("select count(*) from submission_note where tenant_id = @lake", new { lake }));
    }
}
