import { spawnSync } from 'node:child_process';
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * deploy/proof/run-all.sh ends by taking its Compose project down. It used to call `prove.sh down`, which reads the DEFAULT project (portico-proof) and an
 * env file that is gone by then, so it failed silently (stderr and stdout went to /dev/null) and the run left portico-w6proof up: app, scanner, clamd and db.
 * deploy/proof/teardown.sh is project-scoped, and it proves the project is gone by label (containers, networks, volumes), and fails LOUDLY if anything is left.
 * Docker is replaced by a stub (the DOCKER variable), so none of this starts a container.
 */
const teardown = join(REPO_ROOT, 'deploy', 'proof', 'teardown.sh');
const runAll = join(REPO_ROOT, 'deploy', 'proof', 'run-all.sh');

type Leftover = { containers?: string; networks?: string; volumes?: string; downExit?: number };

// A stub `docker`: `compose ... down` exits downExit (and removes nothing); `ps`, `network ls`, `volume ls` print the leftover lists. Every call is recorded.
function run(project: string, left: Leftover = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'teardown-spec-'));
  const stub = join(dir, 'docker');
  const calls = join(dir, 'calls');
  writeFileSync(stub, [
    '#!/usr/bin/env bash',
    `echo "$*" >> '${calls}'`,
    'case "$1" in',
    `  compose) exit ${left.downExit ?? 0} ;;`,
    `  ps) printf '%s' '${left.containers ?? ''}' ;;`,
    `  network) printf '%s' '${left.networks ?? ''}' ;;`,
    `  volume) printf '%s' '${left.volumes ?? ''}' ;;`,
    '  *) exit 99 ;;',
    'esac',
    '',
  ].join('\n'));
  chmodSync(stub, 0o755);
  const r = spawnSync('bash', [teardown, project], { env: { PATH: process.env.PATH ?? '', DOCKER: stub }, encoding: 'utf8' });
  let log = '';
  try { log = readFileSync(calls, 'utf8'); } catch { /* the stub was never called */ }
  rmSync(dir, { recursive: true, force: true });
  return { status: r.status, out: `${r.stdout}${r.stderr}`, log };
}

test.describe('proof teardown (deploy/proof/teardown.sh)', () => {
  test('a clean project: exit 0, taken down by its own name with volumes and orphans, and checked by label', () => {
    const r = run('portico-w6proof');
    expect(r.status).toBe(0);
    expect(r.log).toContain('compose -p portico-w6proof down -v --remove-orphans');
    for (const what of ['ps -a', 'network ls', 'volume ls']) expect(r.log).toContain(what);
    expect(r.log).toContain('label=com.docker.compose.project=portico-w6proof');
  });

  test('a container left behind fails loudly and names it', () => {
    const r = run('portico-w6proof', { containers: '2c673f08c653\n' });
    expect(r.status).not.toBe(0);
    expect(r.out).toContain('TEARDOWN FAILED');
    expect(r.out).toContain('2c673f08c653');
  });

  test('a network left behind fails', () => {
    const r = run('portico-w6proof', { networks: 'abc123\n' });
    expect(r.status).not.toBe(0);
    expect(r.out).toContain('TEARDOWN FAILED');
  });

  test('a volume left behind fails', () => {
    const r = run('portico-w6proof', { volumes: 'portico-w6proof_pgdata\n' });
    expect(r.status).not.toBe(0);
    expect(r.out).toContain('portico-w6proof_pgdata');
  });

  test('a failing `compose down` fails, even when nothing is left to find', () => {
    const r = run('portico-w6proof', { downExit: 1 });
    expect(r.status).not.toBe(0);
    expect(r.out).toContain('TEARDOWN FAILED');
  });

  for (const bad of ['', ' ', 'a b', '../x', 'portico-w6proof;rm', 'UPPER', '-p', '$(id)']) {
    test(`a project name that is not a plain name is refused before docker is called: ${JSON.stringify(bad)}`, () => {
      const r = run(bad);
      expect(r.status).not.toBe(0);
      expect(r.log).toBe('');
    });
  }

  test('no project name at all is refused', () => {
    const r = spawnSync('bash', [teardown], { env: { PATH: process.env.PATH ?? '' }, encoding: 'utf8' });
    expect(r.status).not.toBe(0);
  });
});

test.describe('the driver takes its project down with it (deploy/proof/run-all.sh)', () => {
  const src = readFileSync(runAll, 'utf8').split('\n').filter((l) => !/^\s*#/.test(l)).join('\n');

  test('it no longer calls `prove.sh down` (default project, silent failure)', () => {
    expect(src).not.toMatch(/prove\.sh down/);
  });

  test('it calls teardown.sh for the project the tiers use, as a counted step (a failure fails the run)', () => {
    expect(src).toMatch(/step pass .*teardown\.sh "\$\{?PROOF_PROJECT\}?"/);
    expect(src).toMatch(/PROOF_PROJECT="\$\{PROOF_PROJECT:-portico-w6proof\}"/);
  });
});
