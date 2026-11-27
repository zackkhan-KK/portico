import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { execFileSync, spawnSync } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * bin/check-registration.sh lists db/tests/mutation-ledger-red.sh as a MANUAL PROOF (followup-1 round 1, item 5): a job of the workflow must run it
 * (workflow_dispatch and nightly), and that job must not be one of the `gate` job's needs. This builds a copy of the repository (the files git knows
 * about, tracked or not-ignored) and runs the guard against it, once as it is and once for each way the arrangement can break.
 */
function copyOfRepo(): string {
  const dir = mkdtempSync(join(tmpdir(), 'reg-manual-'));
  const list = execFileSync('git', ['ls-files', '-z', '--cached', '--others', '--exclude-standard'], { cwd: REPO_ROOT, maxBuffer: 1 << 28 });
  const names = list.toString('utf8').split('\0').filter(Boolean);
  // artifacts/ is evidence, not something the guard reads (and it holds the gate's run directories, which come and go while a proof runs).
  const existing = names.filter((n) => !n.startsWith('artifacts/') && spawnSync('test', ['-e', join(REPO_ROOT, n)]).status === 0);
  execFileSync('tar', ['-cf', join(dir, 'files.tar'), '-C', REPO_ROOT, '-T', '-'], { input: existing.join('\n') + '\n' });
  execFileSync('tar', ['-xf', join(dir, 'files.tar'), '-C', dir]);
  execFileSync('git', ['init', '-q'], { cwd: dir });
  execFileSync('git', ['add', '-A', '--', '.', ':!files.tar'], { cwd: dir });
  return dir;
}

// REGISTRATION_GUARD points the spec at another copy of the guard (used to record the red run against the guard as it was before manual proofs existed).
const GUARD = process.env.REGISTRATION_GUARD ?? join(REPO_ROOT, 'bin', 'check-registration.sh');
const guard = (root: string) => spawnSync('bash', [GUARD], { encoding: 'utf8', env: { PATH: process.env.PATH ?? '', REGISTRATION_ROOT: root } });
const WF = '.github/workflows/portico-tests.yml';

test.describe('registration guard: manual proofs', () => {
  test('as committed, the guard passes', () => {
    const r = guard(copyOfRepo());
    expect(r.stderr + r.stdout).toContain('registration ok');
    expect(r.status).toBe(0);
  });

  test('the workflow no longer runs the ledger red proof: the guard fails and names it', () => {
    const root = copyOfRepo();
    const wf = readFileSync(join(root, WF), 'utf8');
    expect(wf).toContain('db/tests/mutation-ledger-red.sh');
    writeFileSync(join(root, WF), wf.replaceAll('db/tests/mutation-ledger-red.sh', 'echo skipped-the-proof'));
    const r = guard(root);
    expect(r.status).toBe(1);
    expect(r.stderr + r.stdout).toContain('db/tests/mutation-ledger-red.sh is a manual proof');
  });

  test('the ledger-red job added to the gate job\'s needs: the guard fails', () => {
    const root = copyOfRepo();
    const wf = readFileSync(join(root, WF), 'utf8');
    const edited = wf.replace(/(\n  gate:[\s\S]*?\n    needs: \[[^\]]*)\]/, '$1, ledger-red]');
    expect(edited).not.toBe(wf);
    writeFileSync(join(root, WF), edited);
    const r = guard(root);
    expect(r.status).toBe(1);
    expect(r.stderr + r.stdout).toContain('must not block a merge');
  });

  test('the same, with the gate job\'s needs written as a BLOCK: the guard fails too', () => {
    const root = copyOfRepo();
    const wf = readFileSync(join(root, WF), 'utf8');
    const edited = wf.replace(/(\n  gate:[\s\S]*?\n)    needs: \[([^\]]*)\]/, (_m, head: string, list: string) => `${head}    needs:\n${[...list.split(',').map((s) => s.trim()), 'ledger-red'].map((n) => `      - ${n}`).join('\n')}`);
    expect(edited).not.toBe(wf);
    expect(edited).toContain('      - ledger-red');
    writeFileSync(join(root, WF), edited);
    const r = guard(root);
    expect(r.status).toBe(1);
    expect(r.stderr + r.stdout).toContain('must not block a merge');
  });

  test('the gate job\'s needs as a block WITHOUT ledger-red: the guard passes (the block form is read, not mistaken for an empty line)', () => {
    const root = copyOfRepo();
    const wf = readFileSync(join(root, WF), 'utf8');
    const edited = wf.replace(/(\n  gate:[\s\S]*?\n)    needs: \[([^\]]*)\]/, (_m, head: string, list: string) => `${head}    needs:\n${list.split(',').map((s) => s.trim()).map((n) => `      - ${n}`).join('\n')}`);
    expect(edited).not.toBe(wf);
    writeFileSync(join(root, WF), edited);
    const r = guard(root);
    expect(r.stderr + r.stdout).toContain('registration ok');
    expect(r.status).toBe(0);
  });

  test('the proof script itself is gone: the guard fails', () => {
    const root = copyOfRepo();
    execFileSync('rm', [join(root, 'db', 'tests', 'mutation-ledger-red.sh')]);
    const r = guard(root);
    expect(r.status).toBe(1);
    expect(r.stderr + r.stdout).toContain('listed as a manual proof but does not exist');
  });
});
