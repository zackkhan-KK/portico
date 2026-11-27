import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { fillForm, liveForm, syntheticValues, tinyPdf } from './helpers.ts';

/**
 * The public form's file control, in a real browser (W2.2 review round 1: accessibility 10 to 16, QA 20).
 * The server side of the same items is in tests/Portico.Api.Tests/PublicAttachmentRound2Tests.cs; what is here is what only a
 * browser can show: reflow at 320 px, the states portico.js adds, aria-disabled while sending, a keyboard-only submit with
 * a file, a post with script off, and a renamed program refused with a link back to the file field.
 */
const FORM = 'commercial_registration';
const FIELD = '#field-documents';
const SUBMIT = /submit|register/i;
const submitButton = (page: import('@playwright/test').Page) => page.locator('form button[type="submit"]');   // its name becomes "Uploading..." while files go
const mb = (n: number) => Buffer.concat([Buffer.from('%PDF-1.4\n'), Buffer.alloc(n * 1024 * 1024, 0x20), Buffer.from('\n%%EOF\n')]);
const exe = (name: string) => ({ name, mimeType: 'application/pdf', buffer: Buffer.from('MZ\x90\0\x03\0\0\0 This program cannot be run in DOS mode.') });

test.describe('public form: the file control', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form', 'api:public-forms']));

  test('the live region for file messages is in the HTML the server sends, before any script runs', async ({ request }) => {
    const html = await (await request.get(ROUTES.publicForm(FORM))).text();
    expect(html).toMatch(/<div[^>]*class="file-state"[^>]*aria-live="polite"/);
    expect(html).toMatch(/id="field-documents-status"/);
  });

  test('a file that is too big is named, says what to do, and marks the INPUT invalid until it is fixed', async ({ page }) => {
    await page.goto(ROUTES.publicForm(FORM));
    const input = page.locator(FIELD);
    await input.setInputFiles({ name: 'scan.pdf', mimeType: 'application/pdf', buffer: mb(11) });

    await expect(page.locator('#field-documents-files li')).toContainText('scan.pdf');
    await expect(page.locator('#field-documents-files li')).toContainText('larger than 10 MB. Choose a smaller file.');
    await expect(page.locator('#field-documents-status')).toHaveText('Fix the problems listed before you submit.');
    await expect(input).toHaveAttribute('aria-invalid', 'true');
    await expect(input).toHaveAttribute('aria-describedby', /field-documents-status/);

    await input.setInputFiles(tinyPdf('scan.pdf'));
    await expect(page.locator('#field-documents-status')).toHaveText('1 file chosen.');
    await expect(input).not.toHaveAttribute('aria-invalid', /.*/);
    expect((await input.getAttribute('aria-describedby')) ?? '').not.toContain('field-documents-status');
  });

  test('too many files says how many to choose again', async ({ page }) => {
    await page.goto(ROUTES.publicForm(FORM));
    await page.locator(FIELD).setInputFiles(Array.from({ length: 6 }, (_, i) => tinyPdf(`f${i}.pdf`)));
    await expect(page.locator('#field-documents-status')).toHaveText(/Choose up to 5 files again\./);
    await expect(page.locator('#field-documents-status')).not.toContainText('Remove some');
    await expect(page.locator(FIELD)).toHaveAttribute('aria-invalid', 'true');
  });

  test('a 100-character file name wraps at 320 px: the page does not scroll sideways (1.4.10)', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 800 });
    await page.goto(ROUTES.publicForm(FORM));
    const long = `${'a'.repeat(96)}.pdf`;
    await page.locator(FIELD).setInputFiles({ ...tinyPdf(long), name: long });
    await expect(page.locator('#field-documents-files li')).toContainText(long);

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    expect(overflow).toBeLessThanOrEqual(0);
  });

  test('a renamed program is refused: 400, a summary link to the file field, and the link moves focus there', async ({ page, a11y }) => {
    const form = await liveForm(page.request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
    await page.locator(FIELD).setInputFiles(exe('invoice.pdf'));
    const [response] = await Promise.all([
      page.waitForResponse((r) => r.request().method() === 'POST'),
      page.getByRole('button', { name: SUBMIT }).click(),
    ]);

    expect(response.status()).toBe(400);
    await expect(page.locator('#error-summary')).toBeVisible();
    await expect(page.locator(`#error-summary a[href="${FIELD}"]`).first()).toContainText('invoice.pdf is not a type we accept');
    await expect(page.locator(FIELD)).toHaveAttribute('aria-invalid', 'true');
    // Choosing files again is said in the summary AND beside the field.
    await expect(page.locator('#field-documents-error')).toContainText('Choose your files again');
    await a11y('refused file');

    await page.locator(`#error-summary a[href="${FIELD}"]`).first().click();
    await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe('field-documents');
  });

  // What the page looks like the moment the browser starts to send. A stalled request cannot show it (Chromium tears the old
  // document down as the navigation starts), so a listener that runs AFTER portico.js's records the state, then tries a SECOND
  // submit and records whether that was stopped. `hold` also cancels the real post, so the page stays in the sending state.
  const watchSubmit = (page: import('@playwright/test').Page, hold: boolean) => page.addInitScript((holdPost) => {
    let nested = false;
    window.addEventListener('submit', (event) => {
      if (nested) return;
      const form = event.target as HTMLFormElement;
      const button = form.querySelector('button[type="submit"]') as HTMLButtonElement;
      const first = {
        hasDisabled: button.hasAttribute('disabled'),
        ariaDisabled: button.getAttribute('aria-disabled'),
        focused: document.activeElement === button,
        label: button.textContent,
        status: document.querySelector('#field-documents-status')?.textContent ?? '',
      };
      nested = true;
      const second = new SubmitEvent('submit', { cancelable: true, bubbles: true, submitter: button });
      form.dispatchEvent(second);
      nested = false;
      sessionStorage.setItem('w22-submit', JSON.stringify({ first, secondStopped: second.defaultPrevented }));
      if (holdPost) event.preventDefault();
    });
  }, hold);

  test('keyboard only: a form with a file is submitted from the keyboard; the button keeps focus (aria-disabled) and a second submit is stopped', async ({ page }) => {
    const form = await liveForm(page.request, FORM);
    await watchSubmit(page, false);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
    await page.locator(FIELD).setInputFiles(tinyPdf('lease.pdf'));
    let posts = 0;
    page.on('request', (r) => { if (r.method() === 'POST' && r.url().includes('/register/')) posts += 1; });

    // Tab from the file field to the button, as a keyboard user does (whatever else sits between them is passed on the way).
    const button = submitButton(page);
    await page.locator(FIELD).focus();
    for (let i = 0; i < 10 && !(await button.evaluate((el) => el === document.activeElement)); i++) await page.keyboard.press('Tab');
    await expect(button).toBeFocused();
    await page.keyboard.press('Enter');

    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received/i);
    const seen = JSON.parse((await page.evaluate(() => sessionStorage.getItem('w22-submit')))!);
    expect(seen.first).toEqual({ hasDisabled: false, ariaDisabled: 'true', focused: true, label: 'Uploading...', status: 'Uploading 1 file. Keep this page open.' });
    expect(seen.secondStopped).toBe(true);
    expect(posts).toBe(1);
  });

  test('coming back from the browser cache restores the button and says what is true, not "Uploading"', async ({ page }) => {
    const form = await liveForm(page.request, FORM);
    await watchSubmit(page, true);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
    await page.locator(FIELD).setInputFiles(tinyPdf('lease.pdf'));
    await submitButton(page).click();
    await expect(page.locator('#field-documents-status')).toContainText('Uploading 1 file');
    await expect(submitButton(page)).toHaveAttribute('aria-disabled', 'true');

    await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));

    await expect(page.locator('#field-documents-status')).toHaveText('1 file chosen.');
    await expect(submitButton(page)).toHaveText('Submit');
    await expect(submitButton(page)).not.toHaveAttribute('aria-disabled', /.*/);
    await expect(submitButton(page)).not.toHaveAttribute('aria-busy', /.*/);
  });

  test.describe('JavaScript off', () => {
    test.use({ javaScriptEnabled: false });

    test('a form with a file is posted and received', async ({ page, request }) => {
      const form = await liveForm(request, FORM);
      await page.goto(ROUTES.publicForm(FORM));
      await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
      await page.locator(FIELD).setInputFiles(tinyPdf('lease.pdf'));
      await page.getByRole('button', { name: SUBMIT }).click();

      await expect(page.getByRole('heading', { level: 1 })).toContainText(/received/i);
      await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
      await page.goto('about:blank');   // the fixture runs axe after each test and axe needs script; the failed-state spec says the same
    });
  });
});
