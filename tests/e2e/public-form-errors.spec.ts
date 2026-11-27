import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { readFormDefinitions } from '../lib/forms.ts';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * The public form in its FAILED-SUBMIT state (flow 6, the form under a screen reader). The a11y sweep
 * covers pages as first loaded; this covers the page after a post that was refused, with script and
 * without it. Review items 5, 6, 10 and 11.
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
  });

  test.describe(`failed submit, JavaScript off: ${f.key}`, () => {
    test.use({ javaScriptEnabled: false });
    test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form']));

    test('the summary is still first in <main>, linked, titled and axe clean', async ({ page, a11y }) => {
      await page.goto(ROUTES.publicForm(f.key));
      await page.getByRole('button', { name: SUBMIT }).click();

      await expect(page.locator('#error-summary')).toBeVisible();
      expect(await page.title()).toMatch(/^Error: /);
      await expect(page.locator('main > :first-child')).toHaveAttribute('id', 'error-summary');
      const link = page.locator('#error-summary a').first();
      const target = (await link.getAttribute('href'))!;
      await link.click();
      expect(page.url().endsWith(target)).toBe(true);   // a plain fragment link works with no script
      await a11y(`failed submit without script, ${f.key}`);
    });
  });
}
