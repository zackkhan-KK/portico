import { expect } from '@playwright/test';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { test } from '../fixtures/test.ts';
import { assertNoBlockingViolations, BLOCKING_IMPACTS, WCAG_TAGS } from '../fixtures/a11y.ts';

const TESTS_ROOT = join(import.meta.dirname, '..');

const page = (body: string, title = 'Gate self-test') =>
  `<!doctype html><html lang="en"><head><title>${title}</title></head><body><main>${body}</main></body></html>`;

test.describe('axe gate blocks serious and critical violations', () => {
  test('policy: serious and critical block, WCAG 2.2 AA tags', () => {
    expect([...BLOCKING_IMPACTS].sort()).toEqual(['critical', 'serious']);
    expect(WCAG_TAGS).toEqual(expect.arrayContaining(['wcag2a', 'wcag2aa', 'wcag21aa', 'wcag22aa']));
  });

  test('critical: image without alt text fails', async ({ page: p }) => {
    await p.setContent(page('<h1>Upload</h1><img src="data:image/gif;base64,R0lGODlhAQABAAAAACw=">'));
    await expect(assertNoBlockingViolations(p, 'img-no-alt')).rejects.toThrow(/image-alt.*critical/s);
  });

  test('serious: low-contrast text fails', async ({ page: p }) => {
    await p.setContent(page('<h1>Status</h1><p style="color:#aaaaaa;background:#ffffff">Received</p>'));
    await expect(assertNoBlockingViolations(p, 'low-contrast')).rejects.toThrow(/color-contrast.*serious/s);
  });

  test('critical: unlabelled form field fails', async ({ page: p }) => {
    await p.setContent(page('<h1>Register</h1><form><input type="text" name="legal_name"></form>'));
    await expect(assertNoBlockingViolations(p, 'unlabelled-input')).rejects.toThrow(/label/);
  });

  test('a clean page passes', async ({ page: p }) => {
    await p.setContent(
      page('<h1>Register</h1><form><label for="n">Legal business name</label><input id="n" type="text"></form>'),
    );
    await assertNoBlockingViolations(p, 'clean');
  });

  test('moderate-only findings do not block but are recorded', async ({ page: p }) => {
    // heading-order (h1 -> h3) is a moderate best-practice finding
    await p.setContent(page('<h1>Queue</h1><h3>Filters</h3><p>None</p>'));
    await assertNoBlockingViolations(p, 'moderate-only');
    expect(test.info().annotations.some((a) => a.type === 'a11y-advisory')).toBe(true);
  });
});

test.describe('automatic gate after every e2e test', () => {
  test.beforeEach(async ({ page: p }) => {
    await p.route('http://gate.portico.test/**', (r) =>
      r.fulfill({ contentType: 'text/html', body: page('<h1>Bad</h1><img src="x.png">') }),
    );
  });

  // Expected to fail: the auto fixture must catch the violation even though the
  // test body never calls the gate. If this "passes", the gate is not running.
  test('a test ending on a violating page fails without calling the gate', async ({ page: p }) => {
    test.fail();
    await p.goto('http://gate.portico.test/');
  });
});

test('no spec weakens or bypasses the axe gate', () => {
  const offenders: string[] = [];
  const walk = (dir: string) => {
    for (const name of readdirSync(dir)) {
      const full = join(dir, name);
      if (['node_modules', 'harness', 'fixtures'].includes(name)) continue;
      if (statSync(full).isDirectory()) walk(full);
      else if (name.endsWith('.ts')) {
        const src = readFileSync(full, 'utf8');
        if (/disableRules|\.exclude\(|AxeBuilder|skipA11y|a11yGate:\s*false/.test(src)) offenders.push(relative(TESTS_ROOT, full));
      }
    }
  };
  walk(TESTS_ROOT);
  expect(offenders, 'only fixtures/a11y.ts may configure axe').toEqual([]);
});
