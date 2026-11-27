import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/test.ts';
import { assertNoBlockingViolations } from '../fixtures/a11y.ts';
import { ROUTES } from './routes.ts';
import { readFormDefinitions } from '../lib/forms.ts';
import { ignoreTls, REPO_ROOT } from '../lib/paths.ts';

/**
 * The public form in its FAILED-SUBMIT state (flow 6, the form under a screen reader). The a11y sweep
 * covers pages as first loaded; this covers the page after a post that was refused, with script and
 * without it, and after the form changed under the visitor. Review items 5, 6, 10, 11, A20 and Q4.
 */
const forms = readFormDefinitions(readFileSync(join(REPO_ROOT, 'db/seed/001_lakeforest.sql'), 'utf8'));
const SUBMIT = /submit|register|certify/i;

for (const f of forms) {
  test.describe(`failed submit: ${f.key}`, () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form']));

    test('with script: errors first, title says Error, focus on the summary, axe clean', async ({ page, a11y }) => {
      await page.goto(ROUTES.publicForm(f.key));
      await page.getByRole('button', { name: SUBMIT }).click();

      await expect(page.locator('#error-summary')).toBeVisible();
      expect(await page.title()).toMatch(/^Error: /);
      await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe('error-summary');
      // First thing in <main>, before the h1.
      await expect(page.locator('main > :first-child')).toHaveAttribute('id', 'error-summary');
      await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
      await a11y(`failed submit, ${f.key}`);
    });

    test('a link in the summary moves focus to its field', async ({ page }) => {
      await page.goto(ROUTES.publicForm(f.key));
      await page.getByRole('button', { name: SUBMIT }).click();
      const first = page.locator('#error-summary a').first();
      const target = (await first.getAttribute('href'))!.slice(1);
      await first.click();
      await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe(target);
    });

    // Review item A20. The form moves on while the visitor types: the posted version no longer matches.
    test('a stale form version: the title says so and focus lands on the notice, which comes first', async ({ page, a11y }) => {
      await page.goto(ROUTES.publicForm(f.key));
      await page.locator('input[name="form_version"]').evaluate((el: HTMLInputElement) => { el.value = '0'; });
      await page.getByRole('button', { name: SUBMIT }).click();

      await expect(page.locator('#form-notice')).toBeVisible();
      expect(await page.title()).toMatch(/^Form updated: /);
      await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe('form-notice');
      await expect(page.locator('main > :first-child')).toHaveAttribute('id', 'form-notice');
      await a11y(`form changed, ${f.key}`);
    });
  });

  test.describe(`failed submit, JavaScript off: ${f.key}`, () => {
    test.use({ javaScriptEnabled: false });
    test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form']));

    // With script off nothing can be injected, and axe works by injecting script, so this test asserts
    // STRUCTURE only: the things that must be true in the server's HTML for a no-script visitor. The
    // accessibility rules are then run by axe on the SAME HTML in a script-enabled context (below), so a
    // page that is only accessible with script cannot pass.
    test('structure holds with no script, and axe is clean on the same HTML', async ({ page, browser, baseURL }) => {
      await page.goto(ROUTES.publicForm(f.key));
      await page.getByRole('button', { name: SUBMIT }).click();

      await expect(page.locator('#error-summary')).toBeVisible();
      expect(await page.title()).toMatch(/^Error: /);
      await expect(page.locator('main > :first-child')).toHaveAttribute('id', 'error-summary');

      // Every link in the summary points at an element that exists, and a plain fragment link works.
      const targets = await page.locator('#error-summary a').evaluateAll((as) => as.map((a) => a.getAttribute('href')!));
      expect(targets.length).toBeGreaterThan(0);
      for (const t of targets) await expect(page.locator(t), t).toHaveCount(1);
      await page.locator('#error-summary a').first().click();
      expect(page.url().endsWith(targets[0]!)).toBe(true);

      // Every aria-describedby and aria-labelledby points at ids that exist.
      const dangling = await page.evaluate(() => {
        const bad: string[] = [];
        for (const attr of ['aria-describedby', 'aria-labelledby']) {
          for (const el of document.querySelectorAll(`[${attr}]`)) {
            for (const id of el.getAttribute(attr)!.split(/\s+/)) if (id && !document.getElementById(id)) bad.push(`${attr}=${id}`);
          }
        }
        return bad;
      });
      expect(dangling).toEqual([]);

      // Same server HTML, script enabled, axe on it.
      const html = await page.content();
      // javaScriptEnabled must be explicit: Playwright applies this describe's test.use() to new contexts too.
      const ctx = await browser.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls(), javaScriptEnabled: true });
      try {
        const copy = await ctx.newPage();
        await copy.route('**/__failed-state-snapshot', (route) => route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: html }));
        await copy.goto('/__failed-state-snapshot');
        await assertNoBlockingViolations(copy, `failed submit (HTML captured with script off), ${f.key}`);
      } finally {
        await ctx.close();
      }

      // The fixture runs axe on this page after the test; with script off that cannot work, and it is
      // skipped for any non-http URL. The accessibility check for this state is the one above.
      await page.goto('about:blank');
    });
  });
}
