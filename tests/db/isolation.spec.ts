import { test, expect } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { PGlite } from '@electric-sql/pglite';
import { citext } from '@electric-sql/pglite/contrib/citext';
import { pgcrypto } from '@electric-sql/pglite/contrib/pgcrypto';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * Runs db/tests/isolation_test.sql with a real exit status. It must run on a
 * database holding ONLY db/seed/000_test_fixture.sql: loaded after the Lake
 * Forest seed (as setup.sh does) the fixture's tenant insert collides and the
 * suite fails, which setup.sh hides (OPEN-ISSUES.md, "setup.sh masks failures").
 */
const read = (p: string) => readFileSync(join(REPO_ROOT, p), 'utf8');
const withoutPsqlMeta = (sql: string) => sql.split('\n').filter((l) => !l.startsWith('\\')).join('\n');

test('the ten database isolation assertions pass on a fixture-only database', async () => {
  const db = await PGlite.create({ extensions: { citext, pgcrypto } });
  try {
    await db.exec(read('db/migrations/001_schema.sql'));
    await db.exec(read('db/migrations/002_rls.sql'));
    await db.exec(read('db/seed/000_test_fixture.sql'));
    const notices: string[] = [];
    await db.exec(withoutPsqlMeta(read('db/tests/isolation_test.sql')), {
      onNotice: (n: { message?: string }) => void notices.push(n.message ?? ''),
    } as never);
    expect(notices.filter((n) => n.startsWith('pass'))).toHaveLength(10);
  } finally {
    await db.close();
  }
});
