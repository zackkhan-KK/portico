import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { PGlite } from '@electric-sql/pglite';
import { citext } from '@electric-sql/pglite/contrib/citext';
import { pgcrypto } from '@electric-sql/pglite/contrib/pgcrypto';
import { REPO_ROOT } from './paths.ts';

/**
 * Reads the schema from a MIGRATED database, not from the text of the migration
 * files. Every file in db/migrations/ is applied in filename order to an
 * in-process Postgres (PGlite); allowed values and tables are then read from the
 * catalogs, so they reflect whatever the full migration history produces.
 */
export const MIGRATIONS_DIR = join(REPO_ROOT, 'db/migrations');

const MIGRATION_NAME = /^\d{3}_.+\.sql$/;

/**
 * Migration files in apply order. Every `.sql` file (any letter case) must be named
 * NNN_name.sql, so a misnamed file fails loudly instead of being skipped.
 */
export function migrationFiles(dir = MIGRATIONS_DIR): string[] {
  const sqlFiles = readdirSync(dir).filter((f) => f.toLowerCase().endsWith('.sql'));
  const bad = sqlFiles.filter((f) => !MIGRATION_NAME.test(f));
  if (bad.length > 0) throw new Error(`misnamed migration file(s) in ${dir}, expected NNN_name.sql: ${bad.join(', ')}`);
  return sqlFiles.sort();
}

const applied = new WeakMap<PGlite, string[]>();

/** Files createMigratedDb actually executed against this database, in order. */
export function appliedMigrations(db: PGlite): string[] {
  const files = applied.get(db);
  if (!files) throw new Error('database was not created by createMigratedDb');
  return [...files];
}

/** Fresh PGlite with every migration applied in order. A failure names the file. */
export async function createMigratedDb(dir = MIGRATIONS_DIR): Promise<PGlite> {
  const files = migrationFiles(dir);
  const db = await PGlite.create({ extensions: { citext, pgcrypto } });
  const done: string[] = [];
  applied.set(db, done);
  try {
    for (const f of files) {
      try {
        await db.exec(readFileSync(join(dir, f), 'utf8'));
        done.push(f);
      } catch (e) {
        throw new Error(`migration ${f} failed in PGlite: ${(e as Error).message}`, { cause: e });
      }
    }
  } catch (e) {
    await db.close();
    throw e;
  }
  return db;
}

/** Tables in the public schema of the migrated database. */
export async function tableNames(db: PGlite): Promise<string[]> {
  const r = await db.query<{ table_name: string }>(
    `select table_name from information_schema.tables
      where table_schema = 'public' and table_type = 'BASE TABLE' order by table_name`,
  );
  return r.rows.map((x) => x.table_name);
}

/**
 * Allowed values of a `check (col in (...))` constraint on public.<table>.<column>,
 * in declaration order. Considers only single-column CHECK constraints on that
 * column. Throws if the table is absent or the column has no value-list check, so
 * an empty result can never pass silently.
 */
export async function checkValues(db: PGlite, table: string, column: string): Promise<string[]> {
  if (!(await tableNames(db)).includes(table)) throw new Error(`table "${table}" not found in migrated schema`);
  const r = await db.query<{ conname: string; def: string }>(
    `select c.conname, pg_get_constraintdef(c.oid) as def
       from pg_constraint c
       join pg_class t on t.oid = c.conrelid
       join pg_namespace n on n.oid = t.relnamespace
       join pg_attribute a on a.attrelid = t.oid and a.attnum = c.conkey[1]
      where c.contype = 'c' and n.nspname = 'public' and t.relname = $1
        and array_length(c.conkey, 1) = 1 and a.attname = $2
      order by c.conname`,
    [table, column],
  );
  // `col IN ('a','b')` is stored as `col = ANY (ARRAY['a'::text, 'b'::text])`
  const lists = r.rows
    .filter(({ def }) => /= ANY \(\(?ARRAY\[/i.test(def))
    .map(({ conname, def }) => ({
      conname,
      values: [...def.matchAll(/'((?:[^']|'')*)'/g)].map((m) => m[1]!.replaceAll("''", "'")),
    }))
    .filter((l) => l.values.length > 0);
  if (lists.length > 1) {
    throw new Error(
      `ambiguous: ${lists.length} value-list check constraints on ${table}.${column}: ` +
        lists.map((l) => `${l.conname} (${l.values.join(', ')})`).join('; '),
    );
  }
  if (lists.length === 0) throw new Error(`no check constraint on ${table}.${column}`);
  return lists[0]!.values;
}

/**
 * Throws unless the database holds every migration file in the directory. Compares
 * what the loader executed with what is on disk, so a loader that stops early (or a
 * new 007 that is never reached) cannot pass.
 */
export function assertFullyMigrated(db: PGlite, dir = MIGRATIONS_DIR): void {
  const want = migrationFiles(dir);
  const got = appliedMigrations(db);
  if (want.length < 6) throw new Error(`expected at least 6 migrations, found ${want.length}`);
  if (got.join() !== want.join()) throw new Error(`migrated ${got.length}/${want.length}: applied [${got}], expected [${want}]`);
}
