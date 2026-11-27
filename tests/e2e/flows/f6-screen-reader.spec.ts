import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { liveForm } from '../helpers.ts';

/**
 * F6: the public form under a screen reader. Everything here is read the way assistive technology reads the page:
 * landmarks, the accessible name and required state of each control, what is announced when files are chosen and
 * after a failed submit, where focus lands, and the order Tab visits the fields. Selectors are roles and labels
 * (ids only where the assertion IS about an id: where focus lands, which field a link points at). Both seeded form
 * types are covered with the same code; nothing below knows about a particular form.
 *
 * The failed-submit structure in depth (summary first in <main>, title, no-script behaviour, stale form version) is
 * public-form-errors.spec.ts; this file is the screen-reader pass over the page as a whole.
 */
const escapeRe = (s: string) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const SUBMIT = /submit|register|certify/i;

for (const key of ['commercial_registration', 'home_occupancy']) {
  test.describe(`${FLOWS.F6.id}: ${FLOWS.F6.title} (${key})`, () => {
    test.beforeEach(async ({ surfaces, request }) => {
      await surfaces.require(FLOWS.F6.surfaces);
      // The file control is W2.2's. Forms that carry a file field need it on the page; until it exists these specs skip (ledger) or fail (strict).
      const form = await liveForm(request, key);
      if (form.fields.some((f) => f.type === 'file_multi')) await surfaces.require([...FLOWS.F6.surfaces, 'ui:attachments']);
    });

    test('landmarks, one level-1 heading, a page title, and the required-fields rule said before the first field', async ({ page, request, a11y }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      await expect(page.getByRole('main')).toHaveCount(1);
      await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
      await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);
      await expect(page).toHaveTitle(new RegExp(escapeRe(form.title)));
      const main = page.getByRole('main');
      await expect(main).toContainText(/all fields are required unless marked optional/i);
      // Said before the first control, so a reader hears it first.
      const ruleBeforeFirstField = await main.evaluate((m) => {
        const rule = [...m.querySelectorAll('p')].find((p) => /all fields are required unless marked optional/i.test(p.textContent ?? ''));
        const firstControl = m.querySelector('input:not([type=hidden]), select, textarea');
        return !!rule && !!firstControl && !!(rule.compareDocumentPosition(firstControl) & Node.DOCUMENT_POSITION_FOLLOWING);
      });
      expect(ruleBeforeFirstField, 'the rule precedes the first control in reading order').toBe(true);
      await a11y('public form, empty');
    });

    test('every control is named by its label from the stored schema, and required state is exposed, checkboxes included', async ({ page, request }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      for (const f of form.fields) {
        const control = page.getByLabel(f.label, { exact: true });
        await expect(control, `${f.key} is reachable by its label`).toBeVisible();
        if (f.required) {
          // The reader announces "required" from the native attribute or aria-required.
          const native = (await control.getAttribute('required')) !== null;
          const aria = (await control.getAttribute('aria-required')) === 'true';
          expect(native || aria, `${f.key} announces required`).toBe(true);
        }
      }
    });

    test('a failed submit: a labelled group first, one link per error, nothing announced twice, focus on the summary', async ({ page, request, a11y }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      await page.getByRole('button', { name: SUBMIT }).click();

      const summary = page.getByRole('group', { name: 'There is a problem' });
      await expect(summary).toBeVisible();
      await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe('error-summary');
      // A group that focus moves to; an alert on top of it would announce the same errors twice.
      await expect(page.locator('[role=alert]')).toHaveCount(0);

      // One link per error, and every error has its field marked. Checkboxes count: a required, unchecked box is an error.
      const expected = form.fields.filter((f) => f.required && f.default === undefined);
      expect(expected.length).toBeGreaterThan(0);
      await expect(summary.getByRole('link'), 'links in the summary').toHaveCount(expected.length);
      await expect(page.locator('[aria-invalid="true"]'), 'fields marked invalid').toHaveCount(expected.length);
      for (const f of expected) {
        await expect(page.getByLabel(f.label, { exact: true }), `${f.key} invalid`).toHaveAttribute('aria-invalid', 'true');
        await expect(summary.locator(`a[href="#field-${f.key}"]`), `${f.key} has a link`).toHaveCount(1);
      }
      await a11y('public form, validation errors');
    });

    test('Tab visits every field in the order of the schema, and reaches the submit button', async ({ page, request }) => {
      const form = await liveForm(request, key);
      await page.goto(ROUTES.publicForm(key));
      const visited: string[] = [];
      let reachedSubmit = false;
      for (let i = 0; i < 120 && !reachedSubmit; i++) {
        await page.keyboard.press('Tab');
        const stop = await page.evaluate(() => {
          const a = document.activeElement as HTMLElement | null;
          return { id: a?.id ?? '', tag: a?.tagName ?? '', type: (a as HTMLInputElement | null)?.type ?? '' };
        });
        // A date input is several tab stops (month, day, year) with one id: it is one field.
        if (stop.id.startsWith('field-') && visited[visited.length - 1] !== stop.id) visited.push(stop.id);
        if (stop.tag === 'BUTTON' && stop.type === 'submit') reachedSubmit = true;
      }
      expect(reachedSubmit, 'Tab reaches the submit button').toBe(true);
      expect(visited, 'fields in Tab order').toEqual(form.fields.map((f) => `field-${f.key}`));
    });
  });
}

// The file control announces what it did. These are the polite live region's words (the region is the one that wraps the
// control's status line), so they are asserted as the text a reader is given.
test.describe(`${FLOWS.F6.id}: the file control's live region`, () => {
  const KEY = 'commercial_registration';
  const pdf = (name: string, size = 64) => ({
    name,
    mimeType: 'application/pdf',
    buffer: Buffer.concat([Buffer.from('%PDF-1.4\n', 'latin1'), Buffer.alloc(size, 0x20)]),
  });

  test.beforeEach(async ({ surfaces }) => surfaces.require([...FLOWS.F6.surfaces, 'ui:attachments']));

  test('two files chosen: the polite region says "2 files chosen."', async ({ page, request }) => {
    const form = await liveForm(request, KEY);
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.goto(ROUTES.publicForm(KEY));
    const region = page.locator(`[data-files-for="field-${files.key}"]`);
    await expect(region).toHaveAttribute('aria-live', 'polite');
    await page.getByLabel(files.label, { exact: true }).setInputFiles([pdf('lease.pdf'), pdf('insurance.pdf')]);
    await expect(region).toContainText('2 files chosen.');
    await expect(region.getByRole('listitem')).toHaveCount(2);
  });

  test('an empty file gets the "Fix the problems" status and says what is wrong with it', async ({ page, request }) => {
    const form = await liveForm(request, KEY);
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.goto(ROUTES.publicForm(KEY));
    const region = page.locator(`[data-files-for="field-${files.key}"]`);
    await page.getByLabel(files.label, { exact: true }).setInputFiles([{ name: 'empty.pdf', mimeType: 'application/pdf', buffer: Buffer.alloc(0) }]);
    await expect(region).toContainText('Fix the problems listed before you submit.');
    await expect(region.getByRole('listitem')).toContainText(/empty\.pdf.*this file is empty/i);
  });

  test('an oversized file gets the "Fix the problems" status and says what is wrong with it', async ({ page, request }) => {
    const form = await liveForm(request, KEY);
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.goto(ROUTES.publicForm(KEY));
    const region = page.locator(`[data-files-for="field-${files.key}"]`);
    await page.getByLabel(files.label, { exact: true }).setInputFiles([pdf('huge.pdf', 10 * 1024 * 1024 + 1)]);
    await expect(region).toContainText('Fix the problems listed before you submit.');
    await expect(region.getByRole('listitem')).toContainText(/huge\.pdf.*larger than 10 MB/i);
  });
});
