import { chmodSync, mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * bin/count-probe.sh checks that the request-limits spec counts what the APP writes. It believes the app's own startup lines and its live connections,
 * never the serve script's echo (followup-1 round 1, item 7). A stub `psql` on PATH stands in for the database; STUB_PSQL says how it answers.
 */
// COUNT_PROBE_SCRIPT points the spec at another copy of the probe (used to record the red run against the probe as it was before item 7).
const script = process.env.COUNT_PROBE_SCRIPT ?? join(REPO_ROOT, 'bin', 'count-probe.sh');

type Opts = { appRoot?: string | null; appDeadline?: string | null; mode?: number; extraLog?: string };

function scene(opts: Opts = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'count-probe-'));
  const root = join(dir, 'attachments');
  mkdirSync(root);
  chmodSync(root, opts.mode ?? 0o700);
  const bin = join(dir, 'bin');
  mkdirSync(bin);
  // psql stub: the pg_stat_activity question is answered by STUB_CONNS (default 3); a count(*) question by STUB_COUNT (default 0), or fails when STUB_PSQL=error.
  writeFileSync(join(bin, 'psql'), [
    '#!/usr/bin/env bash',
    'q="$*"',
    'if [[ "$q" == *pg_stat_activity* ]]; then echo "${STUB_CONNS:-3}"; exit 0; fi',
    'if [[ "${STUB_PSQL:-ok}" == error ]]; then echo "ERROR:  relation \\"submission\\" does not exist"; exit 2; fi',
    'echo "${STUB_COUNT:-0}"',
  ].join('\n') + '\n');
  chmodSync(join(bin, 'psql'), 0o755);
  const log = join(dir, 'app.log');
  const lines = ['info: Microsoft.Hosting.Lifetime[14]', '      Now listening on: https://localhost:7443'];
  // What the SERVE SCRIPT echoes. The probe must not believe it.
  lines.push(`database portico_ci_app, work dir ${dir}, outbox ${dir}/outbox, attachments ${root}, body deadline 5`);
  if (opts.appRoot !== null) lines.push(`info: Portico.Config[0] Attachments:RootPath=${opts.appRoot ?? root}`);
  if (opts.appDeadline !== null) lines.push(`info: Portico.Config[0] Intake:BodyDeadlineSeconds=${opts.appDeadline ?? '5'}`);
  if (opts.extraLog) lines.push(opts.extraLog);
  writeFileSync(log, lines.join('\n') + '\n');
  return { dir, root, log, bin };
}

function probe(s: { bin: string }, args: string[], env: Record<string, string> = {}) {
  const r = spawnSync('bash', [script, ...args], {
    encoding: 'utf8',
    env: { PATH: `${s.bin}:${process.env.PATH ?? ''}`, DATABASE_URL: 'postgresql://u:p@localhost:5432/portico_ci_app', PORTICO_BODY_DEADLINE_SECONDS: '5', ...env },
  });
  return { status: r.status, out: `${r.stdout}${r.stderr}` };
}

const ledger = (dir: string, names: string[]) => { const f = join(dir, 'unverified.txt'); writeFileSync(f, `# test ledger\n${names.join('\n')}\n`); return f; };

test.describe('count probe (bin/count-probe.sh): item 7, the probe reads the app', () => {
  test('the app logs both lines and they agree: ok', () => {
    const s = scene();
    const r = probe(s, [s.log, s.root]);
    expect(r.out).toContain('count probe ok');
    expect(r.status).toBe(0);
  });

  test('the app says it runs with another deadline than the spec assumes', () => {
    const s = scene({ appDeadline: '300' });
    const r = probe(s, [s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('PORTICO_BODY_DEADLINE_SECONDS is 5, the app says it runs with 300');
  });

  test('the app says it stores somewhere else than the directory the spec counts', () => {
    const s = scene({ appRoot: '/data/elsewhere' });
    const r = probe(s, [s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain("the app says it stores under '/data/elsewhere'");
  });

  test('the serve script\'s own echo is not believed: with no startup lines from the app both checks are UNVERIFIED and the run fails', () => {
    const s = scene({ appRoot: null, appDeadline: null });
    const r = probe(s, [s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('UNVERIFIED attachments-root');
    expect(r.out).toContain('UNVERIFIED deadline');
    expect(r.out).toContain('2 check(s) could not be verified');
  });

  test('unverified checks that the ledger lists are accepted, and say so', () => {
    const s = scene({ appRoot: null, appDeadline: null });
    const r = probe(s, ['--expected-unverified', ledger(s.dir, ['attachments-root', 'deadline']), s.log, s.root]);
    expect(r.status).toBe(0);
    expect(r.out).toContain('unverified: attachments-root deadline');
  });

  test('a gap the ledger does not list fails', () => {
    const s = scene({ appRoot: null, appDeadline: null });
    const r = probe(s, ['--expected-unverified', ledger(s.dir, ['deadline']), s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('attachments-root is unverified and is not in');
  });

  test('a check the app can now prove must come off the ledger', () => {
    const s = scene({ appDeadline: null });   // the app logs the root, not the deadline
    const r = probe(s, ['--expected-unverified', ledger(s.dir, ['attachments-root', 'deadline']), s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('attachments-root is listed as unverified');
    expect(r.out).toContain('the app now proves it');
  });

  test('PORTICO_BODY_DEADLINE_SECONDS unset in CI is a failure; unset outside CI is not', () => {
    const s = scene({ appDeadline: null });
    const inCi = probe(s, ['--expected-unverified', ledger(s.dir, ['deadline']), s.log, s.root], { PORTICO_BODY_DEADLINE_SECONDS: '', CI: 'true' });
    expect(inCi.status).toBe(1);
    expect(inCi.out).toContain('PORTICO_BODY_DEADLINE_SECONDS is not set in CI');
    const local = probe(s, [s.log, s.root], { PORTICO_BODY_DEADLINE_SECONDS: '' });
    expect(local.status).toBe(0);
  });

  test('the app holds no connection to the database the spec counts', () => {
    const s = scene();
    const r = probe(s, [s.log, s.root], { STUB_CONNS: '0' });
    expect(r.status).toBe(1);
    expect(r.out).toContain('holds no connection to the database in DATABASE_URL');
  });

  test('DATABASE_URL unset: the spec would count nothing', () => {
    const s = scene();
    const r = probe(s, [s.log, s.root], { DATABASE_URL: '' });
    expect(r.status).toBe(1);
    expect(r.out).toContain('DATABASE_URL is not set');
  });

  test('an attachment root that is not owner-only is refused (the app would not start on it)', () => {
    const s = scene({ mode: 0o755 });
    const r = probe(s, [s.log, s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('is mode 755');
  });

  // item 8: the tables the spec counts must answer a count (a stub psql on PATH stands in for the database)
  test('check 4, green: the three tables answer a count', () => {
    const s = scene();
    const r = probe(s, [s.log, s.root], { STUB_PSQL: 'ok', STUB_COUNT: '7' });
    expect(r.status).toBe(0);
    expect(r.out).toContain('count probe ok');
  });

  test('check 4, red: psql answers an ERROR for the tables (a wrong database, a missing migration)', () => {
    const s = scene();
    const r = probe(s, [s.log, s.root], { STUB_PSQL: 'error' });
    expect(r.status).toBe(1);
    expect(r.out).toContain('select count(*) from submission did not answer an integer: ERROR:');
    expect(r.out).toContain('select count(*) from upload_intent did not answer an integer');
  });

  test('the attachment root is a regular file, not a directory', () => {
    const s = scene();
    const file = join(s.dir, 'attachments-file');
    writeFileSync(file, 'not a directory');
    const r = probe(s, [s.log, file], { PORTICO_BODY_DEADLINE_SECONDS: '5' });
    expect(r.status).toBe(1);
    expect(r.out).toContain(`${file} is not a directory`);
  });

  test('the attachment root does not exist at all', () => {
    const s = scene();
    const r = probe(s, [s.log, join(s.dir, 'missing')]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('is not a directory');
  });

  test('no app log: the app never started', () => {
    const s = scene();
    const r = probe(s, [join(s.dir, 'nope.log'), s.root]);
    expect(r.status).toBe(1);
    expect(r.out).toContain('does not exist');
  });

  test('usage', () => {
    const s = scene();
    expect(probe(s, []).status).toBe(64);
    expect(probe(s, ['--no-such-option', s.log, s.root]).status).toBe(64);
  });
});
