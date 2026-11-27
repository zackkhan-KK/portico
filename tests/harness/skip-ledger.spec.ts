import { test, expect } from '@playwright/test';
import { compare, reasonToWaitsOn, skippedTests } from '../scripts/skip-ledger.ts';

/** The ledger comparison, in both directions, on synthetic runs (the CI step runs it on the real one). */
const e = (id: string, ...waitsOn: string[]) => ({ id, waitsOn });

test.describe('expected-skip ledger', () => {
  test('equal sets: nothing to report', () => {
    const v = compare([e('a', 'Web: ui:x'), e('b', 'API: api:y')], [e('b', 'API: api:y'), e('a', 'Web: ui:x')]);
    expect(v).toEqual({ regressed: [], stale: [], reasonChanged: [], duplicates: [], lostPasses: [], unpinnedPasses: [] });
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
