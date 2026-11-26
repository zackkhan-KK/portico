/** Read `check (col in ('a','b'))` value lists from a migration, so generated data tracks the schema. */
export function checkValues(schemaSql: string, table: string, column: string): string[] {
  const block = new RegExp(`create table ${table} \\(([\\s\\S]*?)\\n\\);`, 'i').exec(schemaSql)?.[1];
  if (!block) throw new Error(`table "${table}" not found in schema`);
  const m = new RegExp(`check\\s*\\(\\s*${column}\\s+in\\s*\\(([^)]*)\\)\\s*\\)`, 'i').exec(block);
  if (!m) throw new Error(`no check constraint on ${table}.${column}`);
  return [...m[1]!.matchAll(/'([^']*)'/g)].map((v) => v[1]!);
}
