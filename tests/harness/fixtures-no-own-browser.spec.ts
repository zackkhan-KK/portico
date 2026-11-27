import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * The `surfaces` fixture (tests/fixtures/test.ts) must not launch, or close, a browser of its own. It used to: the first test of every worker paid a cold Chromium launch,
 * the probe's first page load and a close inside its 30 s budget, and on a loaded machine (a 2 vCPU runner) it timed out "tearing down the `surfaces` fixture", passed on
 * retry (flaky) and failed the ledger ("A PINNED PASS IS GONE"). The page probes use the worker's `browser` fixture, which Playwright launches once and closes itself.
 * This is a source check on purpose: the failure is a timing one, and a timing test of it would itself be flaky.
 */
export function launchesItsOwnBrowser(source: string): boolean {
  const code = source.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '');
  return /\.(chromium|firefox|webkit)\s*\.\s*launch\s*\(/.test(code);
}

// The shape that caused the flake, as it was before the fix.
const BEFORE_THE_FIX = `
  surfaces: async ({ request, playwright, baseURL }, use, testInfo) => {
    let launched: Promise<Browser> | undefined;
    const browser = () => (launched ??= playwright.chromium.launch());
    await use({ require: async (ids) => { /* probes */ } });
    if (launched) await (await launched).close();
  },`;

test.describe('the surfaces fixture launches no browser of its own', () => {
  test('RED: the fixture as it was before the fix is caught', () => expect(launchesItsOwnBrowser(BEFORE_THE_FIX)).toBe(true));
  test('a comment that mentions the old launch is not a launch', () => expect(launchesItsOwnBrowser('// used to call playwright.chromium.launch()\n/* chromium.launch( */')).toBe(false));
  test('GREEN: tests/fixtures/test.ts', () => {
    const source = readFileSync(join(REPO_ROOT, 'tests', 'fixtures', 'test.ts'), 'utf8');
    expect(launchesItsOwnBrowser(source), 'tests/fixtures/test.ts launches its own browser').toBe(false);
  });
});
