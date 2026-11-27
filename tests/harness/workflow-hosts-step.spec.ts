import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { parse } from 'yaml';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * The app job's "Tenant hosts" step, taken from the workflow YAML and RUN, against three /etc/hosts shapes:
 *   glued         the file has no final newline (runner-images #12192, #15347): the old bare `echo >>` glued the entry onto the last line, which still RESOLVES lakeforest.localhost, to the machine's address
 *   ::1-mapped    the names are already mapped to ::1: `getent ahostsv4` ignores it, `getent ahosts` would answer ::1 first
 *   correct       the entry is already there
 * The step is the REAL text (not a copy): only three things are substituted so it can run anywhere without root: `sudo tee -a /etc/hosts` writes to a temp file, `cat -A /etc/hosts` reads it, and
 * `getent ahostsv4 NAME` is answered by a small resolver over that temp file that models glibc (the first line, in file order, that has an IPv4 address and the name). The substitutions are asserted to have
 * applied, so the spec fails if the step is rewritten into something it no longer understands. What it cannot prove is glibc itself: bin/ci-rehearsal.mjs --mangle-hosts runs the step against the real thing.
 */
const workflow = parse(readFileSync(join(REPO_ROOT, '.github/workflows/portico-tests.yml'), 'utf8')) as { jobs: Record<string, { steps: { name?: string; run?: string }[] }> };
const step = workflow.jobs.app!.steps.find((s) => s.name === 'Tenant hosts');
const STEP = step?.run ?? '';

const RESOLVER = `
lookup4()   { awk -v n="$1" '{ sub(/#.*/, ""); if ($1 ~ /^[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+$/) for (i = 2; i <= NF; i++) if ($i == n) { print $1, "STREAM", n; exit } }' "$HF"; }
lookupany() { awk -v n="$1" '{ sub(/#.*/, ""); for (i = 2; i <= NF; i++) if ($i == n) { print $1, "STREAM", n; exit } }' "$HF"; }
`;

function runStep(hostsFile: string, content: string, mode: 'ahostsv4' | 'ahosts' = 'ahostsv4') {
  writeFileSync(hostsFile, content);
  let script = STEP.replace('sudo tee -a /etc/hosts', 'tee -a "$HF"').replace('cat -A /etc/hosts', 'cat "$HF"');
  script = script.replace('getent ahostsv4 "$h"', mode === 'ahostsv4' ? 'lookup4 "$h"' : 'lookupany "$h"');
  const r = spawnSync('bash', ['-e', '-c', `${RESOLVER}\n${script}`], { env: { ...process.env, HF: hostsFile }, encoding: 'utf8' });
  return { code: r.status, out: `${r.stdout}${r.stderr}`, after: readFileSync(hostsFile, 'utf8') };
}

const GLUED = '127.0.0.1\tlocalhost\n::1\tlocalhost ip6-localhost ip6-loopback\n172.17.0.7\te1e9c9d65bea';          // no final newline
const OLD_STEP = 'echo "127.0.0.1 lakeforest.localhost othercity.localhost"';

test.describe('the "Tenant hosts" step of the app job, run from the workflow', () => {
  test('the step is found and has the parts this spec relies on', () => {
    expect(step, 'a step named "Tenant hosts" in the app job').toBeDefined();
    expect(STEP).toContain('sudo tee -a /etc/hosts');
    expect(STEP).toContain('cat -A /etc/hosts');
    expect(STEP).toContain('getent ahostsv4 "$h"');
    expect(STEP).toContain("printf '\\n127.0.0.1 ");                       // the leading newline
  });

  const dir = () => mkdtempSync(join(tmpdir(), 'hosts-step-'));

  test('RED: the old bare `echo >>` on a file without a final newline glues the entry, and lakeforest.localhost then resolves to the machine, not to loopback', () => {
    const f = join(dir(), 'hosts');
    writeFileSync(f, GLUED);
    spawnSync('bash', ['-c', `${OLD_STEP} >> "${f}"`]);
    const r = spawnSync('bash', ['-c', `${RESOLVER}\nlookup4 lakeforest.localhost`], { env: { ...process.env, HF: f }, encoding: 'utf8' });
    expect(readFileSync(f, 'utf8')).toContain('e1e9c9d65bea127.0.0.1 lakeforest.localhost');
    expect(r.stdout.split(' ')[0]).toBe('172.17.0.7');
  });

  test('a glued file: the step adds its own newline, and both names resolve to 127.0.0.1', () => {
    const r = runStep(join(dir(), 'hosts'), GLUED);
    expect(r.code, r.out).toBe(0);
    expect(r.after).toContain('\n127.0.0.1 lakeforest.localhost othercity.localhost\n');
  });

  test('a file already mapping the names to ::1: ahostsv4 ignores it, the step passes', () => {
    const r = runStep(join(dir(), 'hosts'), '127.0.0.1 localhost\n::1 lakeforest.localhost othercity.localhost\n');
    expect(r.code, r.out).toBe(0);
  });

  test('MUTANT: with `getent ahosts` (any family) instead of ahostsv4, the same ::1-mapped file makes the check fail, so the v4-only lookup is what matters', () => {
    const r = runStep(join(dir(), 'hosts'), '127.0.0.1 localhost\n::1 lakeforest.localhost othercity.localhost\n', 'ahosts');
    expect(r.code, r.out).toBe(1);
    expect(r.out).toContain('does not resolve to 127.0.0.1');
  });

  test('a file that already has the correct entry: the step appends again and still passes', () => {
    const r = runStep(join(dir(), 'hosts'), '127.0.0.1 localhost\n127.0.0.1 lakeforest.localhost othercity.localhost\n');
    expect(r.code, r.out).toBe(0);
  });

  test('a name mapped to the machine\'s own address BEFORE the step runs is caught (the check reads the first answer)', () => {
    const r = runStep(join(dir(), 'hosts'), '127.0.0.1 localhost\n172.17.0.7 lakeforest.localhost\n');
    expect(r.code, r.out).toBe(1);
    expect(r.out).toContain('lakeforest.localhost does not resolve to 127.0.0.1');
  });
});
