#!/usr/bin/env python3
"""Regenerates the W1.3 (gap 25, staff-assisted password reset) mutant patches in this directory from the CURRENT source (run from the repository root,
with a clean tree):

    python3 artifacts/w1/w1.3/mutants/make-patches.py

Each mutant is one small text change to one file: a wall of the reset made inert (a session left alive, a token not burned, a link that survives an address
or password change or a suspension, a reviewer who may issue, a token in a response, a message that names the owner, an outbox file anyone can read, ...).
The patch (a `git diff`), its sha256, WHERE it is run (sql: a fresh database, every migration, the db suite password_reset_014_test.sql; dotnet: the HTTP tests
of PasswordResetTests) and the TEXT THAT MUST APPEAR IN THE FAILURE are written to mutants.tsv; ../run-mutants.sh applies each patch to HEAD, runs the tests and
requires the failure to contain the named text. The patches are the committed record; this script exists so they can be regenerated when the code they patch changes."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w1/w1.3/mutants'
M014 = 'db/migrations/014_password_reset.sql'
M990 = 'db/migrations/990_role_grants.sql'
STAFF = 'src/Portico.Api/Features/Staff/PasswordResetIssueEndpoints.cs'
OWNER = 'src/Portico.Api/Features/Auth/BusinessPasswordResetEndpoints.cs'
MAIL = 'src/Portico.Api/Infrastructure/Mail/IClaimMailer.cs'
OUTBOX = 'src/Portico.Api/Infrastructure/Mail/OutboxLocation.cs'
MIDDLEWARE = 'src/Portico.Api/Infrastructure/Session/SessionContextMiddleware.cs'
URLS = 'src/Portico.Api/Infrastructure/Http/PublicUrls.cs'


def sub(old, new, count=1):
    def f(s):
        assert s.count(old) >= 1, 'missing: ' + old[:100]
        assert count != 1 or s.count(old) == 1, 'ambiguous (%d occurrences): %s' % (s.count(old), old[:100])
        return s.replace(old, new, count)
    return f


# name, kind, file, the change, the text that must appear in the failure
#   FAIL [X]  an assertion of the db suite named X failed;  a test name: that HTTP test failed
M = [
    # ---- reset_business_password (014) ----
    ('sql-reset-keeps-sessions', 'sql', M014,
     sub("  update app_session s set revoked_at = now()\n  where s.tenant_id = p_tenant and s.account_id = v_acct.id and s.revoked_at is null;\n", "  perform 1;   -- MUTANT: no session is revoked\n"),
     'FAIL [C6]'),
    ('sql-reset-revokes-the-whole-tenant', 'sql', M014,
     sub("where s.tenant_id = p_tenant and s.account_id = v_acct.id and s.revoked_at is null;", "where s.tenant_id = p_tenant and s.revoked_at is null;   -- MUTANT: every account's sessions"),
     'FAIL [C6]'),
    ('sql-reset-does-not-burn-the-token', 'sql', M014,
     sub("  update auth_token t set consumed_at = now() where t.id = v_tok.id;\n  update business_account a\n  set password_hash", "  update business_account a\n  set password_hash"),
     'FAIL [C5]'),
    ('sql-reset-keeps-the-lock', 'sql', M014,
     sub("set password_hash = p_password_hash, password_changed_at = now(), failed_logins = 0, locked_until = null", "set password_hash = p_password_hash, password_changed_at = now()"),
     'FAIL [C4]'),
    ('sql-reset-does-not-record-the-change-time', 'sql', M014,
     sub("set password_hash = p_password_hash, password_changed_at = now(), failed_logins = 0", "set password_hash = p_password_hash, failed_logins = 0"),
     'FAIL [C4]'),
    ('sql-reset-no-audit-row', 'sql', M014,
     sub("  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after)\n  values (p_tenant, 'system', 'auth.password_reset', 'business_account', v_acct.id,\n          jsonb_build_object('via', 'reset_link', 'token_id', v_tok.id, 'sessions_revoked', v_ended));\n", "  -- MUTANT: no auth.password_reset row\n"),
     'FAIL [C8]'),
    ('sql-reset-audit-carries-the-address', 'sql', M014,
     sub("jsonb_build_object('via', 'reset_link', 'token_id'", "jsonb_build_object('via', 'reset_link:' || v_acct.email::text, 'token_id'"),
     'FAIL [C10]'),
    ('sql-reset-accepts-any-password-hash', 'sql', M014,
     sub("if p_password_hash is null or p_password_hash not like '$argon2id$%' then", "if p_password_hash is null then"),
     'FAIL [C1]'),
    ('sql-reset-ignores-an-address-change', 'sql', M014,
     sub("    and t.email = v_acct.email                                                              -- the address it was issued to is still the account's\n", ""),
     'FAIL [D2]'),
    ('sql-reset-ignores-a-password-change', 'sql', M014,
     sub("    and coalesce(v_acct.password_changed_at, '-infinity'::timestamptz) <= t.created_at      -- no password change since it was issued\n", ""),
     'FAIL [D2]'),
    ('sql-reset-accepts-a-suspended-account', 'sql', M014,
     sub("and a.status = 'active' and a.email_verified_at is not null\n  for update;\n  if not found then raise exception 'token_invalid'", "and a.email_verified_at is not null\n  for update;\n  if not found then raise exception 'token_invalid'"),
     'FAIL [D2]'),
    ('sql-reset-does-not-assert-the-tenant', 'sql', M014,
     sub("perform assert_session_tenant(p_tenant);\n  -- The hash is made by the application", "-- MUTANT: no tenant assertion\n  -- The hash is made by the application"),
     'FAIL [D5]'),
    # ---- the look-up (token_consume, 'password_reset') ----
    ('sql-lookup-ignores-an-address-change', 'sql', M014,
     sub("      and a.email = v_tok.email\n", ""),
     'FAIL [D1]'),
    ('sql-lookup-ignores-a-password-change', 'sql', M014,
     sub("\n      and coalesce(a.password_changed_at, '-infinity'::timestamptz) <= v_tok.created_at;", ";"),
     'FAIL [D1]'),
    ('sql-lookup-accepts-a-suspended-account', 'sql', M014,
     sub("      and a.status = 'active' and a.email_verified_at is not null\n      and a.email = v_tok.email", "      and a.email_verified_at is not null\n      and a.email = v_tok.email"),
     'FAIL [D1]'),
    ('sql-lookup-will-consume', 'sql', M014,
     sub("    if p_consume then raise exception 'token_purpose_invalid' using errcode = '22023'; end if;\n", ""),
     'FAIL [L2]'),
    # ---- token_issue ('password_reset') ----
    ('sql-issue-lets-a-reviewer-in', 'sql', M014,
     sub("    if v_role <> 'staff_admin' then", "    if v_role not in ('staff_admin', 'staff_reviewer') then"),
     'FAIL [I1]'),
    ('sql-issue-half-an-hour', 'sql', M014,
     sub("v_expires := now() + interval '1 hour';", "v_expires := now() + interval '30 minutes';"),
     'FAIL [T4]'),
    ('sql-issue-does-not-retire-the-old-link', 'sql', M014,
     sub("    update auth_token t set consumed_at = now()\n    where t.tenant_id = p_tenant and t.account_id = v_acct.id and t.purpose = 'password_reset' and t.consumed_at is null;\n", "    -- MUTANT: the old link is not retired\n"),
     'auth_token_one_open_per_account_purpose'),
    ('sql-issue-audit-carries-the-address', 'sql', M014,
     sub("'business_id', v_biz.id, 'expires_at', v_expires));", "'business_id', v_biz.id, 'expires_at', v_expires, 'email', v_acct.email));"),
     'FAIL [T5]'),
    ('sql-issue-for-a-suspended-account', 'sql', M014,
     sub("where a.id = v_biz.account_id and a.tenant_id = p_tenant\n      and a.status = 'active' and a.email_verified_at is not null\n    for update;", "where a.id = v_biz.account_id and a.tenant_id = p_tenant\n    for update;"),
     'FAIL [R1]'),
    ('sql-issue-binds-no-address', 'sql', M014,
     sub("values (p_tenant, 'password_reset', v_acct.id, v_acct.email, p_token_hash, v_expires)", "values (p_tenant, 'password_reset', v_acct.id, null, p_token_hash, v_expires)"),
     'FAIL [T3]'),
    ('sql-one-hour-ceiling-removed', 'sql', M014,
     sub("check (purpose <> 'password_reset' or expires_at <= created_at + interval '1 hour')", "check (true)"),
     'FAIL [T8]'),
    # ---- 990 ----
    ('sql-990-pins-the-reset-for-the-request-path', 'sql', M990,
     sub("    ['portico_auth', 'reset_business_password(uuid,text,text)'],", "    ['portico_auth', 'reset_business_password(uuid,text,text)'],\n    ['portico_app',  'reset_business_password(uuid,text,text)'],   -- MUTANT"),
     'FAIL [P1]'),
    # ---- the application ----
    ('app-status-read-open-to-a-reviewer', 'dotnet', STAFF,
     sub('MapGet("", StatusAsync).RequireStaff(StaffRole.Admin)', 'MapGet("", StatusAsync).RequireStaff(StaffRole.Reviewer)'),
     'The_status_read_gives_when_the_last_link_was_sent_and_the_address_it_would_go_to_and_only_to_an_admin'),
    ('app-status-address-is-the-contact-address', 'dotnet', STAFF,
     sub("                   a.email::text as address\n", "                   b.contact_email::text as address\n"),
     'The_status_read_gives_when_the_last_link_was_sent_and_the_address_it_would_go_to_and_only_to_an_admin'),
    ('app-status-reads-an-address-for-an-account-that-cannot-be-sent-to', 'dotnet', STAFF,
     sub("where b.id = @businessId and a.status = 'active' and a.email_verified_at is not null\n", "where b.id = @businessId\n"),
     'The_status_read_has_the_same_single_404_as_the_send_and_never_an_address_for_a_business_that_cannot_be_sent_to'),
    ('app-slot-kept-when-the-mail-fails', 'dotnet', STAFF,
     sub("            if (!sent) throttle.Release(slot);", "            // MUTANT: the slot is never given back"),
     'If_the_mailer_fails_the_request_is_a_500_nothing_is_stored_nothing_is_audited_and_the_slot_is_given_back'),
    ('app-reset-throttle-shares-the-invitation-settings', 'dotnet', STAFF,
     sub('InvitationThrottle(config, clock, "PasswordResets")', 'InvitationThrottle(config, clock, "Invitations")'),
     'A_new_link_after_the_cooldown_replaces_the_old_one'),
    ('app-token-in-the-response', 'dotnet', STAFF,
     sub("Results.Json(new { expires_at = expires }, statusCode: StatusCodes.Status202Accepted)", "Results.Json(new { expires_at = expires, token }, statusCode: StatusCodes.Status202Accepted)"),
     'An_admin_gets_202_with_only_an_expiry_and_the_mail_goes_to_the_SIGN_IN_address_not_the_contact_address'),
    ('app-cannot-send-is-not-one-answer', 'dotnet', STAFF,
     sub('                _ => NotFound(),   // not in this tenant', '                "reset_not_available" => ApiErrors.Of(StatusCodes.Status409Conflict, "conflict", "This business has no account."),\n                _ => NotFound(),   // not in this tenant'),
     'Every_cannot_send_case_is_the_same_404_unclaimed_pending_suspended_unknown_and_a_malformed_id'),
    ('app-link-points-at-the-claim-page', 'dotnet', URLS,
     sub('/account/reset?token=', '/account/claim?token='),
     'The_message_says_what_the_design_says_and_nothing_it_must_not'),
    ('app-message-names-the-owner', 'dotnet', MAIL,
     sub('"Hello,\\n\\n" +\n            $"{message.TenantName} sent this message', '$"Hello {message.To},\\n\\n" +\n            $"{message.TenantName} sent this message'),
     'The_message_says_what_the_design_says_and_nothing_it_must_not'),
    ('app-outbox-file-readable-by-the-group', 'dotnet', OUTBOX,
     sub('private const UnixFileMode MessageMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;', 'private const UnixFileMode MessageMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;'),
     'The_outbox_file_for_a_reset_link_is_mode_0600_in_a_0700_directory_owned_by_the_app_user'),
    ('app-support-contact-not-read', 'dotnet', MIDDLEWARE,
     sub('return (Read("support_email"), Read("support_phone"));', 'return (null, null);'),
     'The_message_says_what_the_design_says_and_nothing_it_must_not'),
    ('app-tenant-name-not-set', 'dotnet', MIDDLEWARE,
     sub('session.SetTenantDetails(tenant.Name, supportEmail, supportPhone);', '// MUTANT: the tenant name never reaches the session context'),
     'The_message_says_what_the_design_says_and_nothing_it_must_not'),
    ('app-complete-judges-the-password-before-the-link', 'dotnet', OWNER,
     sub("        if (!await LinkIsGoodAsync(db, session.TenantId, tokenHash, ct)) return Gone();\n", ""),
     'A_dead_link_is_410_before_the_password_is_looked_at'),
    ('app-complete-accepts-a-short-password', 'dotnet', OWNER,
     sub("if (password.Length < BusinessAuthEndpoints.MinNewPasswordLength)", "if (password.Length < 1)"),
     'A_password_that_is_too_short_or_missing_is_400_on_the_password_field_and_the_link_still_works'),
    ('app-complete-accepts-an-endless-password', 'dotnet', OWNER,
     sub("if (password.Length > BusinessAuthEndpoints.MaxPasswordLength)", "if (password.Length > 1_000_000)"),
     'The_length_limits_are_the_accounts_own_twelve_to_1024_characters_and_the_edges_are_accepted'),
    ('app-verify-consumes-the-link', 'dotnet', OWNER,
     sub("token_consume(@tenantId, 'password_reset', @tokenHash, false)", "token_consume(@tenantId, 'password_reset', @tokenHash, true)"),
     'A_good_link_verifies_every_time_it_consumes_nothing_names_nothing_and_is_never_cached'),
    ('app-complete-stores-the-password-unhashed', 'dotnet', OWNER,
     sub("var passwordHash = hasher.Hash(password);", "var passwordHash = password;"),
     'Completing_sets_the_new_password_issues_no_session_burns_the_link_and_the_old_password_stops_working'),
]

rows = []
for i, (name, kind, path, change, killer) in enumerate(M, 1):
    original = open(path).read()
    open(path, 'w').write(change(original))
    diff = subprocess.run(['git', 'diff', '--', path], capture_output=True, text=True, check=True).stdout
    open(path, 'w').write(original)
    assert diff.strip(), name
    patch = '%02d-%s.patch' % (i, name)
    open(os.path.join(HERE, patch), 'w').write(diff)
    rows.append((name, kind, patch, killer, hashlib.sha256(diff.encode()).hexdigest()))

for f in os.listdir(HERE):
    if f.endswith('.patch') and f not in {r[2] for r in rows}:
        os.remove(os.path.join(HERE, f))   # a patch that nothing refers to any more
with open(os.path.join(HERE, 'mutants.tsv'), 'w') as f:
    f.write('# name<TAB>kind (sql: fresh database + db suite; dotnet: PasswordResetTests)<TAB>patch<TAB>text that must appear in the failure<TAB>sha256 of the patch. Run by ../run-mutants.sh over the HEAD the patches were made against.\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print(len(rows), 'patches')
