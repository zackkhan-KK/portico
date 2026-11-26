import { test, expect } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { PGlite } from '@electric-sql/pglite';
import { assertFullyMigrated, createMigratedDb } from '../lib/schema-constraints.ts';
import { REPO_ROOT } from '../lib/paths.ts';
import { readFormDefinitions } from '../lib/forms.ts';
import { generateLakeForest, toSql, type Dataset } from '../lib/seed/lakeforest.ts';

/**
 * Loads the real migrations and the Lake Forest seed into an in-process Postgres
 * (PGlite), then the synthetic dataset, and checks it against the schema's own
 * constraints and RLS. CI repeats the load against a real PostgreSQL 16 service.
 */
const read = (p: string) => readFileSync(join(REPO_ROOT, p), 'utf8');
const n = async (db: PGlite, sql: string) => Number((await db.query<{ n: number }>(sql)).rows[0]!.n);

test.describe.configure({ mode: 'serial' });

let db: PGlite;
let ds: Dataset;
let sql: string;

test.beforeAll(async () => {
  db = await createMigratedDb(); // every file in db/migrations/, in order
  // Prove the database really holds the full migration history, not just 001/002.
  assertFullyMigrated(db);
  const tables = (
    await db.query<{ n: number }>(
      `select count(*)::int n from information_schema.tables
        where table_schema = 'public' and table_name in ('app_session','upload_intent','auth_token','login_attempt')`,
    )
  ).rows[0]!.n;
  expect(tables, 'tables from migration 003').toBe(4);
  const fn = (await db.query<{ n: number }>(`select count(*)::int n from pg_proc where proname = 'record_auth_event'`)).rows[0]!.n;
  expect(fn, 'function from the last migration (006)').toBe(1);
  await db.exec(read('db/seed/001_lakeforest.sql'));
  ds = generateLakeForest({ forms: readFormDefinitions(read('db/seed/001_lakeforest.sql')) });
  sql = toSql(ds);
  await db.exec(sql);
});

test.afterAll(async () => db?.close());

test('every generated row lands: the schema accepts all of it', async () => {
  expect(await n(db, 'select count(*)::int n from business')).toBe(8000);
  expect(await n(db, 'select count(*)::int n from submission')).toBe(ds.submissions.length);
  expect(await n(db, 'select count(*)::int n from submission_document')).toBe(ds.documents.length);
  expect(
    await n(db, `select count(distinct s.business_id)::int n from submission_document d join submission s on s.id = d.submission_id`),
  ).toBe(300);
});

test('loading twice inserts nothing new', async () => {
  await db.exec(sql);
  expect(await n(db, 'select count(*)::int n from business')).toBe(8000);
  expect(await n(db, 'select count(*)::int n from submission')).toBe(ds.submissions.length);
  expect(await n(db, 'select count(*)::int n from submission_document')).toBe(ds.documents.length);
});

test('submissions carry the version of the form they were collected on', async () => {
  expect(
    await n(db, `select count(*)::int n from submission s join form_definition f on f.id = s.form_definition_id where s.form_version <> f.version`),
  ).toBe(0);
});

test('two years of history across 24+ calendar months', async () => {
  expect(await n(db, `select count(distinct date_trunc('month', created_at))::int n from business`)).toBeGreaterThanOrEqual(24);
});

test.describe('as the application role, under RLS', () => {
  const asApp = async (actor: string, account = '') => {
    await db.exec(`set role portico_app;
      select set_config('app.tenant_id', (select id::text from resolve_tenant('lakeforest')), false);
      select set_config('app.actor_type', '${actor}', false);
      select set_config('app.account_id', '${account}', false);`);
  };
  test.afterEach(async () => db.exec(`reset role; select set_config('app.tenant_id', '', false);`));

  test('staff see all 8,000 records', async () => {
    await asApp('staff');
    expect(await n(db, 'select count(*)::int n from business')).toBe(8000);
  });

  test('a business actor sees none of the unclaimed migrated records', async () => {
    await asApp('business', '00000000-0000-4000-8000-000000000001');
    expect(await n(db, 'select count(*)::int n from business')).toBe(0);
    expect(await n(db, 'select count(*)::int n from submission_document')).toBe(0);
  });

  test('no session context sees nothing', async () => {
    await db.exec(`set role portico_app; select set_config('app.tenant_id', '', false); select set_config('app.actor_type', '', false);`);
    expect(await n(db, 'select count(*)::int n from business')).toBe(0);
  });
});
