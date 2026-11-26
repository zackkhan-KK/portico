import { test, expect } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { REPO_ROOT } from '../lib/paths.ts';
import { cpSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import type { PGlite } from '@electric-sql/pglite';
import {
  assertFullyMigrated,
  checkValues,
  createMigratedDb,
  migrationFiles,
  MIGRATIONS_DIR,
  tableNames,
} from '../lib/schema-constraints.ts';
import { readFormDefinitions, formFields } from '../lib/forms.ts';
import { generateLakeForest, toSql, type Dataset } from '../lib/seed/lakeforest.ts';

const formsSql = readFileSync(join(REPO_ROOT, 'db/seed/001_lakeforest.sql'), 'utf8');

// One migrated database (every file in db/migrations/, in order) shared by the specs below.
let db: PGlite;
test.beforeAll(async () => {
  db = await createMigratedDb();
});
test.afterAll(async () => db?.close());

test.describe('schema and form readers', () => {
  test('reads check-constraint value lists from the migrated database', async () => {
    // Known value lists. If the reader matched nothing it would throw, never return [].
    expect(await checkValues(db, 'business', 'status')).toEqual(['active', 'inactive', 'closed']);
    expect(await checkValues(db, 'submission', 'status')).toEqual([
      'submitted', 'in_review', 'needs_info', 'accepted', 'declined',
    ]);
    expect(await checkValues(db, 'submission_document', 'scan_status')).toEqual(['pending', 'clean', 'infected', 'skipped']);
    expect(await checkValues(db, 'business', 'source')).toEqual(expect.arrayContaining(['migration', 'portal', 'staff']));
  });

  test('fails loudly rather than returning nothing', async () => {
    await expect(checkValues(db, 'business', 'nonexistent')).rejects.toThrow(/no check constraint/);
    await expect(checkValues(db, 'business', 'legal_name')).rejects.toThrow(/no check constraint/);
    await expect(checkValues(db, 'no_such_table', 'status')).rejects.toThrow(/table "no_such_table" not found/);
  });

  test('reads the schema as migrated: every migration file is applied, and a later one wins', async () => {
    assertFullyMigrated(db); // executed files == files on disk, and at least 6
    expect(await tableNames(db)).toEqual(
      expect.arrayContaining(['tenant', 'business', 'submission', 'submission_document', 'app_session', 'upload_intent', 'auth_token', 'login_attempt']),
    );
    // created by the LAST migration (006): proves the loop ran to the end
    const fn = await db.query<{ n: number }>(`select count(*)::int n from pg_proc where proname = 'record_auth_event'`);
    expect(fn.rows[0]!.n).toBe(1);

    const dir = mkdtempSync(join(tmpdir(), 'portico-mig-'));
    try {
      cpSync(MIGRATIONS_DIR, dir, { recursive: true });
      writeFileSync(
        join(dir, '999_probe.sql'),
        `alter table submission drop constraint submission_status_check;
         alter table submission add constraint submission_status_check
           check (status in ('submitted','in_review','needs_info','accepted','declined','withdrawn'));`,
      );
      const probe = await createMigratedDb(dir);
      try {
        expect(await checkValues(probe, 'submission', 'status')).toEqual([
          'submitted', 'in_review', 'needs_info', 'accepted', 'declined', 'withdrawn',
        ]);
      } finally {
        await probe.close();
      }
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  test('a misnamed .sql file in the migrations directory is an error, not a skip', async () => {
    for (const bad of ['7_late.sql', '007-late.sql', '007_late.SQL', 'rls.sql']) {
      const dir = mkdtempSync(join(tmpdir(), 'portico-mig-'));
      try {
        writeFileSync(join(dir, '001_ok.sql'), 'select 1;');
        writeFileSync(join(dir, bad), 'select 1;');
        await expect(createMigratedDb(dir), bad).rejects.toThrow(/misnamed migration file.*expected NNN_name\.sql/);
      } finally {
        rmSync(dir, { recursive: true, force: true });
      }
    }
  });

  test('two value-list checks on one column is ambiguous: throws, naming both', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'portico-mig-'));
    try {
      cpSync(MIGRATIONS_DIR, dir, { recursive: true });
      writeFileSync(
        join(dir, '999_probe.sql'),
        `alter table submission add constraint submission_status_extra check (status in ('submitted','accepted'));`,
      );
      const probe = await createMigratedDb(dir);
      try {
        await expect(checkValues(probe, 'submission', 'status')).rejects.toThrow(
          /ambiguous.*submission_status_check.*submission_status_extra|ambiguous.*submission_status_extra.*submission_status_check/,
        );
      } finally {
        await probe.close();
      }
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  test('a migration PGlite cannot run is reported by file name', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'portico-mig-'));
    try {
      writeFileSync(join(dir, '001_bad.sql'), 'create table x (;');
      await expect(createMigratedDb(dir)).rejects.toThrow(/migration 001_bad\.sql failed/);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  test('reads both Lake Forest form definitions from the seed', () => {
    const forms = readFormDefinitions(formsSql);
    expect(forms.map((f) => f.key).sort()).toEqual(['commercial_registration', 'home_occupancy']);
    expect(formFields(forms.find((f) => f.key === 'home_occupancy')!).map((f) => f.key)).toContain('cert_ordinance');
  });
});

test.describe('synthetic Lake Forest dataset', () => {
  const forms = readFormDefinitions(formsSql);
  let ds: Dataset;
  test.beforeAll(() => {
    ds = generateLakeForest({ forms });
  });

  test('8,000 businesses with unique ids and unique legal names', () => {
    expect(ds.businesses).toHaveLength(8000);
    expect(new Set(ds.businesses.map((b) => b.id)).size).toBe(8000);
    expect(new Set(ds.businesses.map((b) => b.legal_name)).size).toBe(8000);
  });

  test('spread across two years: every one of the 24 months is populated', () => {
    const from = Date.parse('2024-11-27T00:00:00Z');
    const to = Date.parse('2026-11-26T23:59:59Z');
    const outOfRange = ds.businesses.filter((b) => {
      const t = Date.parse(b.created_at);
      return t < from || t > to || Date.parse(b.updated_at) < t;
    });
    expect(outOfRange.map((b) => b.id)).toEqual([]);
    expect(new Set(ds.businesses.map((b) => b.created_at.slice(0, 7))).size).toBeGreaterThanOrEqual(24);
  });

  test('mixed statuses: every allowed value appears, and nothing outside the schema', async () => {
    const bizAllowed = await checkValues(db, 'business', 'status');
    const subAllowed = await checkValues(db, 'submission', 'status');
    const srcAllowed = await checkValues(db, 'business', 'source');
    expect(bizAllowed.length).toBeGreaterThan(0);
    expect(subAllowed.length).toBeGreaterThan(0);
    expect(new Set(ds.businesses.map((b) => b.status))).toEqual(new Set(bizAllowed));
    expect(new Set(ds.submissions.map((s) => s.status))).toEqual(new Set(subAllowed));
    expect(ds.businesses.filter((b) => !srcAllowed.includes(b.source))).toEqual([]);
    // a realistic mix, not a token sprinkle: the dominant status is not everything
    const active = ds.businesses.filter((b) => b.status === 'active').length;
    expect(active / 8000).toBeGreaterThan(0.6);
    expect(active / 8000).toBeLessThan(0.9);
  });

  test('older submissions are mostly decided, recent ones mostly open', () => {
    const open = new Set(['submitted', 'in_review', 'needs_info']);
    const sorted = [...ds.submissions].sort((a, b) => a.submitted_at.localeCompare(b.submitted_at));
    const q = Math.floor(sorted.length / 4);
    const openShare = (xs: typeof sorted) => xs.filter((s) => open.has(s.status)).length / xs.length;
    expect(openShare(sorted.slice(0, q))).toBeLessThan(openShare(sorted.slice(-q)));
  });

  test('~300 businesses carry attachments, only on forms that accept files', () => {
    const subById = new Map(ds.submissions.map((s) => [s.id, s]));
    const bizWithDocs = new Set(ds.documents.map((d) => subById.get(d.submission_id)!.business_id));
    expect(bizWithDocs.size).toBe(300);
    const fileForms = new Set(forms.filter((f) => formFields(f).some((x) => x.type === 'file_multi')).map((f) => f.key));
    expect(ds.documents.filter((d) => !fileForms.has(subById.get(d.submission_id)!.form_key))).toEqual([]);
  });

  test('documents satisfy the schema and the form accept list', async () => {
    const fileField = formFields(forms.find((f) => f.key === 'commercial_registration')!).find((f) => f.type === 'file_multi')!;
    const scanAllowed = await checkValues(db, 'submission_document', 'scan_status');
    const bad = ds.documents.filter(
      (d) =>
        d.byte_size <= 0 ||
        d.byte_size > fileField.max_bytes! ||
        !fileField.accept!.includes(d.content_type) ||
        !scanAllowed.includes(d.scan_status) ||
        !/^[0-9a-f]{64}$/.test(d.checksum) ||
        d.storage_key.includes(d.filename), // never derived from the filename
    );
    expect(bad).toEqual([]);
    const perSub = new Map<string, number>();
    for (const d of ds.documents) perSub.set(d.submission_id, (perSub.get(d.submission_id) ?? 0) + 1);
    expect(new Set(ds.documents.map((d) => d.storage_key)).size).toBe(ds.documents.length);
    expect(Math.max(...perSub.values())).toBeLessThanOrEqual(fileField.max_files!);
  });

  test('submission data matches its form: no unknown keys, every required field present', () => {
    const problems: string[] = [];
    for (const s of ds.submissions) {
      const fields = formFields(forms.find((f) => f.key === s.form_key)!);
      const keys = new Set(fields.map((f) => f.key));
      for (const k of Object.keys(s.data)) if (!keys.has(k)) problems.push(`${s.id}: unknown ${s.form_key}.${k}`);
      for (const f of fields) if (f.required && !(f.key in s.data)) problems.push(`${s.id}: missing ${s.form_key}.${f.key}`);
    }
    expect(problems).toEqual([]);
  });

  test('migrated records are unclaimed: no account, source "migration"', () => {
    const migrated = ds.businesses.filter((b) => b.source === 'migration');
    expect(migrated.length / 8000).toBeGreaterThan(0.5);
    expect(ds.businesses.every((b) => b.account_id === null)).toBe(true);
  });

  test('clearly synthetic: reserved email domains, fictional 555-01xx phones, marked names', () => {
    const notSynthetic = ds.businesses.filter(
      (b) =>
        !/@[a-z0-9-]+\.example$/.test(b.contact_email) || // RFC 2606 reserved
        (b.contact_phone !== null && !/^\(949\) 555-01\d\d$/.test(b.contact_phone)) || // reserved fictional range
        (b.website !== null && !/^https:\/\/[a-z0-9-]+\.example$/.test(b.website)),
    );
    expect(notSynthetic).toEqual([]);
    expect(ds.meta.synthetic).toBe(true);
  });

  test('deterministic for a seed, different across seeds', () => {
    const again = generateLakeForest({ forms });
    expect(again.businesses.slice(0, 50)).toEqual(ds.businesses.slice(0, 50));
    expect(again.documents).toEqual(ds.documents);
    const other = generateLakeForest({ forms, seed: 7 });
    expect(other.businesses[0]!.legal_name).not.toBe(ds.businesses[0]!.legal_name);
  });

  test('scales down for fast fixtures', () => {
    const small = generateLakeForest({ forms, businesses: 40, withAttachments: 5 });
    expect(small.businesses).toHaveLength(40);
    expect(new Set(small.documents.map((d) => d.submission_id)).size).toBe(5);
  });
});

test.describe('SQL output', () => {
  const forms = readFormDefinitions(formsSql);
  const sql = toSql(generateLakeForest({ forms, businesses: 40, withAttachments: 5 }));

  test('one transaction, tenant context from the resolver, idempotent inserts', () => {
    expect(sql.match(/^begin;$/gm)).toHaveLength(1);
    expect(sql.trimEnd().endsWith('commit;')).toBe(true);
    expect(sql).toContain("set_config('app.tenant_id', (select id::text from resolve_tenant('lakeforest')), true)");
    expect(sql).not.toMatch(/insert into \w+ [^;]*;(?<!on conflict \(id\) do nothing;)/);
  });

  test('string values are escaped', () => {
    const tricky = generateLakeForest({ forms, businesses: 3, withAttachments: 1 });
    tricky.businesses[0]!.legal_name = "O'Malley's Synthetic Bakery";
    expect(toSql(tricky)).toContain("'O''Malley''s Synthetic Bakery'");
  });
});
