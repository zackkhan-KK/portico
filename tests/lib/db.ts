import { execFileSync } from 'node:child_process';

/**
 * Read-only queries against the app database, for asserting side effects the
 * API does not expose (audit rows). Uses psql and $DATABASE_URL, which must be a
 * role that can read audit_event across RLS (the migration role in test envs).
 */
export function queryRows<T = Record<string, unknown>>(sql: string): T[] {
  const url = process.env.DATABASE_URL;
  if (!url) throw new Error('DATABASE_URL not set');
  const out = execFileSync('psql', [url, '-v', 'ON_ERROR_STOP=1', '-Atc', `select coalesce(json_agg(t), '[]') from (${sql}) t`], {
    encoding: 'utf8',
  });
  return JSON.parse(out.trim()) as T[];
}
