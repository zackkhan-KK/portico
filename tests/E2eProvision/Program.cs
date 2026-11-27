// Provisions the accounts and fixture rows the Playwright specs sign in with, and writes the
// PORTICO_TEST_ACCOUNTS JSON (shape: tests/fixtures/accounts.ts).
//
//   PORTICO_E2E_DB="Host=127.0.0.1;Port=55473;Database=portico;Username=postgres;Password=..." \
//     dotnet run --project tests/E2eProvision -- --keys /path/to/data-protection-keys --port 7443 --out /path/to/accounts.json
//
// The connection string comes from the environment, never from argv, so the password is not in a process list.
// It must be a privileged role: it inserts staff and tenant rows and bypasses RLS, exactly as the integration
// fixture does. The APP runs as portico_app and never sees this connection.
//
// GUARD. This tool writes known passwords and TOTP secrets. It refuses unless the server is on this machine (127.0.0.1,
// localhost or ::1, or a unix socket) AND the database carries the marker comment 'portico:e2e-throwaway', which only
// the people who CREATE a throwaway database put there (setup.sh for portico_e2e or PORTICO_THROWAWAY=1, bin/serve-app.sh
// for the database it serves). No environment variable at this tool's run can say "I mean it": in CI a variable alone must
// never be enough to write known passwords into a database. The ordinary development database ("portico") has no marker.
// --keys must be the same directory the app is given as DataProtection:KeysPath, because the TOTP secret
//   is protected with the app's data-protection key ring and only that ring can read it back.
//
// Re-runnable: every run gives each staff user a fresh TOTP secret, clears lockouts and login attempts,
// and creates a fresh 'submitted' submission, so a spec that decided the previous one starts clean.
// It uses the app's own IPasswordHasher and TotpService, so a hash or secret it writes is one the app
// accepts by construction.
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Portico.Api.Infrastructure.Auth;

var arguments = ParseArgs(args);
string Need(string name) => arguments.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is required.");

var db = Environment.GetEnvironmentVariable("PORTICO_E2E_DB")
    ?? throw new ArgumentException("PORTICO_E2E_DB (the privileged connection string) is required. It is read from the environment, not from arguments.");
await GuardAsync(db);
var keys = Need("keys");
var port = arguments.GetValueOrDefault("port", "7443");
var domain = arguments.GetValueOrDefault("domain", "localhost");
var outPath = Need("out");

const string StaffPassword = "E2e-staff-passw0rd-1!";
const string BusinessPassword = "E2e-business-passw0rd-1!";

var protection = DataProtectionProvider.Create(new DirectoryInfo(keys), o => o.SetApplicationName("portico"));
var hasher = new Argon2idPasswordHasher();
var totp = new TotpService(protection);

await using var conn = new NpgsqlConnection(db);
await conn.OpenAsync();

var lake = await conn.ExecuteScalarAsync<Guid?>("select id from tenant where slug = 'lakeforest'")
    ?? throw new InvalidOperationException("Tenant 'lakeforest' is missing: run setup.sh (it loads db/seed/001_lakeforest.sql) first.");
var other = await conn.ExecuteScalarAsync<Guid>("""
    insert into tenant (slug, name) values ('othercity', 'City of Elsewhere')
    on conflict (slug) do update set name = tenant.name
    returning id
    """);

// ---- staff: one per role in lakeforest, and an admin in the other tenant -----------------------
async Task<object> Staff(Guid tenant, string email, string role)
{
    var secret = totp.GenerateSecret();
    await conn.ExecuteAsync("""
        insert into staff_user (tenant_id, email, password_hash, display_name, role, mfa_secret, mfa_enrolled_at)
        values (@tenant, @email, @hash, @name, @role, @mfa, now())
        on conflict (tenant_id, email) do update set
            password_hash = excluded.password_hash, display_name = excluded.display_name, role = excluded.role,
            mfa_secret = excluded.mfa_secret, mfa_enrolled_at = now(), status = 'active',
            failed_logins = 0, locked_until = null
        """, new { tenant, email, hash = hasher.Hash(StaffPassword), name = DisplayName(email), role, mfa = totp.ProtectSecret(secret) });
    return new { email, password = StaffPassword, totpSecret = secret };
}

static string DisplayName(string email) => email.Split('@')[0] switch
{
    "viewer" => "Vera Viewer",
    "reviewer" => "Rae Reviewer",
    "admin" => "Ada Admin",
    var other => other,
};

var viewer = await Staff(lake, "viewer@e2e.lakeforest.test", "staff_viewer");
var reviewer = await Staff(lake, "reviewer@e2e.lakeforest.test", "staff_reviewer");
var admin = await Staff(lake, "admin@e2e.lakeforest.test", "staff_admin");
var otherAdmin = await Staff(other, "admin@e2e.othercity.test", "staff_admin");

// A private tenant for the specs that need "another organisation" that owns an application (docs/reviews/
// W4.2-round1.md, R2). Its form is seeded here, idempotently, and nowhere else.
var docs = await conn.ExecuteScalarAsync<Guid>("""
    insert into tenant (slug, name) values ('docscity', 'City of Docscity')
    on conflict (slug) do update set name = tenant.name
    returning id
    """);
await conn.ExecuteAsync("""
    insert into form_definition (tenant_id, key, version, title, schema, is_active)
    values (@docs, 'commercial_registration', 1, 'Business Registration', '{"sections":[]}'::jsonb, true)
    on conflict do nothing
    """, new { docs });

// A clean slate for lockout and attempt counters, so a previous run's failed codes cannot lock these users.
await conn.ExecuteAsync("delete from login_attempt where tenant_id in (@lake, @other)", new { lake, other });

// ---- business accounts and records -------------------------------------------------------------
async Task<Guid> Account(string email)
{
    return await conn.ExecuteScalarAsync<Guid>("""
        insert into business_account (tenant_id, email, password_hash, email_verified_at, status)
        values (@lake, @email, @hash, now(), 'active')
        on conflict (tenant_id, email) do update set password_hash = excluded.password_hash, status = 'active',
            failed_logins = 0, locked_until = null
        returning id
        """, new { lake, email, hash = hasher.Hash(BusinessPassword) });
}

async Task<Guid> Business(string name, Guid? account, string source)
{
    var existing = await conn.ExecuteScalarAsync<Guid?>(
        "select id from business where tenant_id = @lake and legal_name = @name", new { lake, name });
    if (existing is { } id)
    {
        await conn.ExecuteAsync("update business set account_id = @account, source = @source where id = @id", new { id, account, source });
        return id;
    }
    return await conn.ExecuteScalarAsync<Guid>("""
        insert into business (tenant_id, account_id, legal_name, source) values (@lake, @account, @name, @source) returning id
        """, new { lake, account, name, source });
}

var ownerAccount = await Account("owner@e2e.lakeforest.test");
var otherAccount = await Account("other@e2e.lakeforest.test");
var owned = await Business("E2E Owned Coffee LLC", ownerAccount, "portal");
var another = await Business("E2E Other Bakery LLC", otherAccount, "portal");
// The record flow 2 claims: a migrated business with a contact email (an invitation is bound to it), reset to unclaimed on every run:
// the account a previous claim created is removed (the business loses it on delete, its FK is set null), and open links are cleared.
const string UnclaimedEmail = "unclaimed@e2e.lakeforest.test";
await conn.ExecuteAsync("delete from business_account where tenant_id = @lake and email = @email", new { lake, email = UnclaimedEmail });
var unclaimed = await Business("E2E Unclaimed Consulting", null, "migration");
// W1.1c's trigger on business.contact_email burns open claim tokens under the row's own tenant and refuses a change made with none in context.
await conn.ExecuteAsync("select set_config('app.tenant_id', @lake::text, false)", new { lake });
await conn.ExecuteAsync("update business set contact_email = @email where id = @unclaimed", new { unclaimed, email = UnclaimedEmail });
await conn.ExecuteAsync("delete from claim_token where business_id = @unclaimed", new { unclaimed });

// ---- claim invitations, for the /account/claim pages --------------------------------------------
// Each run mints fresh single-use links (the raw token goes to accounts.json; only its hash is stored, as in
// production). The business is reset to unclaimed, its earlier tokens are removed, and the account a link creates
// is removed, so a spec that claimed one starts clean next run. (The staff invite flow mints its own through the
// app; these are for the pages that open a link.)
async Task<object> Invitation(string legalName, string recipient, string? accountToReset)
{
    if (accountToReset is not null)
        await conn.ExecuteAsync("delete from business_account where tenant_id = @lake and email = @email", new { lake, email = accountToReset });
    var businessId = await conn.ExecuteScalarAsync<Guid?>(
        "select id from business where tenant_id = @lake and legal_name = @legalName", new { lake, legalName });
    if (businessId is null)
        businessId = await conn.ExecuteScalarAsync<Guid>("""
            insert into business (tenant_id, legal_name, contact_email, source) values (@lake, @legalName, @recipient, 'migration') returning id
            """, new { lake, legalName, recipient });
    else
        await conn.ExecuteAsync("update business set account_id = null, contact_email = @recipient, source = 'migration' where id = @id", new { id = businessId, recipient });
    await conn.ExecuteAsync("delete from claim_token where business_id = @id", new { id = businessId });

    var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    await conn.ExecuteAsync("""
        insert into claim_token (tenant_id, business_id, token_hash, recipient_email, created_at, expires_at)
        values (@lake, @id, @hash, @recipient, now() - interval '1 minute', now() + interval '24 hours')
        """, new { lake, id = businessId, hash = TokenHash.Of(token), recipient });
    return new { token, businessId, legalName, email = recipient };
}

var claimNew = await Invitation("E2E Claim New Bakery", "claim-new@e2e.lakeforest.test", accountToReset: "claim-new@e2e.lakeforest.test");
// An invitation for a mailbox that already has an account: the page must say to sign in first.
var claimExisting = await Invitation("E2E Claim Existing Cafe", "owner@e2e.lakeforest.test", accountToReset: null);
// A third link for the claim done with JavaScript off (the whole claim is one form post, and a second claim cannot reuse a spent link).
var claimNoScript = await Invitation("E2E Claim NoScript Deli", "claim-noscript@e2e.lakeforest.test", accountToReset: "claim-noscript@e2e.lakeforest.test");

// ---- a fresh submission for the staff review flow ----------------------------------------------
var submission = await conn.ExecuteScalarAsync<Guid>("""
    insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitter_email)
    select f.tenant_id, @owned, f.id, f.version,
           '{"legal_name":"E2E Owned Coffee LLC","employees":4}'::jsonb, 'submitted', 'owner@e2e.lakeforest.test'
    from form_definition f where f.tenant_id = @lake and f.key = 'commercial_registration' and f.is_active
    returning id
    """, new { lake, owned });

// The unclaimed (migrated) business has an application on file. Staff reach its business record, and the invitation, THROUGH the console:
// the queue, this application, its "Business record" link (flow 2). Reset on every run.
await conn.ExecuteAsync("""
    delete from submission where tenant_id = @lake and business_id = @unclaimed
    """, new { lake, unclaimed });
await conn.ExecuteAsync("""
    insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitter_email)
    select f.tenant_id, @unclaimed, f.id, f.version,
           '{"legal_name":"E2E Unclaimed Consulting","employees":2}'::jsonb, 'accepted', 'unclaimed@e2e.lakeforest.test'
    from form_definition f where f.tenant_id = @lake and f.key = 'commercial_registration' and f.is_active
    """, new { lake, unclaimed });

var accounts = new
{
    otherTenantBaseURL = $"https://othercity.{domain}:{port}",
    staff = new { staff_viewer = viewer, staff_reviewer = reviewer, staff_admin = admin },
    otherTenantStaffAdmin = otherAdmin,
    business = new
    {
        business_owner = new { email = "owner@e2e.lakeforest.test", password = BusinessPassword },
        business_other = new { email = "other@e2e.lakeforest.test", password = BusinessPassword },
    },
    claims = new { fresh = claimNew, existingAccount = claimExisting, noScript = claimNoScript },
    records = new
    {
        ownedBusinessId = owned,
        anyBusinessId = another,
        unclaimedBusinessId = unclaimed,
        submissionId = submission,
    },
};

// Passwords and TOTP secrets: readable by this user only BEFORE anything is written. A file left by an earlier run may
// have looser permissions, so they are tightened first; a new file is created owner-only.
if (!OperatingSystem.IsWindows() && File.Exists(outPath)) File.SetUnixFileMode(outPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
await using (var file = new FileStream(outPath, new FileStreamOptions
{
    Mode = FileMode.Create,
    Access = FileAccess.Write,
    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
}))
await using (var writer = new StreamWriter(file))
    await writer.WriteAsync(JsonSerializer.Serialize(accounts, new JsonSerializerOptions { WriteIndented = true }));
if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(outPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
Console.WriteLine($"Provisioned lakeforest ({lake}) and othercity ({other}); accounts written to {outPath}");

/// <summary>Refuses a server that is not on this machine and a database that is not marked as a throwaway one.</summary>
static async Task GuardAsync(string connectionString)
{
    var b = new NpgsqlConnectionStringBuilder(connectionString);
    var host = b.Host ?? "";
    var loopback = host is "127.0.0.1" or "localhost" or "::1" or "[::1]" || host.StartsWith('/');
    if (!loopback)
        throw new InvalidOperationException($"Refusing: the database host '{host}' is not this machine. This tool writes known passwords and TOTP secrets; it only runs against 127.0.0.1, localhost, ::1 or a unix socket.");

    await using var probe = new NpgsqlConnection(connectionString);
    await probe.OpenAsync();
    var marker = await probe.ExecuteScalarAsync<string?>(
        "select shobj_description(oid, 'pg_database') from pg_database where datname = current_database()");
    if (marker != "portico:e2e-throwaway")
        throw new InvalidOperationException($"Refusing: database '{b.Database}' is not marked as a throwaway end-to-end database. Create it with setup.sh (DB=portico_e2e, or PORTICO_THROWAWAY=1) or bin/serve-app.sh, which put the marker there. A variable set when this tool runs cannot stand in for it.");
}

static Dictionary<string, string> ParseArgs(string[] args)
{
    var result = new Dictionary<string, string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            throw new ArgumentException($"Unexpected argument '{args[i]}'. Expected --name value pairs.");
        result[args[i][2..]] = args[++i];
    }
    return result;
}
