import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * No fixture may launch, attach to, or close a browser of its own. The `surfaces` fixture (tests/fixtures/test.ts) used to: the first test of every worker paid a cold Chromium launch, the probe's first
 * page load and a close inside its 30 s budget, and on a loaded machine (a 2 vCPU runner) that is a suspected cause of the a11y-sweep teardown flake ("tearing down the `surfaces` fixture", flaky:1,
 * then skips:check: "A PINNED PASS IS GONE"). That flake was MITIGATED, NOT REPRODUCED: the 30 s timeout never fired here, even under heavy load; what was measured is that the first test's cost fell
 * about 7x once the fixture stopped launching its own browser. The page probes use the worker's `browser` fixture, which Playwright launches once and closes itself.
 * This is a source check on purpose: the failure is a timing one, and a timing test of it would itself be flaky.
 */
const LAUNCHERS = /(?:^|[^\w$])(?:chromium|firefox|webkit)\s*\.\s*(?:launch|launchPersistentContext|connect|connectOverCDP|launchServer)\s*\(/;
export function launchesItsOwnBrowser(source: string): boolean {
  const code = source.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '');
  return LAUNCHERS.test(code) || /\b(?:browserType|playwright)\s*\.\s*(?:launch|launchPersistentContext|connect|connectOverCDP)\s*\(/.test(code);
}

// The shape that caused the flake, as it was before the fix.
const BEFORE_THE_FIX = `
  surfaces: async ({ request, playwright, baseURL }, use, testInfo) => {
    let launched: Promise<Browser> | undefined;
    const browser = () => (launched ??= playwright.chromium.launch());
    await use({ require: async (ids) => { /* probes */ } });
    if (launched) await (await launched).close();
  },`;

const fixtures = readdirSync(join(REPO_ROOT, 'tests', 'fixtures')).filter((f) => f.endsWith('.ts')).sort();

test.describe('no fixture launches a browser of its own', () => {
  test('RED: the fixture as it was before the fix is caught', () => expect(launchesItsOwnBrowser(BEFORE_THE_FIX)).toBe(true));
  for (const shape of ['playwright.chromium.launchPersistentContext(dir)', 'chromium.connect(endpoint)', 'pw.firefox.connectOverCDP(url)', 'playwright.launch()', 'browserType.launch()']) {
    test(`RED: ${shape} is caught`, () => expect(launchesItsOwnBrowser(`const b = await ${shape};`)).toBe(true));
  }
  test('a comment that mentions the old launch is not a launch', () => expect(launchesItsOwnBrowser('// used to call playwright.chromium.launch()\n/* chromium.launch( */')).toBe(false));
  test('there are fixtures to check', () => expect(fixtures).toContain('test.ts'));
  for (const f of fixtures) {
    test(`GREEN: tests/fixtures/${f}`, () => expect(launchesItsOwnBrowser(readFileSync(join(REPO_ROOT, 'tests', 'fixtures', f), 'utf8')), `tests/fixtures/${f} launches its own browser`).toBe(false));
  }
  test('the surfaces fixture takes the worker\'s `browser` fixture, not `playwright`', () => {
    const source = readFileSync(join(REPO_ROOT, 'tests', 'fixtures', 'test.ts'), 'utf8');
    const m = source.match(/surfaces:\s*async\s*\(\{([^}]*)\}/);
    expect(m, 'the surfaces fixture definition').not.toBeNull();
    const params = m![1]!.split(',').map((s) => s.trim());
    expect(params).toContain('browser');
    expect(params).not.toContain('playwright');
  });
});
