import { chmodSync, existsSync, writeFileSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * db/tests/mutation-ledger-red.sh is a PROOF. A proof that measures nothing must not say it passed. It used `OUT=$(mkdir -p "${1:?out dir}" ...)`: the `:?` only
 * killed the command substitution, so with no argument the script carried on, wrote /ledger-red.txt and exited 0 (followup-1 round 1, blocker 3).
 * LEDGER_RED_SCRIPT points the spec at another copy of the script (used to record the red run against the old one).
 */
const script = process.env.LEDGER_RED_SCRIPT ?? join(REPO_ROOT, 'db', 'tests', 'mutation-ledger-red.sh');
const run = (args: string[], env: Record<string, string> = {}) =>
  spawnSync('bash', [script, ...args], { encoding: 'utf8', timeout: 110_000, env: { PATH: process.env.PATH ?? '', TMPDIR: process.env.TMPDIR ?? '/tmp', ...env } });

test.describe('mutation-ledger-red.sh without something to measure', () => {
  test('no argument: usage, exit 64, and nothing written to the filesystem root', () => {
    const rootFile = '/ledger-red.txt';
    const before = existsSync(rootFile);
    const r = run([]);
    expect(r.status, `stdout: ${r.stdout}`).toBe(64);
    expect(r.stderr).toContain('usage: db/tests/mutation-ledger-red.sh <out-dir>');
    expect(existsSync(rootFile) && !before, 'it must not have created /ledger-red.txt').toBe(false);
  });

  test('an empty argument is the same usage error', () => {
    expect(run(['']).status).toBe(64);
  });

  test('two arguments are a usage error too', () => {
    expect(run(['a', 'b']).status).toBe(64);
  });

  // The cases are read from a here-document, so anything inside the loop that reads standard input eats the cases that have not run yet. The run is then SHORT, and a
  // short run is a failure, whatever the cases that did run said (followup-1 round 2, item 5). LEDGER_RED_GATE stands a stub in for the gate.
  test('a gate that swallows stdin makes the run short: FAIL, "ran 1 of 9 cases", exit 1', async ({}, testInfo) => {
    const stub = testInfo.outputPath('swallow-gate.sh');
    writeFileSync(stub, '#!/usr/bin/env bash\ncat > /dev/null\nexit 0\n');
    chmodSync(stub, 0o755);
    const r = run([testInfo.outputPath('out-swallow')], { LEDGER_RED_GATE: stub });
    expect(r.status, `stdout: ${r.stdout.slice(-400)}`).toBe(1);
    expect(r.stdout).toContain('LEDGER RED PROOF: FAIL (ran 1 of 9 cases');
    expect(r.stdout).not.toContain('LEDGER RED PROOF: PASS');
  });

  test('cases that cannot run (no database) are a FAIL with a non-zero exit, never a pass', async ({}, testInfo) => {
    const out = testInfo.outputPath('ledger-red-out');
    // PGHOST names a host that does not exist: every gate run fails at once, so every case misbehaves.
    const r = run([out], { PGHOST: 'no-such-host.invalid', PGUSER: 'postgres', PGPASSWORD: 'x', PGCONNECT_TIMEOUT: '2' });
    expect(r.status, `stdout: ${r.stdout.slice(-400)}`).toBe(1);
    expect(r.stdout).toContain('LEDGER RED PROOF: FAIL');
    expect(r.stdout).not.toContain('LEDGER RED PROOF: PASS');
  });
});
