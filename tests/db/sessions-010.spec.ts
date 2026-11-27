import { test, expect } from '@playwright/test';
import type { PGlite } from '@electric-sql/pglite';
import { createMigratedDb } from '../lib/schema-constraints.ts';

/**
 * A Docker-free smoke of migration 010 against the real migrations in PGlite (in-process Postgres). It runs
 * the behaviours that decide whether 010 is safe, as the application role, with real fixture rows:
 *
 *   - portico_app can no longer write app_session / auth_token / login_attempt;
 *   - session_create refuses a locked or inactive person and takes identity only from the context;
 *   - a claim invitation is bound to its recipient address (and dies when the address changes);
 *   - audit rows are written inside the functions.
 *
 * The full suite is db/tests/sessions_010_test.sql (PostgreSQL 16, run by setup.sh and CI). This file is the
 * evidence that does not need a container; PGlite has one connection, so no concurrency is exercised here.
 */
test.describe.configure({ mode: 'serial' });

let db: PGlite;
const hex = (s: string) => `encode(digest('${s}', 'sha256'), 'hex')`;
const one = async <T = Record<string, unknown>>(sql: string) => (await db.query<T>(sql)).rows[0]!;
const asApp = (tenant: string, actor: string, staff = '', account = '') =>
  db.exec(`set role portico_app;
    select set_config('app.tenant_id', '${tenant}', false), set_config('app.actor_type', '${actor}', false),
           set_config('app.staff_id', '${staff}', false), set_config('app.account_id', '${account}', false);`);
// Sign-in and claim run as portico_auth since round 2: the only role that can execute session_create and token_issue.
const asAuth = (tenant: string, actor: string, staff = '', account = '') =>
  db.exec(`set role portico_auth;
    select set_config('app.tenant_id', '${tenant}', false), set_config('app.actor_type', '${actor}', false),
           set_config('app.staff_id', '${staff}', false), set_config('app.account_id', '${account}', false);`);
const refused = async (sql: string) => {
  try { await db.exec(sql); return '(accepted)'; } catch (e) { return (e as Error).message; }
};

let ta: string, tb: string, st: string, stLocked: string, stViewer: string, acct: string, acctOther: string, bizA: string;

test.beforeAll(async () => {
  db = await createMigratedDb();
  await db.exec(`
    insert into tenant (slug, name) values ('s010a', 'A'), ('s010b', 'B');
    select set_config('app.tenant_id', (select id::text from tenant where slug = 's010a'), false);`);
  ta = (await one<{ id: string }>(`select id::text from tenant where slug = 's010a'`)).id;
  tb = (await one<{ id: string }>(`select id::text from tenant where slug = 's010b'`)).id;
  await db.exec(`
    insert into staff_user (tenant_id, email, password_hash, display_name, role, locked_until, status) values
      ('${ta}', 'rev@s.test', 'H', 'Rev', 'staff_reviewer', null, 'active'),
      ('${ta}', 'lock@s.test', 'H', 'Lock', 'staff_reviewer', now() + interval '10 minutes', 'active'),
      ('${ta}', 'view@s.test', 'H', 'View', 'staff_viewer', null, 'active');
    insert into business_account (tenant_id, email, password_hash, status, email_verified_at) values
      ('${ta}', 'invited@s.test', '$argon2id$x', 'active', now()),
      ('${ta}', 'other@s.test', '$argon2id$x', 'active', now());
    insert into business (tenant_id, legal_name, contact_email, source) values ('${ta}', 'Claim Co', 'invited@s.test', 'migration');`);
  st = (await one<{ id: string }>(`select id::text from staff_user where email = 'rev@s.test'`)).id;
  stLocked = (await one<{ id: string }>(`select id::text from staff_user where email = 'lock@s.test'`)).id;
  stViewer = (await one<{ id: string }>(`select id::text from staff_user where email = 'view@s.test'`)).id;
  acct = (await one<{ id: string }>(`select id::text from business_account where email = 'invited@s.test'`)).id;
  acctOther = (await one<{ id: string }>(`select id::text from business_account where email = 'other@s.test'`)).id;
  bizA = (await one<{ id: string }>(`select id::text from business where legal_name = 'Claim Co'`)).id;
});

test.afterEach(async () => { await db.exec('reset role'); });
test.afterAll(async () => { await db?.close(); });

test('portico_app can read but not write the session, token and login-attempt tables', async () => {
  // One row in each table, written by the privileged role, so that "select is still granted" is a count of real rows.
  await db.exec(`reset role;
    insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values ('${ta}', 'staff', '${st}', repeat('f', 64), now() + interval '1 hour');
    insert into auth_token (tenant_id, purpose, email, token_hash, expires_at) values ('${ta}', 'password_reset', 'x@s.test', repeat('e', 64), now() + interval '1 hour');
    insert into login_attempt (tenant_id, actor_type, email, succeeded) values ('${ta}', 'staff', 'x@s.test', false);
    insert into claim_token (tenant_id, business_id, token_hash, recipient_email, expires_at) values ('${ta}', '${bizA}', repeat('9', 64), 'invited@s.test', now() + interval '1 hour');`);
  await asApp(ta, 'staff', st);
  for (const t of ['app_session', 'auth_token', 'login_attempt', 'claim_token']) {
    // select is still granted: the COUNT value is asserted (a result with one row of any count would pass `rows.length`)
    const { rows } = await db.query<{ count: string | number }>(`select count(*) from ${t}`);
    expect(Number(rows[0].count)).toBeGreaterThanOrEqual(1);
  }
  const msg = await refused(`insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
    values ('${ta}', 'staff', '${st}', repeat('a', 64), now() + interval '1 hour')`);
  expect(msg).toMatch(/permission denied/);
  expect(await refused(`update app_session set revoked_at = now()`)).toMatch(/permission denied/);
  expect(await refused(`insert into login_attempt (tenant_id, actor_type, email, succeeded) values ('${ta}', 'staff', 'x@y.test', false)`)).toMatch(/permission denied/);
  expect(await refused(`insert into auth_token (tenant_id, purpose, email, token_hash, expires_at)
    values ('${ta}', 'password_reset', 'x@y.test', repeat('b', 64), now() + interval '1 hour')`)).toMatch(/permission denied/);
});

test('portico_app cannot mint: with a staff identity it set itself, session_create and token_issue are 42501', async () => {
  await asApp(ta, 'staff', st);
  expect(await refused(`select 1 from session_create('${ta}', ${hex('mint1')}, null, null)`)).toMatch(/permission denied for function session_create/);
  expect(await refused(`select 1 from token_issue('${ta}', 'claim_invitation', ${hex('mint2')}, '${bizA}', null)`)).toMatch(/permission denied for function token_issue/);
  await db.exec('reset role');
  expect((await one<{ n: number }>(`select count(*)::int n from app_session where token_hash = ${hex('mint1')}`)).n).toBe(0);
  expect((await one<{ n: number }>(`select count(*)::int n from claim_token where token_hash = ${hex('mint2')}`)).n).toBe(0);
});

test('session_create issues a session for the context actor only, refuses a locked person, and audits', async () => {
  await asAuth(ta, 'staff', st);
  const created = await one<{ n: number }>(`select count(*)::int n from session_create('${ta}', ${hex('s1')}, null, 'agent')`);
  expect(created.n).toBe(1);
  await db.exec('reset role');
  expect((await one<{ n: number }>(`select count(*)::int n from app_session where staff_id = '${st}' and token_hash = ${hex('s1')}`)).n).toBe(1);
  expect((await one<{ n: number }>(`select count(*)::int n from audit_event where action = 'auth.login_succeeded' and actor_type = 'staff' and actor_id = '${st}'`)).n).toBe(1);

  await asAuth(ta, 'staff', stLocked);
  expect(await refused(`select 1 from session_create('${ta}', ${hex('s2')}, null, null)`)).toMatch(/not_authenticated/);
  await asAuth(ta, '', '', '');
  expect(await refused(`select 1 from session_create('${ta}', ${hex('s3')}, null, null)`)).toMatch(/not_authenticated/);
  await asAuth(ta, 'staff', st);
  expect(await refused(`select 1 from session_create('${tb}', ${hex('s4')}, null, null)`)).toMatch(/tenant_mismatch/);
  await db.exec('reset role');
  expect((await one<{ n: number }>(`select count(*)::int n from app_session where token_hash in (${hex('s2')}, ${hex('s3')}, ${hex('s4')})`)).n).toBe(0);
});

test('token_issue needs an active reviewer, binds the recipient, and one open token per business', async () => {
  await asAuth(ta, 'staff', stViewer);
  expect(await refused(`select 1 from token_issue('${ta}', 'claim_invitation', ${hex('t1')}, '${bizA}', null)`)).toMatch(/insufficient_role/);
  await asAuth(ta, 'staff', st);
  await db.exec(`select 1 from token_issue('${ta}', 'claim_invitation', ${hex('t1')}, '${bizA}', null)`);
  await db.exec(`select 1 from token_issue('${ta}', 'claim_invitation', ${hex('t2')}, '${bizA}', null)`);
  await db.exec('reset role');
  const rows = (await db.query<{ recipient_email: string; open: boolean }>(
    `select recipient_email::text, consumed_at is null as open from claim_token where business_id = '${bizA}' order by created_at, id`)).rows;
  expect(rows.map((r) => r.open).filter(Boolean)).toHaveLength(1);
  expect(rows.every((r) => r.recipient_email === 'invited@s.test')).toBe(true);
  expect((await one<{ n: number }>(`select count(*)::int n from audit_event where action = 'claim.invited' and entity_id = '${bizA}'`)).n).toBe(2);
});

test('a leaked link in another verified account\'s hands binds nothing; the invited account binds', async () => {
  await asAuth(ta, 'business', '', acctOther);
  expect(await refused(`select 1 from claim_business('${ta}', ${hex('t2')})`)).toMatch(/claim_token_invalid/);
  await db.exec('reset role');
  expect((await one<{ a: string | null }>(`select account_id::text a from business where id = '${bizA}'`)).a).toBeNull();
  expect((await one<{ open: boolean }>(`select consumed_at is null open from claim_token where token_hash = ${hex('t2')}`)).open).toBe(true);

  await asAuth(ta, 'business', '', acct);
  expect((await one<{ n: number }>(`select count(*)::int n from claim_business('${ta}', ${hex('t2')})`)).n).toBe(1);
  await db.exec('reset role');
  expect((await one<{ a: string }>(`select account_id::text a from business where id = '${bizA}'`)).a).toBe(acct);
  expect((await one<{ n: number }>(`select count(*)::int n from audit_event where action = 'claim.consumed' and actor_id = '${acct}' and actor_type = 'business'`)).n).toBe(1);
});

test('changing the contact email burns the open claim tokens and kills the old link', async () => {
  await db.exec(`insert into business (tenant_id, legal_name, contact_email, source) values ('${ta}', 'Moving Co', 'old@s.test', 'migration');`);
  const biz = (await one<{ id: string }>(`select id::text from business where legal_name = 'Moving Co'`)).id;
  await asAuth(ta, 'staff', st);
  await db.exec(`select 1 from token_issue('${ta}', 'claim_invitation', ${hex('t3')}, '${biz}', null)`);
  expect((await one<{ n: number }>(`select count(*)::int n from token_consume('${ta}', 'claim_invitation', ${hex('t3')}, false)`)).n).toBe(1);
  await db.exec('reset role');
  await db.exec(`select set_config('app.tenant_id', '${ta}', false); update business set contact_email = 'new@s.test' where id = '${biz}'`);
  expect((await one<{ burned: boolean }>(`select consumed_at is not null burned from claim_token where token_hash = ${hex('t3')}`)).burned).toBe(true);
  await asAuth(ta, '', '', '');
  expect(await refused(`select 1 from token_consume('${ta}', 'claim_invitation', ${hex('t3')}, false)`)).toMatch(/token_invalid/);
});

test('session_validate honours a password change, and every definer function is owned by the definer role with a pinned search_path', async () => {
  await db.exec('reset role');
  await asApp(ta, '', '', '');
  expect((await one<{ n: number }>(`select count(*)::int n from session_validate('${ta}', ${hex('s1')})`)).n).toBe(1);
  await db.exec(`reset role; update staff_user set password_changed_at = now() + interval '1 second' where id = '${st}'`);
  await asApp(ta, '', '', '');
  expect((await one<{ n: number }>(`select count(*)::int n from session_validate('${ta}', ${hex('s1')})`)).n).toBe(0);
  await db.exec('reset role');
  const bad = await db.query(`select p.oid::regprocedure::text f from pg_proc p join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'public' and p.prosecdef
      and (pg_get_userbyid(p.proowner) <> 'portico_definer' or not coalesce('search_path=pg_catalog, public, pg_temp' = any (p.proconfig), false)
           or has_function_privilege('public', p.oid, 'execute'))`);
  expect(bad.rows).toEqual([]);
});

test('the integrity constraints: hex hashes, expiry after creation, one open token per business', async () => {
  await db.exec('reset role');
  expect(await refused(`insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at)
    values ('${ta}', 'staff', '${st}', 'NOT-HEX', now() + interval '1 hour')`)).toMatch(/hash_hex/);
  expect(await refused(`insert into claim_token (tenant_id, business_id, token_hash, created_at, expires_at)
    values ('${ta}', '${bizA}', repeat('c', 64), now(), now() - interval '1 hour')`)).toMatch(/expiry_after/);
  await db.exec(`insert into business (tenant_id, legal_name, contact_email, source) values ('${ta}', 'Dup Co', 'dup@s.test', 'migration')`);
  const dup = (await one<{ id: string }>(`select id::text from business where legal_name = 'Dup Co'`)).id;
  await db.exec(`insert into claim_token (tenant_id, business_id, token_hash, recipient_email, expires_at) values ('${ta}', '${dup}', repeat('d', 64), 'dup@s.test', now() + interval '1 hour')`);
  expect(await refused(`insert into claim_token (tenant_id, business_id, token_hash, recipient_email, expires_at)
    values ('${ta}', '${dup}', repeat('e', 64), 'dup@s.test', now() + interval '1 hour')`)).toMatch(/duplicate key|unique/);
});

test('session_revoke_all takes the actor from the context, and a fresh sign-in replaces the presented session', async () => {
  await db.exec('reset role');
  await db.exec(`insert into app_session (tenant_id, actor_type, staff_id, token_hash, expires_at) values
    ('${ta}', 'staff', '${stViewer}', ${hex('v1')}, now() + interval '1 hour')`);
  await asAuth(ta, 'staff', stViewer);
  await db.exec(`select 1 from session_create('${ta}', ${hex('v2')}, null, null, ${hex('v1')})`);   // replaces v1
  await db.exec('reset role');
  expect((await one<{ r: boolean }>(`select revoked_at is not null r from app_session where token_hash = ${hex('v1')}`)).r).toBe(true);
  await asApp(ta, 'staff', stViewer);
  expect((await one<{ n: number }>(`select session_revoke_all('${ta}')::int n`)).n).toBe(1);   // v2 only
  await asApp(ta, '', '', '');
  expect(await refused(`select session_revoke_all('${ta}')`)).toMatch(/not_authenticated/);
  await db.exec('reset role');
  expect((await one<{ n: number }>(`select count(*)::int n from app_session where staff_id = '${st}' and revoked_at is null`)).n).toBeGreaterThan(0);   // someone else's, untouched
});
