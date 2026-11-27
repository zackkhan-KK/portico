import { test, expect } from '@playwright/test';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { compare, flakyTests, passedTests, reasonToWaitsOn, skippedTests } from '../scripts/skip-ledger.ts';

/** The ledger comparison, in both directions, on synthetic runs (the CI step runs it on the real one). */
const e = (id: string, ...waitsOn: string[]) => ({ id, waitsOn });

test.describe('expected-skip ledger', () => {
  test('equal sets: nothing to report', () => {
    const v = compare([e('a', 'Web: ui:x'), e('b', 'API: api:y')], [e('b', 'API: api:y'), e('a', 'Web: ui:x')]);
    expect(v).toEqual({ flaky: [], regressed: [], stale: [], reasonChanged: [], duplicates: [], lostPasses: [], unpinnedPasses: [] });
  });

  test('a test that skips but is not listed is a regression', () => {
    const v = compare([e('a', 'Web: ui:x')], [e('a', 'Web: ui:x'), e('c', 'API: api:z')]);
    expect(v.regressed.map((x) => x.id)).toEqual(['c']);
    expect(v.stale).toEqual([]);
  });

  test('a listed test that did not skip is stale: it started passing, so the ledger must shrink', () => {
    const v = compare([e('a', 'Web: ui:x'), e('b', 'API: api:y')], [e('a', 'Web: ui:x')]);
    expect(v.stale.map((x) => x.id)).toEqual(['b']);
    expect(v.regressed).toEqual([]);
  });

  test('a listed test that still skips for a different reason is reported', () => {
    const v = compare([e('a', 'Web: ui:x', 'Platform/DevOps: env:accounts')], [e('a', 'Platform/DevOps: env:accounts')]);
    expect(v.reasonChanged).toEqual([{ id: 'a', ledger: ['Web: ui:x', 'Platform/DevOps: env:accounts'], run: ['Platform/DevOps: env:accounts'] }]);
  });

  test('a pinned pass that is no longer a pass is reported (deleted, renamed, skipped or failing)', () => {
    const v = compare([], [], ['p1', 'p2', 'p3'], ['p1', 'p3']);
    expect(v.lostPasses).toEqual(['p2']);
  });

  test('a test that passes but is not pinned is reported: a new passing test must be recorded in the ledger', () => {
    const v = compare([], [], ['p1'], ['p1', 'new']);
    expect(v.lostPasses).toEqual([]);
    expect(v.unpinnedPasses).toEqual(['new']);
  });

  test('a duplicate id in either list is reported', () => {
    expect(compare([e('a'), e('a')], [e('a')]).duplicates).toEqual(['a']);
  });

  test('a skip reason is reduced to workstream and surface, sorted, with the volatile detail dropped', () => {
    expect(reasonToWaitsOn('waiting on Web: ui:public-form - page /register/x answers 404; API: api:public-forms - route answers 404'))
      .toEqual(['API: api:public-forms', 'Web: ui:public-form']);
  });

  test('skipped tests are read from a Playwright JSON report: project, file, title path, status skipped only', () => {
    const report = {
      suites: [{
        title: 'e2e/flows/f1.spec.ts', file: 'e2e/flows/f1.spec.ts',
        suites: [{
          title: 'F1: registration', specs: [
            { title: 'registers', file: 'e2e/flows/f1.spec.ts', tests: [{ projectName: 'e2e', status: 'skipped', annotations: [{ type: 'skip', description: 'waiting on Web: ui:public-form - answers 404' }] }] },
            { title: 'passes', file: 'e2e/flows/f1.spec.ts', tests: [{ projectName: 'e2e', status: 'expected', annotations: [] }] },
          ],
        }],
      }],
    };
    expect(skippedTests(report)).toEqual([{ id: 'e2e › e2e/flows/f1.spec.ts › F1: registration › registers', waitsOn: ['Web: ui:public-form'] }]);
  });
});

/** A flaky pass (red on the first try, green on the retry) is NOT a pass. The whole check, on a synthetic Playwright report, end to end through the script. */
const T = (title: string, status: string) => ({ title, file: 'e2e/a11y.spec.ts', tests: [{ projectName: 'e2e', status, annotations: [] }] });
const reportOf = (...specs: ReturnType<typeof T>[]) => ({ suites: [{ title: 'e2e/a11y.spec.ts', file: 'e2e/a11y.spec.ts', specs }], stats: { expected: 0, unexpected: 0, flaky: 0 } });
const id = (title: string) => `e2e › e2e/a11y.spec.ts › ${title}`;

test.describe('a flaky pass is not a pass', () => {
  const report = reportOf(T('solid', 'expected'), T('wobbly', 'flaky'), T('broken', 'unexpected'));

  test('passedTests omits a flaky test and an unexpected one; flakyTests names the flaky one', () => {
    expect(passedTests(report)).toEqual([id('solid')]);
    expect(flakyTests(report)).toEqual([id('wobbly')]);
  });

  test('a PINNED test that went flaky is a lost pass, and is named', () => {
    const v = compare([], [], [id('solid'), id('wobbly'), id('broken')], passedTests(report), flakyTests(report));
    expect(v.lostPasses).toEqual([id('wobbly'), id('broken')]);
    expect(v.flaky).toEqual([id('wobbly')]);
  });

  test('the script fails, and the output says FLAKY, for a pinned flaky test, an UNPINNED flaky test, and says nothing of flakiness for a clean run', () => {
    const dir = mkdtempSync(join(tmpdir(), 'skip-ledger-flaky-'));
    const run = (res: object, passes: string[]) => {
      writeFileSync(join(dir, 'results.json'), JSON.stringify(res));
      writeFileSync(join(dir, 'ledger.json'), JSON.stringify({ about: 'x', entries: [], passes }));
      const r = spawnSync('node', ['--experimental-strip-types', join(import.meta.dirname, '../scripts/skip-ledger.ts'), '--check', join(dir, 'results.json'), join(dir, 'ledger.json')], { encoding: 'utf8' });
      return { code: r.status, out: `${r.stdout}${r.stderr}` };
    };
    const pinned = run(reportOf(T('solid', 'expected'), T('wobbly', 'flaky')), [id('solid'), id('wobbly')]);
    expect(pinned.code, pinned.out).toBe(1);
    expect(pinned.out).toMatch(/^FLAKY \(/m);
    expect(pinned.out).toContain(id('wobbly'));
    expect(pinned.out).toContain('A PINNED PASS IS GONE');
    const unpinned = run(reportOf(T('solid', 'expected'), T('wobbly', 'flaky')), [id('solid')]);
    expect(unpinned.code, unpinned.out).toBe(1);
    expect(unpinned.out).toMatch(/FLAKY .*not pinned.*wobbly/s);
    const failing = run(reportOf(T('solid', 'expected'), T('broken', 'unexpected')), [id('solid'), id('broken')]);
    expect(failing.code, failing.out).toBe(1);
    expect(failing.out).toContain('A PINNED PASS IS GONE');
    expect(failing.out).not.toMatch(/^FLAKY \(/m);   // the dedicated line; the pinned-pass line mentions flakiness only as one possible cause
    const clean = run(reportOf(T('solid', 'expected')), [id('solid')]);
    expect(clean.code, clean.out).toBe(0);
    expect(clean.out).not.toContain('FLAKY');
  });
});
