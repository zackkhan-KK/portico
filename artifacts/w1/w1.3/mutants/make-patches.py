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


def within(marker, old, new, count=1):
    """sub(), but only in the text AFTER the first occurrence of `marker` (a function's own text), so a statement that other functions of the file also contain is changed where it belongs."""
    def f(s):
        i = s.index(marker)
        head, tail = s[:i], s[i:]
        assert tail.count(old) >= 1, 'missing after %r: %s' % (marker[:40], old[:100])
        return head + tail.replace(old, new, count)
    return f


def both(first, second):
    """Two changes to one file, applied in order: a mutant that must remove every wall of a defence in depth, not just the outer one."""
    return lambda s: second(first(s))


RESET_FN = 'create or replace function reset_business_password('
LOOKUP = "elsif p_purpose = 'password_reset' then\n    -- The reset page's question"
ISSUE = "-- STAFF ADMIN ONLY"

# name, kind, file, the change, the text that must appear in the failure
#   kind sql:    a fresh database, every migration, db/tests/password_reset_014_test.sql;  the text is the assertion that fails ("FAIL [X]")
#   kind dotnet: dotnet test (PasswordReset* classes);  the text is the name of a test that fails
#   kind check:  db/tests/rollback_014_check.sh on a fresh database;  the text is in its failure message
M = [
    # ---- reset_business_password (014) ----
    ('sql-reset-keeps-sessions', 'sql', M014,
     sub("  update app_session s set revoked_at = now()\n  where s.tenant_id = p_tenant and s.account_id = v_acct.id and s.revoked_at is null;\n", "  perform 1;   -- MUTANT: no session is revoked\n"),
     'FAIL [C6]'),
    ('sql-reset-revokes-the-whole-tenant', 'sql', M014,
     sub("where s.tenant_id = p_tenant and s.account_id = v_acct.id and s.revoked_at is null;", "where s.tenant_id = p_tenant and s.revoked_at is null;   -- MUTANT: every account's sessions"),
     'FAIL [C6]'),
    ('sql-reset-does-not-burn-the-token', 'sql', M014,
     within(RESET_FN, "  update auth_token t set consumed_at = now() where t.id = v_tok.id;\n", "  -- MUTANT: the token is not burned\n"),
     'FAIL [C5]'),
    ('sql-reset-keeps-the-lock', 'sql', M014,
     sub("set password_hash = p_password_hash, password_changed_at = clock_timestamp(), failed_logins = 0, locked_until = null", "set password_hash = p_password_hash, password_changed_at = clock_timestamp()"),
     'FAIL [C4]'),
    ('sql-reset-keeps-the-failure-count', 'sql', M014,
     sub("password_changed_at = clock_timestamp(), failed_logins = 0, locked_until = null", "password_changed_at = clock_timestamp(), locked_until = null"),
     'FAIL [C4]'),
    ('sql-reset-keeps-the-lock-time', 'sql', M014,
     sub("password_changed_at = clock_timestamp(), failed_logins = 0, locked_until = null", "password_changed_at = clock_timestamp(), failed_logins = 0"),
     'FAIL [C4]'),
    ('sql-reset-does-not-record-the-change-time', 'sql', M014,
     sub("set password_hash = p_password_hash, password_changed_at = clock_timestamp(), failed_logins = 0", "set password_hash = p_password_hash, failed_logins = 0"),
     'FAIL [C4]'),
    ('sql-reset-change-time-is-the-transaction-start', 'sql', M014,
     sub("password_changed_at = clock_timestamp(),", "password_changed_at = now(),"),
     'FAIL [C14]'),
    ('sql-reset-no-audit-row', 'sql', M014,
     within(RESET_FN, "  insert into audit_event (tenant_id, actor_type, action, entity_type, entity_id, after, ip, user_agent)\n  values (p_tenant, 'system', 'auth.password_reset', 'business_account', v_acct.id,\n          jsonb_build_object('via', 'reset_link', 'token_id', v_tok.id, 'sessions_revoked', v_ended), p_ip, v_ua);\n", "  -- MUTANT: no auth.password_reset row\n"),
     'FAIL [C8]'),
    ('sql-reset-no-session-revoked-audit-row', 'sql', M014,
     within(RESET_FN, "  if v_ended > 0 then\n    insert into audit_event", "  if false then\n    insert into audit_event"),
     'FAIL [C9]'),
    ('sql-reset-audit-without-the-ip', 'sql', M014,
     sub("'sessions_revoked', v_ended), p_ip, v_ua);", "'sessions_revoked', v_ended), null, v_ua);"),
     'FAIL [C13]'),
    ('sql-reset-revoke-audit-without-the-user-agent', 'sql', M014,
     sub("'reason', 'password_reset'), p_ip, v_ua);", "'reason', 'password_reset'), p_ip, null);"),
     'FAIL [C13]'),
    ('sql-reset-has-no-sign-in-lock', 'dotnet', M014,
     within(RESET_FN, "  perform pg_advisory_xact_lock(hashtextextended('business:' || p_tenant::text || ':' || lower(v_tok.email::text), 0));\n", "  -- MUTANT: no sign-in lock\n"),
     'A_sign_in_held_open_across_a_reset_is_ended_by_it_the_reset_waits_for_the_sign_in_and_then_revokes_its_session'),
    ('sql-reset-takes-another-lock-than-the-sign-in', 'dotnet', M014,
     within(RESET_FN, "hashtextextended('business:' || p_tenant::text || ':' || lower(v_tok.email::text), 0)", "hashtextextended('reset:' || p_tenant::text || ':' || lower(v_tok.email::text), 0)"),
     'A_sign_in_that_begins_after_the_reset_has_it_waits_for_the_reset_and_reads_the_NEW_hash'),
    ('sql-reset-has-no-locked-recheck', 'dotnet', M014,
     within(RESET_FN, "  select t.id into v_tok from auth_token t\n  where t.id = v_tok.id and t.tenant_id = p_tenant and t.consumed_at is null and t.expires_at > now()\n    and coalesce(v_acct.password_changed_at, '-infinity'::timestamptz) <= t.created_at      -- no password change since it was issued\n  for update;\n  if not found then raise exception 'token_invalid' using errcode = '22023'; end if;\n", "  -- MUTANT: the token is not re-checked after the locks\n"),
     'A_link_used_by_someone_else_while_the_reset_waited_for_the_account_is_refused_when_the_wait_ends'),
    ('sql-reset-ignores-the-expiry-at-use', 'sql', M014,
     within(RESET_FN, " and t.expires_at > now()", "", count=2),
     'FAIL [D2]'),
    ('sql-lookup-ignores-the-expiry-at-use', 'sql', M014,
     within(LOOKUP, "      and t.consumed_at is null and t.expires_at > now();", "      and t.consumed_at is null;"),
     'FAIL [D1]'),
    # The issue path scopes to the tenant TWICE (the business, then its account). Removing only the business filter is an equivalent mutant: the account
    # filter still refuses another tenant's business with the same answer, and with both gone row-level security (FORCE, a definer that does not bypass it) still does, so R1
    # cannot see it either. [R4] takes RLS away (the owner becomes BYPASSRLS, inside a rolled-back transaction) and asks for another tenant's business: only the filters can refuse it.
    ('sql-issue-without-the-tenant-filter', 'sql', M014,
     both(within(ISSUE, "where b.id = p_business_id and b.tenant_id = p_tenant\n    for update;", "where b.id = p_business_id\n    for update;"),
          within(ISSUE, "where a.id = v_biz.account_id and a.tenant_id = p_tenant\n      and a.status = 'active'", "where a.id = v_biz.account_id\n      and a.status = 'active'")),
     'FAIL [R4]'),
    ('sql-reset-audit-carries-the-address', 'sql', M014,
     sub("jsonb_build_object('via', 'reset_link', 'token_id'", "jsonb_build_object('via', 'reset_link:' || v_acct.email::text, 'token_id'"),
     'FAIL [C10]'),
    ('sql-reset-accepts-any-password-hash', 'sql', M014,
     sub("if p_password_hash is null or p_password_hash not like '$argon2id$%' then", "if p_password_hash is null then"),
     'FAIL [C1]'),
    ('sql-reset-ignores-an-address-change', 'sql', M014,
     within(RESET_FN, "    and a.email = v_tok.email\n", ""),
     'FAIL [D2]'),
    ('sql-reset-ignores-a-password-change', 'sql', M014,
     sub("    and coalesce(v_acct.password_changed_at, '-infinity'::timestamptz) <= t.created_at      -- no password change since it was issued\n", ""),
     'FAIL [D2]'),
    ('sql-reset-accepts-a-suspended-account', 'sql', M014,
     within(RESET_FN, "and a.status = 'active' and a.email_verified_at is not null\n    and a.email = v_tok.email", "and a.email_verified_at is not null\n    and a.email = v_tok.email"),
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
    ('sql-issue-audit-as-system', 'sql', M014,
     sub("values (p_tenant, 'staff', app_staff(), 'auth.password_reset_requested'", "values (p_tenant, 'system', null, 'auth.password_reset_requested'"),
     'FAIL [T5]'),
    ('sql-one-hour-ceiling-removed', 'sql', M014,
     sub("auth_token_reset_expiry_max_1h\n      check (purpose <> 'password_reset' or expires_at <= created_at + interval '1 hour') not valid;",
         "auth_token_reset_expiry_max_1h\n      check (true) not valid;"),   # anchored on the constraint's own line: the operator note in the comment above quotes the same check
     'FAIL [T8]'),
    ('sql-one-hour-ceiling-never-validated', 'sql', M014,
     sub("    alter table auth_token validate constraint auth_token_reset_expiry_max_1h;\n", "    -- MUTANT: never validated\n"),
     'FAIL [X2]'),
    ('sql-one-hour-ceiling-validated-without-the-count', 'check', M014,
     sub("    if n > 0 then\n      raise exception '014: % auth_token row(s) with purpose password_reset live longer than one hour (expires_at > created_at + 1 hour); burn or delete them, then apply 014 again', n;\n    end if;\n", "    -- MUTANT: no pre-check\n"),
     '014 refused, but not with the count of offending rows'),
    ('sql-status-index-removed', 'sql', M014,
     sub("create index if not exists auth_token_account_purpose_created_idx on auth_token (account_id, purpose, created_at desc);\n", "-- MUTANT: no index\n"),
     'FAIL [X1]'),
    # ---- 990 ----
    ('sql-990-pins-the-reset-for-the-request-path', 'sql', M990,
     sub("    ['portico_auth', 'reset_business_password(uuid,text,text,inet,text)'],", "    ['portico_auth', 'reset_business_password(uuid,text,text,inet,text)'],\n    ['portico_app',  'reset_business_password(uuid,text,text,inet,text)'],   -- MUTANT"),
     'FAIL [P1]'),
    # ---- the rollback ----
    ('rollback-down-does-not-drop-the-index', 'check', 'db/rollback/014_down.sql',
     sub("drop index if exists auth_token_account_purpose_created_idx;\n", "-- MUTANT: the index stays\n"),
     'not the database before 014'),
    ('rollback-down-leaves-the-new-function', 'check', 'db/rollback/014_down.sql',
     sub("drop function if exists reset_business_password(uuid, text, text, inet, text);\n", "-- MUTANT: the function stays\n"),
     '990_before_014.sql failed'),
    ('rollback-down-does-not-burn-the-open-links', 'check', 'db/rollback/014_down.sql',
     sub("update auth_token set consumed_at = now() where purpose = 'password_reset' and consumed_at is null;\n", "-- MUTANT: the open links stay open\n"),
     'open password_reset token(s) remain after 014_down'),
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
    ('app-issue-open-to-a-reviewer', 'dotnet', STAFF,
     sub('issue.MapPost("", CreateAsync).RequireStaff(StaffRole.Admin);', 'issue.MapPost("", CreateAsync).RequireStaff(StaffRole.Reviewer);'),
     'A_reviewer_is_refused_by_the_route_itself_before_the_throttle_is_asked_and_an_admin_is_not'),
    ('app-complete-drops-the-owners-address', 'dotnet', OWNER,
     sub("ip = ctx.Connection.RemoteIpAddress?.ToString(),", "ip = (string?)null,"),
     'The_reset_audit_rows_carry_the_owners_address_and_browser_and_the_request_row_is_written_as_the_admin'),
    ('app-complete-drops-the-owners-browser', 'dotnet', OWNER,
     sub("userAgent = ctx.Request.Headers.UserAgent.ToString(),", "userAgent = (string?)null,"),
     'The_reset_audit_rows_carry_the_owners_address_and_browser_and_the_request_row_is_written_as_the_admin'),
    # ---- W1.3.1: the lock_timeout of reset_business_password and the errors that are the one Gone answer ----
    ('sql-reset-has-no-lock-timeout', 'sql', M014,
     sub(" set lock_timeout = '3s' as $fn$", " as $fn$"),
     'FAIL [L1]'),
    ('sql-reset-lock-timeout-is-thirty-seconds', 'dotnet', M014,
     sub(" set lock_timeout = '3s' as $fn$", " set lock_timeout = '30s' as $fn$"),
     'The_reset_function_gives_up_on_a_held_sign_in_lock_after_three_seconds_with_55P03_and_changes_nothing'),
    ('app-complete-lock-timeout-is-a-500', 'dotnet', OWNER,
     sub("is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled;",
         "is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.QueryCanceled;"),
     'A_reset_that_cannot_get_the_sign_in_lock_is_the_one_410_answer_not_a_500_and_the_link_still_works_afterwards'),
    ('app-complete-statement-timeout-is-a-500', 'dotnet', OWNER,
     sub("is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled;",
         "is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable;"),
     'A_database_error_gets_the_one_Gone_answer_only_when_the_link_cannot_be_used_now'),
    ('app-complete-every-database-error-is-gone', 'dotnet', OWNER,
     sub("        || ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled;",
         "        || true;"),
     'A_database_error_gets_the_one_Gone_answer_only_when_the_link_cannot_be_used_now'),
]

rows = []
for i, (name, kind, path, change, killer) in enumerate(M, 1):
    original = open(path).read()
    mutated = change(original)           # computed BEFORE the file is opened for writing: a change that does not apply must never leave the file empty
    try:
        open(path, 'w').write(mutated)
        diff = subprocess.run(['git', 'diff', '--', path], capture_output=True, text=True, check=True).stdout
    finally:
        open(path, 'w').write(original)  # the file is put back whatever happened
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
