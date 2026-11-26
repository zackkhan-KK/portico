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

export function migrationFiles(dir = MIGRATIONS_DIR): string[] {
  return readdirSync(dir)
    .filter((f) => f.endsWith('.sql'))
    .sort();
}

/** Fresh PGlite with every migration applied in order. A failure names the file. */
export async function createMigratedDb(dir = MIGRATIONS_DIR): Promise<PGlite> {
  const db = await PGlite.create({ extensions: { citext, pgcrypto } });
  try {
    for (const f of migrationFiles(dir)) {
      try {
        await db.exec(readFileSync(join(dir, f), 'utf8'));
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
  const r = await db.query<{ def: string }>(
    `select pg_get_constraintdef(c.oid) as def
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
  for (const { def } of r.rows) {
    if (!/= ANY \(\(?ARRAY\[/i.test(def)) continue;
    const values = [...def.matchAll(/'((?:[^']|'')*)'/g)].map((m) => m[1]!.replaceAll("''", "'"));
    if (values.length > 0) return values;
  }
  throw new Error(`no check constraint on ${table}.${column}`);
}
