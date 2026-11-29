// The "demo" profile of the provisioner: believable, clearly fictional data for the 8 Dec client demo, so the audience reads
// "Larkmoor", "Pennywhistle Lane Café LLC" and `admin@larkmoor.example.org`, not "E2E Owned Coffee LLC".
//
//   PORTICO_E2E_DB="Host=127.0.0.1;Port=...;Database=...;Username=postgres;Password=..." \
//     dotnet run --project tests/E2eProvision -- --profile demo --keys <the app's DataProtection:KeysPath> [--port 7443] [--domain localhost]
//
// It is the SAME tool as the e2e profile and runs behind the SAME guard (Program.cs: loopback host AND the database marker comment
// 'portico:e2e-throwaway'), uses the app's own IPasswordHasher and TotpService, and re-runs safely. It is a second profile, not a second
// tool: the e2e profile (the default) is not touched by anything in this file.
//
// WHAT IS DIFFERENT FROM THE E2E PROFILE, ON PURPOSE
//   - Passwords are generated here, at provision time, from the operating system's random source, and printed ONCE to stdout. They are not in
//     the repository, not in a file, and a re-run issues new ones (and new TOTP secrets), exactly as the e2e profile re-issues secrets.
//   - The tenant is a new fictional city, "larkmoor", created as a copy of Lake Forest's configuration and active forms (so the shape is the
//     shape the app is proven on) with the city's name swapped. It needs db/seed/001_lakeforest.sql to have been loaded, as the e2e profile does.
//   - Submissions are written the way the app writes them (public_submit's rows: a reference from next_reference, a system 'submission.created'
//     audit event; the staff decision's rows: status, reviewer, an internal note, a 'submission.decided' audit event with before and after),
//     and each carries an idempotency key, so a second run adds no row. The e2e profile creates a fresh 'submitted' row per run; this one does not.
//     Every audit row it writes has "seeded": "demo" in its `after`, so a seeded row is told from a real one.
//   - A RE-RUN RESETS THE DEMO TENANT (and only that tenant: every statement is filtered by its id). It removes the claim tokens and the accounts a claim
//     created (so flow 2's mailbox is free again), puts the seven applications back as seeded (same ids and references, decisions and notes
//     re-written, so flow 3 has its undecided ones), restores the businesses' details, and restarts every "N hours ago" from now. See ResetRehearsalAsync
//     for what it cannot reset (applications a rehearsal submitted through the public form, exports, the outbox on disk): provision a fresh database for those.
//
// SYNTHETIC ONLY (PILOT-READINESS gap 17). Every name is invented; every address of a mailbox is on example.com or example.org (RFC 2606); every
// phone number is in the reserved 555-01xx range; the street names and the city do not exist. Nothing here is, or is derived from, a real person.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Portico.Api.Infrastructure.Auth;

namespace Portico.E2eProvision;

/// <summary>One account's sign-in. The password and the TOTP secret exist only in this object and on stdout.</summary>
public sealed record DemoCredential(string Email, string Role, string DisplayName, string Password, string TotpSecret);

/// <summary>What a run did, read back from the database (not from the plan), so the summary cannot disagree with the rows.</summary>
public sealed record DemoResult(
    Guid TenantId,
    string Slug,
    IReadOnlyList<DemoCredential> Staff,
    DemoCredential BusinessOwner,
    int Businesses,
    int ClaimedBusinesses,
    int UnclaimedBusinesses,
    IReadOnlyDictionary<string, int> SubmissionsByStatus,
    IReadOnlyList<DemoRecord> Records);

/// <summary>A record the presenter may need by id or reference (nothing secret).</summary>
public sealed record DemoRecord(string Label, string Name, Guid BusinessId, Guid? SubmissionId, string? Reference, string? Status);

public static class DemoProfile
{
    public const string Slug = "larkmoor";
    public const string CityName = "City of Larkmoor";
    public const string FormSource = "lakeforest";
    public const string SupportEmail = "economicdevelopment@larkmoor.example.org";
    public const string OwnerEmail = "owner@pennywhistle-cafe.example.com";

    private const string KeyPrefix = "demo-seed:";
    private const string ReviewerEmail = "reviewer@larkmoor.example.org";

    private sealed record StaffSeed(string Email, string DisplayName, string Role);

    private static readonly StaffSeed[] Staff =
    [
        new("admin@larkmoor.example.org", "Larkmoor Administrator", "staff_admin"),
        new(ReviewerEmail, "Larkmoor Reviewer", "staff_reviewer"),
        new("viewer@larkmoor.example.org", "Larkmoor Viewer", "staff_viewer"),
    ];

    /// <param name="Key">Stable name of the record; the business is matched by tenant and legal name, as the e2e profile does.</param>
    private sealed record Biz(string Key, string Legal, string Type, string Contact, string Email, string Phone, string Line1, string? Line2, string Source, bool Owned);

    /// <param name="DecidedHoursAgo">When the one staff decision, if any, was taken (after the submission).</param>
    private sealed record App(string Key, string BizKey, string Form, string Status, int HoursAgo, int DecidedHoursAgo, string? Note);

    // Invented businesses. Pennywhistle is claimed by its owner; Juniper and Foxglove are migrated records nobody has claimed (both have a contact email, so
    // the "Send claim invitation" card of flow 2 has somewhere to send to); the rest came through the public form.
    private static readonly Biz[] Businesses =
    [
        new("pennywhistle", "Pennywhistle Lane Café LLC", "Restaurant or food service", "Wren Pennywhistle", OwnerEmail, "(555) 010-0101", "14 Wharf Lane", null, "portal", true),
        new("cycle", "Larkmoor Cycle Cooperative", "Retail", "Bram Fernwick", "hello@larkmoor-cycle.example.com", "(555) 010-0102", "203 Tanner Row", "Unit B", "portal", false),
        new("quillfeather", "Quillfeather Print Shop", "Manufacturing", "Ottoline Quill", "orders@quillfeather.example.com", "(555) 010-0103", "9 Inkwell Court", null, "portal", false),
        new("tidewater", "Tidewater Tutoring Collective", "Professional services", "Linus Marshwick", "office@tidewater-tutoring.example.org", "(555) 010-0104", "77 Saltmarsh Road", "Suite 2", "portal", false),
        new("juniper", "Juniper & Thread Studio", "Retail", "Isolde Thistledown", "hello@juniper-thread.example.com", "(555) 010-0105", "31 Spindle Street", null, "migration", false),
        new("copperline", "Copperline Heating Services", "Construction or trades", "Barnaby Kettlewick", "service@copperline-heating.example.com", "(555) 010-0106", "560 Foundry Avenue", null, "portal", false),
        new("hollowbrook", "Hollowbrook Candle Works", "Manufacturing", "Mabel Hollowbrook", "mabel@hollowbrook-candles.example.com", "(555) 010-0107", "4 Bramble Close", null, "portal", false),
        new("foxglove", "Foxglove Flower Stall", "Retail", "Fennel Foxglove", "stall@foxglove-flowers.example.com", "(555) 010-0108", "1 Market Green", null, "migration", false),
    ];

    // The states flows 1 to 6 need (docs/design/demo-walkthrough.md section 0). Newest first by HoursAgo: "Pennywhistle" is the application flow 3 opens.
    private static readonly App[] Applications =
    [
        new("a1", "pennywhistle", "commercial_registration", "submitted", 6, 0, null),
        new("a2", "cycle", "commercial_registration", "submitted", 30, 0, null),
        new("a3", "quillfeather", "commercial_registration", "in_review", 70, 48, null),
        new("a4", "tidewater", "commercial_registration", "needs_info", 120, 100, "Please attach a current certificate of insurance."),
        new("a5", "juniper", "commercial_registration", "accepted", 216, 200, "Record matches the migrated file; registration confirmed."),
        new("a6", "copperline", "commercial_registration", "declined", 170, 150, "The address is outside Larkmoor; the applicant was told to register with the neighbouring city."),
        new("a7", "hollowbrook", "home_occupancy", "submitted", 12, 0, null),
    ];

    /// <summary>Provisions (or re-provisions) the demo tenant on an open privileged connection. Safe to run twice.</summary>
    public static async Task<DemoResult> RunAsync(NpgsqlConnection conn, IPasswordHasher hasher, TotpService totp, Func<string>? newPassword = null)
    {
        newPassword ??= GeneratePassword;
        await using var tx = await conn.BeginTransactionAsync();

        var tenant = await ProvisionTenantAsync(conn, tx);
        await ResetRehearsalAsync(conn, tx, tenant);
        var staff = new List<DemoCredential>();
        var staffIds = new Dictionary<string, Guid>();
        foreach (var s in Staff)
        {
            var password = newPassword();
            var secret = totp.GenerateSecret();
            staffIds[s.Email] = await conn.ExecuteScalarAsync<Guid>("""
                insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
                values (@tenant, @email, @hash, @name, @role, @mfa, now())
                on conflict (tenant_id, email) do update set
                    password_hash = excluded.password_hash, display_name = excluded.display_name, role = excluded.role,
                    mfa_secret = excluded.mfa_secret, mfa_enrolled_at = now(), mfa_last_used_step = null, status = 'active',
                    failed_logins = 0, locked_until = null
                returning id
                """, new { tenant, email = s.Email, hash = hasher.Hash(password), name = s.DisplayName, role = s.Role, mfa = totp.ProtectSecret(secret) }, tx);
            staff.Add(new DemoCredential(s.Email, s.Role, s.DisplayName, password, secret));
        }

        // A clean slate for lockout and attempt counters, as the e2e profile gives, so a rehearsal's wrong codes cannot lock these users.
        await conn.ExecuteAsync("delete from login_attempt where tenant_id = @tenant", new { tenant }, tx);

        var ownerPassword = newPassword();
        var ownerAccount = await conn.ExecuteScalarAsync<Guid>("""
            insert into business_account (tenant_id, email, password_hash, email_verified_at, status)
            values (@tenant, @email, @hash, now(), 'active')
            on conflict (tenant_id, email) do update set password_hash = excluded.password_hash, status = 'active',
                failed_logins = 0, locked_until = null
            returning id
            """, new { tenant, email = OwnerEmail, hash = hasher.Hash(ownerPassword) }, tx);
        var owner = new DemoCredential(OwnerEmail, "business_owner", "Pennywhistle Lane Café LLC", ownerPassword, "");

        var businessIds = new Dictionary<string, Guid>();
        foreach (var b in Businesses)
            businessIds[b.Key] = await UpsertBusinessAsync(conn, tx, tenant, b, b.Owned ? ownerAccount : null);

        foreach (var a in Applications)
            await EnsureApplicationAsync(conn, tx, tenant, a, Businesses.Single(b => b.Key == a.BizKey), businessIds[a.BizKey], staffIds[ReviewerEmail]);

        await tx.CommitAsync();
        return await ReadBackAsync(conn, tenant, staff, owner);
    }

    // ---- tenant ----------------------------------------------------------------------------------

    private static async Task<Guid> ProvisionTenantAsync(NpgsqlConnection conn, NpgsqlTransaction tx)
    {
        var source = await conn.ExecuteScalarAsync<Guid?>("select id from tenant where slug = @FormSource", new { FormSource }, tx)
            ?? throw new InvalidOperationException($"Tenant '{FormSource}' is missing: run setup.sh (it loads db/seed/001_lakeforest.sql) first. The demo city is a copy of its configuration and forms.");

        // Same configuration and the same two active forms as Lake Forest, so the shape is the shape the app is proven on; only the city's name, its portal title and its contact
        // details change. The Lake Forest name is swapped inside the form text (description, defaults, labels) rather than copied by hand, so a later wording change to the
        // source forms flows through, and nothing says "Lake Forest" in the demo tenant (the test checks that).
        var tenant = await conn.ExecuteScalarAsync<Guid>("""
            insert into tenant (slug, name, config, branding)
            select @Slug, @CityName, l.config,
                   l.branding || jsonb_build_object('portal_title', 'Larkmoor Business Registration',
                                                    'support_email', @SupportEmail,
                                                    'support_phone', '(555) 010-0142')
            from tenant l where l.id = @source
            on conflict (slug) do update set name = excluded.name, config = excluded.config, branding = excluded.branding
            returning id
            """, new { Slug, CityName, SupportEmail, source }, tx);

        await conn.ExecuteAsync("""
            insert into form_definition (tenant_id, key, version, title, schema, is_active)
            select @tenant, f.key, f.version, replace(f.title, 'Lake Forest', 'Larkmoor'),
                   replace(f.schema::text, 'Lake Forest', 'Larkmoor')::jsonb, true
            from form_definition f
            where f.tenant_id = @source and f.is_active
              and not exists (select 1 from form_definition d where d.tenant_id = @tenant and d.key = f.key)
            """, new { tenant, source }, tx);
        return tenant;
    }

    // ---- reset ------------------------------------------------------------------------------------

    /// <summary>
    /// Undoes what a rehearsal of flow 2 leaves behind, so that "run it again" restores the demo. EVERY statement here is filtered by the DEMO tenant's id: no row of Lake Forest,
    /// of the e2e fixtures or of any other tenant can be named by it (DemoProfileResetTests fingerprints those tables before and after). What it removes: the claim tokens, and the
    /// business accounts other than the owner's, which are the accounts a claim creates (a business's link to a removed account is cleared by the foreign key; its sessions and
    /// sign-in tokens go with it). The decided applications are re-opened, and the clock refreshed, in EnsureApplicationAsync. NOT reset, because nothing here can know them: applications a
    /// rehearsal submitted through the public form, exports requested, the mail outbox directory on disk. A database that needs those gone is re-provisioned from scratch.
    /// </summary>
    private static async Task ResetRehearsalAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant)
    {
        await conn.ExecuteAsync("delete from claim_token where tenant_id = @tenant", new { tenant }, tx);
        await conn.ExecuteAsync("delete from business_account where tenant_id = @tenant and email <> @OwnerEmail", new { tenant, OwnerEmail }, tx);
    }

    // ---- businesses and applications -------------------------------------------------------------

    private static async Task<Guid> UpsertBusinessAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant, Biz b, Guid? account)
    {
        var args = new
        {
            tenant, account, legal = b.Legal, type = b.Type, contact = b.Contact, email = b.Email, phone = b.Phone,
            line1 = b.Line1, line2 = b.Line2, source = b.Source,
        };
        var existing = await conn.ExecuteScalarAsync<Guid?>("select id from business where tenant_id = @tenant and legal_name = @legal", args, tx);
        if (existing is { } id)
        {
            await conn.ExecuteAsync("""
                update business set account_id = @account, source = @source, business_type = @type, contact_name = @contact, contact_email = @email,
                       contact_phone = @phone, address_line1 = @line1, address_line2 = @line2, city = 'Larkmoor', state = 'CA', postal_code = '99999', status = 'active'
                where id = @id
                """, new { id, args.account, args.source, args.type, args.contact, args.email, args.phone, args.line1, args.line2 }, tx);
            return id;
        }
        return await conn.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, account_id, legal_name, business_type, contact_name, contact_email, contact_phone,
                                  address_line1, address_line2, city, state, postal_code, source)
            values (@tenant, @account, @legal, @type, @contact, @email, @phone, @line1, @line2, 'Larkmoor', 'CA', '99999', @source)
            returning id
            """, args, tx);
    }

    private static async Task EnsureApplicationAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid tenant, App a, Biz b, Guid businessId, Guid reviewer)
    {
        var key = KeyPrefix + a.Key;
        var form = await conn.QuerySingleAsync<(Guid Id, int Version)>(
            "select id, version from form_definition where tenant_id = @tenant and key = @form and is_active", new { tenant, form = a.Form }, tx);
        var data = AnswersFor(a, b);
        var existing = await conn.ExecuteScalarAsync<Guid?>("select id from submission where tenant_id = @tenant and idempotency_key = @key", new { tenant, key }, tx);

        Guid submission;
        string reference;
        if (existing is { } existingId)
        {
            // Already there, so this is a RE-RUN: put it back as seeded. Same row, same id, same reference; its rehearsal history (decision, notes, every audit event of
            // this submission, including the 'submission.read' rows the staff screens write) is removed and written again below, and its clock is restarted.
            submission = existingId;
            reference = await conn.ExecuteScalarAsync<string>("select reference from submission where id = @submission", new { submission }, tx) ?? throw new InvalidOperationException("A seeded submission has no reference.");
            await conn.ExecuteAsync("delete from submission_note where tenant_id = @tenant and submission_id = @submission", new { tenant, submission }, tx);
            await conn.ExecuteAsync("delete from audit_event where tenant_id = @tenant and entity_type = 'submission' and entity_id = @submission", new { tenant, submission }, tx);
            await conn.ExecuteAsync("""
                update submission set business_id = @businessId, form_definition_id = @formId, form_version = @version, data = @data::jsonb, submitter_email = @email,
                       status = 'submitted', reviewed_by = null, reviewed_at = null, assigned_to = null,
                       submitted_at = now() - make_interval(hours => @hoursAgo)
                where id = @submission
                """, new { submission, businessId, formId = form.Id, version = form.Version, data, email = b.Email, hoursAgo = a.HoursAgo }, tx);
        }
        else
        {
            reference = await conn.ExecuteScalarAsync<string>("select next_reference(@tenant)", new { tenant }, tx) ?? throw new InvalidOperationException("next_reference returned nothing.");
            // What public_submit writes: the row, with the submitter's email and the idempotency key.
            submission = await conn.ExecuteScalarAsync<Guid>("""
                insert into submission (tenant_id, business_id, form_definition_id, form_version, data, submitter_email, idempotency_key, reference, submitted_at)
                values (@tenant, @businessId, @formId, @version, @data::jsonb, @email, @key, @reference, now() - make_interval(hours => @hoursAgo))
                returning id
                """, new { tenant, businessId, formId = form.Id, version = form.Version, data, email = b.Email, key, reference, hoursAgo = a.HoursAgo }, tx);
        }
        // and one system event. 'seeded' marks the row as demo data (every audit row this profile writes carries it), so it can be told from a real one.
        await conn.ExecuteAsync("""
            insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, created_at)
            values (@tenant, 'system', 'submission.created', 'submission', @submission,
                    jsonb_build_object('reference', @reference, 'form', @form, 'seeded', 'demo'), now() - make_interval(hours => @hoursAgo))
            """, new { tenant, submission, reference, form = a.Form, hoursAgo = a.HoursAgo }, tx);

        if (a.Status == "submitted") return;

        // What the staff decision writes (StaffSubmissionsEndpoints.DecideAsync): status, reviewer and time for the two final states, an internal
        // note when there is one, and one 'submission.decided' event with before and after.
        var final = a.Status is "accepted" or "declined";
        Guid? noteId = null;
        if (a.Note is not null)
            noteId = await conn.ExecuteScalarAsync<Guid>("""
                insert into submission_note (tenant_id, submission_id, author_id, body, visibility, created_at)
                values (@tenant, @submission, @reviewer, @body, 'internal', now() - make_interval(hours => @decided))
                returning id
                """, new { tenant, submission, reviewer, body = a.Note, decided = a.DecidedHoursAgo }, tx);
        await conn.ExecuteAsync("""
            update submission set status = @status,
                   reviewed_by = case when @final then @reviewer else reviewed_by end,
                   reviewed_at = case when @final then now() - make_interval(hours => @decided) else reviewed_at end
            where id = @submission
            """, new { status = a.Status, final, reviewer, decided = a.DecidedHoursAgo, submission }, tx);
        await conn.ExecuteAsync("""
            insert into audit_event (tenant_id, actor_type, actor_id, action, entity_type, entity_id, before, after, created_at)
            values (@tenant, 'staff', @reviewer, 'submission.decided', 'submission', @submission,
                    jsonb_build_object('status', 'submitted', 'reviewed_by', null, 'reviewed_at', null),
                    jsonb_build_object('status', @status, 'reviewed_by', case when @final then @reviewer else null end,
                                       'reviewed_at', case when @final then now() - make_interval(hours => @decided) else null end,
                                       'note_id', @noteId, 'seeded', 'demo'),
                    now() - make_interval(hours => @decided))
            """, new { tenant, reviewer, submission, status = a.Status, final, noteId, decided = a.DecidedHoursAgo }, tx);
    }

    /// <summary>The answers, keyed by the field keys of the cloned form, in the shape a visitor's submission has.</summary>
    private static string AnswersFor(App a, Biz b)
    {
        var answers = new Dictionary<string, object?>
        {
            ["legal_name"] = b.Legal,
            ["business_type"] = b.Type,
            ["address_line1"] = b.Line1,
            ["city"] = "Larkmoor",
            ["postal_code"] = "99999",
            ["contact_name"] = b.Contact,
            ["contact_email"] = b.Email,
            ["contact_phone"] = b.Phone,
        };
        if (a.Form == "home_occupancy")
        {
            foreach (var cert in new[] { "cert_no_employees", "cert_no_signage", "cert_no_customers", "cert_ordinance" }) answers[cert] = true;
        }
        else
        {
            answers["state"] = "CA";
            answers["employees"] = 4;
            if (b.Line2 is not null) answers["address_line2"] = b.Line2;
            answers["newsletter"] = true;
        }
        return JsonSerializer.Serialize(answers);
    }

    // ---- read back, and the text the presenter reads ---------------------------------------------

    private static async Task<DemoResult> ReadBackAsync(NpgsqlConnection conn, Guid tenant, List<DemoCredential> staff, DemoCredential owner)
    {
        var businesses = await conn.ExecuteScalarAsync<int>("select count(*) from business where tenant_id = @tenant", new { tenant });
        var claimed = await conn.ExecuteScalarAsync<int>("select count(*) from business where tenant_id = @tenant and account_id is not null", new { tenant });
        var byStatus = (await conn.QueryAsync<(string Status, int N)>(
                "select status, count(*)::int from submission where tenant_id = @tenant group by status", new { tenant }))
            .ToDictionary(r => r.Status, r => r.N);
        var records = (await conn.QueryAsync<(string Name, Guid BusinessId, Guid? SubmissionId, string? Reference, string? Status)>("""
                select b.legal_name, b.id, s.id, s.reference, s.status
                from business b left join submission s on s.business_id = b.id
                where b.tenant_id = @tenant
                order by b.legal_name, s.submitted_at desc
                """, new { tenant }))
            .Select(r => new DemoRecord(Label(r.Name, r.Status), r.Name, r.BusinessId, r.SubmissionId, r.Reference, r.Status))
            .ToList();
        return new DemoResult(tenant, Slug, staff, owner, businesses, claimed, businesses - claimed, byStatus, records);

        static string Label(string name, string? status) => name switch
        {
            "Pennywhistle Lane Café LLC" => "flow 3: the application to review; flow 2 afterwards shows a claimed business",
            "Juniper & Thread Studio" when status == "accepted" => "flow 2: unclaimed, has a contact email and an accepted application",
            "Foxglove Flower Stall" => "an unclaimed migrated record with no application",
            _ => "",
        };
    }

    /// <summary>The summary and the accounts, as lines. This is the only place a password or a TOTP secret is ever written, and the caller writes it to stdout, once.</summary>
    public static IEnumerable<string> Describe(DemoResult r, string domain, string port)
    {
        yield return $"Demo profile provisioned: {CityName} ({r.TenantId}), open https://{r.Slug}.{domain}:{port}";
        yield return "";
        yield return "THESE SIGN-IN DETAILS ARE SHOWN ONCE. They are not stored anywhere readable; running this again issues new ones.";
        yield return "Put each staff TOTP secret into an authenticator app; staff sign-in cannot skip the second step.";
        yield return "";
        foreach (var s in r.Staff)
        {
            yield return $"  {s.DisplayName} ({s.Role})";
            yield return $"    sign in   {s.Email}";
            yield return $"    password  {s.Password}";
            yield return $"    TOTP      {s.TotpSecret}";
        }
        yield return $"  {r.BusinessOwner.DisplayName} (owner of a claimed business)";
        yield return $"    sign in   {r.BusinessOwner.Email}";
        yield return $"    password  {r.BusinessOwner.Password}";
        yield return "";
        yield return $"Data: {r.Businesses} businesses ({r.ClaimedBusinesses} claimed, {r.UnclaimedBusinesses} unclaimed), {r.SubmissionsByStatus.Values.Sum()} applications ("
            + string.Join(", ", r.SubmissionsByStatus.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Value} {kv.Key}")) + ")";
        foreach (var rec in r.Records.Where(x => x.Label.Length > 0))
            yield return $"  {rec.Name}: business {rec.BusinessId}" + (rec.Reference is null ? "" : $", reference {rec.Reference} ({rec.Status})") + $"  [{rec.Label}]";
    }

    // ---- passwords -------------------------------------------------------------------------------

    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789"; // no 0/O, 1/l/I: read aloud or off a screen in a room

    /// <summary>20 characters from the operating system's random source (about 116 bits), in groups of five for reading.</summary>
    public static string GeneratePassword()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 20; i++)
        {
            if (i > 0 && i % 5 == 0) sb.Append('-');
            sb.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
        }
        return sb.ToString();
    }
}
