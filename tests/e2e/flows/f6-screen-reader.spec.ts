import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { liveForm } from '../helpers.ts';

/**
 * F6: the public form under a screen reader. Everything here is read the way assistive technology reads the
 * page: landmarks, the accessible name of each control, what is announced after a failed submit, where focus
 * lands, and the page title. Selectors are roles and labels, never CSS classes. Both form types are covered
 * with the same code: nothing below knows about a particular form.
 */
for (const key of ['commercial_registration', 'home_occupancy']) {
  test.describe(`${FLOWS.F6.id}: ${FLOWS.F6.title} (${key})`, () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F6.surfaces));

    test('landmarks, one level-1 heading, and a stated rule for required fields', async ({ page, request, a11y }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      await expect(page.getByRole('main')).toHaveCount(1);
      await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
      await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);
      await expect(page).toHaveTitle(new RegExp(form.title.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
      // Said before the first field, so it is read before the first control.
      await expect(page.getByRole('main')).toContainText(/all fields are required unless marked optional/i);
      await a11y('public form, empty');
    });

    test('every control has an accessible name from the stored schema, and required state is exposed', async ({ page, request }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      for (const f of form.fields) {
        const control = page.getByLabel(f.label, { exact: true });
        await expect(control, `${f.key} is reachable by its label`).toBeVisible();
        if (f.required && f.type !== 'checkbox') {
          // Either the native attribute or aria-required: the reader announces "required".
          const required = (await control.getAttribute('required')) !== null || (await control.getAttribute('aria-required')) === 'true';
          expect(required, `${f.key} announces required`).toBe(true);
        }
      }
    });

    test('a failed submit puts a summary first in main, moves focus to it, and retitles the page', async ({ page, request, a11y }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      await page.getByRole('button', { name: /submit|register|certify/i }).click();

      const summary = page.locator('#error-summary');
      await expect(summary).toBeVisible();
      await expect(page.locator('#error-summary')).toBeFocused();
      // The summary is the first thing in main, so it is read before the heading and the fields.
      const firstChildId = await page.getByRole('main').evaluate((m) => m.firstElementChild?.id ?? '');
      expect(firstChildId, 'first element in <main>').toBe('error-summary');
      await expect(page).toHaveTitle(/^Error: /);

      // Each message says what to do, in text, and links to the field it describes.
      const required = form.fields.filter((f) => f.required && f.default === undefined && f.type !== 'checkbox');
      expect(required.length).toBeGreaterThan(0);
      for (const f of required) {
        await expect(page.getByLabel(f.label, { exact: true }), `${f.key} invalid`).toHaveAttribute('aria-invalid', 'true');
        await expect(summary.getByRole('link', { name: new RegExp(f.label.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'), 'i') })).toBeVisible();
      }
      await a11y('public form, validation errors');
    });

    test('the whole form is operable by keyboard alone', async ({ page }) => {
      await page.goto(ROUTES.publicForm(key));
      const seen = new Set<string>();
      for (let i = 0; i < 80; i++) {
        await page.keyboard.press('Tab');
        const name = await page.evaluate(() => {
          const a = document.activeElement as HTMLElement | null;
          return a ? `${a.tagName}:${a.getAttribute('name') ?? a.textContent?.trim().slice(0, 30) ?? ''}` : '';
        });
        seen.add(name);
        if (/^BUTTON:(submit|register|certify)/i.test(name)) break;
      }
      expect([...seen].some((n) => /^BUTTON:(submit|register|certify)/i.test(n)), 'Tab reaches the submit button').toBe(true);
      expect([...seen].some((n) => /^(INPUT|SELECT|TEXTAREA):/.test(n)), 'Tab reaches form fields').toBe(true);
    });
  });
}
