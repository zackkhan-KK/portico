import { chmodSync, mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * bin/count-probe.sh checks that the request-limits spec counts what the app writes: the same database, the same attachment root (owner-only),
 * the same body deadline. Without it a "stores nothing" assertion could pass because it counted the wrong place.
 * The database query is skipped here (PORTICO_PROBE_NO_DB=1); CI runs the real one.
 */
const script = join(REPO_ROOT, 'bin', 'count-probe.sh');

function scene(opts: { db?: string; deadline?: string; mode?: number; logRoot?: string } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'count-probe-'));
  const root = join(dir, 'attachments');
  mkdirSync(root);
  chmodSync(root, opts.mode ?? 0o700);
  const log = join(dir, 'serve.log');
  writeFileSync(log, `database ${opts.db ?? 'portico_ci_app'}, work dir ${dir}, outbox ${dir}/outbox, attachments ${opts.logRoot ?? root}, body deadline ${opts.deadline ?? '5'}\nNow listening on: https://localhost:7443\n`);
  return { dir, root, log };
}

function probe(args: string[], env: Record<string, string> = {}) {
  const r = spawnSync('bash', [script, ...args], {
    encoding: 'utf8',
    env: { PATH: process.env.PATH ?? '', PORTICO_PROBE_NO_DB: '1', DATABASE_URL: 'postgresql://u:p@localhost:5432/portico_ci_app', PORTICO_BODY_DEADLINE_SECONDS: '5', ...env },
  });
  return { status: r.status, out: `${r.stdout}${r.stderr}` };
}

test.describe('count probe (bin/count-probe.sh)', () => {
  test('everything agrees: ok', () => {
    const s = scene();
    const r = probe([s.log, s.root]);
    expect(r.out).toContain('count probe ok');
    expect(r.status).toBe(0);
  });

  test('the spec would count another database than the app writes to', () => {
    const s = scene({ db: 'portico_other' });
    const r = probe([s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain("names database 'portico_ci_app', the app writes to 'portico_other'");
  });

  test('DATABASE_URL unset: the spec would count nothing', () => {
    const s = scene();
    const r = probe([s.log, s.root], { DATABASE_URL: '' });
    expect(r.status).toBe(1);
    expect(r.out).toContain('DATABASE_URL is not set');
  });

  test('the spec would count another directory than the app stores into', () => {
    const s = scene();
    const r = probe([s.log, join(s.dir, 'elsewhere')]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('the app stores under');
  });

  test('an attachment root that is not owner-only is refused (the app would not start on it)', () => {
    const s = scene({ mode: 0o755 });
    const r = probe([s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('is mode 755');
  });

  test('a body deadline that differs from the one the app runs with', () => {
    const s = scene({ deadline: '300' });
    const r = probe([s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain("PORTICO_BODY_DEADLINE_SECONDS is 5, the app runs with '300'");
  });

  test('no deadline in the environment: nothing to compare, still ok', () => {
    const s = scene({ deadline: 'default' });
    const r = probe([s.log, s.root], { PORTICO_BODY_DEADLINE_SECONDS: '' });
    expect(r.status).toBe(0);
  });

  test('a serve log without the database line: the app never started', () => {
    const s = scene();
    writeFileSync(s.log, 'Unhandled exception.\n');
    const r = probe([s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain("no 'database ...' line");
  });

  test('usage', () => {
    expect(probe([]).status).toBe(64);
  });
});
