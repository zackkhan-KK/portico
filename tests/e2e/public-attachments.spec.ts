import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { fillForm, liveForm, syntheticValues, tinyPdf } from './helpers.ts';
import { counts, rawRequest, writeInPieces } from '../lib/raw-http.ts';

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

const runInfo = async (testInfo: import('@playwright/test').TestInfo, baseURL: string | undefined) => ({ baseURL: baseURL!, insecure: Boolean(testInfo.project.use.ignoreHTTPSErrors) });

test.describe('public form: the file control', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form', 'api:public-forms']));

  test('the live region for file messages is the status line alone, and it is in the HTML the server sends, before any script runs', async ({ request }) => {
    const html = await (await request.get(ROUTES.publicForm(FORM))).text();
    expect(html).toMatch(/<p[^>]*id="field-documents-status"[^>]*role="status"|<p[^>]*role="status"[^>]*id="field-documents-status"/);
    expect(html).not.toMatch(/class="file-state"[^>]*aria-live/);          // the list is not announced again whenever the choice changes
    expect(html).not.toContain('aria-live');
  });

  test('a file that is too big is named, says what to do, and marks the INPUT invalid until it is fixed', async ({ page }) => {
    await page.goto(ROUTES.publicForm(FORM));
    const input = page.locator(FIELD);
    await input.setInputFiles({ name: 'scan.pdf', mimeType: 'application/pdf', buffer: mb(11) });

    // mb(11) is 11 MB plus the PDF's head and tail bytes, so over 11 MB, and a size over its limit rounds UP: 11.1 MB.
    await expect(page.locator('#field-documents-files li')).toContainText('scan.pdf (11.1 MB)');
    await expect(page.locator('#field-documents-error')).toContainText('scan.pdf is 11.1 MB. Each file can be up to 10 MB. Choose a smaller file.');
    await expect(page.locator('#field-documents-status')).toHaveText('1 of 1 files cannot be sent. Each problem is listed below.');
    await expect(input).toHaveAttribute('aria-invalid', 'true');
    await expect(input).toHaveAttribute('aria-describedby', /field-documents-error/);

    await input.setInputFiles(tinyPdf('scan.pdf'));
    await expect(page.locator('#field-documents-status')).toHaveText('1 file chosen.');
    await expect(input).not.toHaveAttribute('aria-invalid', /.*/);
    expect((await input.getAttribute('aria-describedby')) ?? '').not.toContain('field-documents-error');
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

  // ---- round 2, accessibility 12 ----------------------------------------------------------------

  test('the 413 page: titled Error, names the limits, links back to the form, and is axe clean', async ({ page, baseURL, a11y }, testInfo) => {
    const { baseURL: base, insecure } = await runInfo(testInfo, baseURL);
    const body = Buffer.from('f.legal_name=' + 'x'.repeat(300 * 1024));
    const res = await rawRequest(base, insecure, 'POST', ROUTES.publicForm(FORM), { 'Content-Type': 'application/x-www-form-urlencoded', 'Content-Length': body.length }, (req) => writeInPieces(req, [body]));
    expect(res.status).toBe(413);

    await page.route('**/__413-snapshot', (route) => route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: res.text }));
    await page.goto('/__413-snapshot');

    expect(await page.title()).toMatch(/^Error: /);
    await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
    await expect(page.getByRole('heading', { level: 1 })).toHaveText('What you sent is too large');
    await expect(page.getByText(/Nothing was saved\. The most we can accept in one go is \d+ (KB|MB), and what you sent was bigger\./)).toBeVisible();      // 256 KB for this form-less body, 56 MB for one with files
    await expect(page.getByText(/browser's Back button/)).toBeVisible();
    await expect(page.getByRole('link', { name: 'Or start a new blank form' })).toHaveAttribute('href', ROUTES.publicForm(FORM));
    expect(res.text).not.toContain('10 MB');                                     // a form may allow less per file: the page says only what it knows
    expect(res.text).not.toContain('5 files');
    await a11y('413 page');
    await page.setViewportSize({ width: 320, height: 800 });
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  });

  /** The page a visitor lands on after the server refuses a file (renamed program with a 100-character name). */
  async function refusedPage(page: import('@playwright/test').Page, request: import('@playwright/test').APIRequestContext) {
    const form = await liveForm(request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
    const long = `${'b'.repeat(96)}.pdf`;
    await page.locator(FIELD).setInputFiles({ ...exe(long), name: long });
    await Promise.all([page.waitForResponse((r) => r.request().method() === 'POST'), page.getByRole('button', { name: SUBMIT }).click()]);
    await expect(page.locator('#error-summary')).toBeVisible();
    return long;
  }

  test('a long file name in the SERVER\'s error list wraps at 320 px too', async ({ page, request }) => {
    await page.setViewportSize({ width: 320, height: 800 });
    const long = await refusedPage(page, request);

    await expect(page.locator('#error-summary')).toContainText(long);
    await expect(page.locator('#field-documents-error')).toContainText(long);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  });

  test('an errored file input shows a heavier ring when focused than its error outline, so focus is never lost in the red', async ({ page, request }) => {
    await refusedPage(page, request);
    const input = page.locator(FIELD);
    const resting = await input.evaluate((el) => ({ width: getComputedStyle(el).outlineWidth, color: getComputedStyle(el).outlineColor }));

    // By KEYBOARD (a ring that shows for :focus-visible does not show for a mouse click): Tab on to the field.
    await page.locator('#error-summary a').first().focus();
    for (let i = 0; i < 80 && !(await input.evaluate((el) => el === document.activeElement)); i++) await page.keyboard.press('Tab');
    await expect(input).toBeFocused();
    const focused = await input.evaluate((el) => ({ width: getComputedStyle(el).outlineWidth, color: getComputedStyle(el).outlineColor, style: getComputedStyle(el).outlineStyle }));

    expect(focused.style).toBe('solid');
    expect(parseFloat(focused.width)).toBeGreaterThan(parseFloat(resting.width));
    expect(focused.color).not.toBe(resting.color);
  });

  test('choosing a valid file answers the server\'s error: the red, the message and aria-invalid go', async ({ page, request }) => {
    await refusedPage(page, request);
    const input = page.locator(FIELD);
    await expect(input).toHaveAttribute('aria-invalid', 'true');

    await input.setInputFiles(tinyPdf('lease.pdf'));

    await expect(input).not.toHaveAttribute('aria-invalid', /.*/);
    await expect(page.locator('#field-documents-error')).toBeHidden();
    await expect(page.locator('.field--error:has(#field-documents)')).toHaveCount(0);
    expect((await input.getAttribute('aria-describedby')) ?? '').not.toContain('field-documents-error');
  });

  test('clearing the choice on a REQUIRED file field keeps it invalid; on an optional one it clears', async ({ page }) => {
    await page.goto(ROUTES.publicForm(FORM));
    const input = page.locator(FIELD);

    await input.evaluate((el) => el.setAttribute('aria-required', 'true'));
    await input.setInputFiles({ name: 'scan.pdf', mimeType: 'application/pdf', buffer: mb(11) });
    await expect(input).toHaveAttribute('aria-invalid', 'true');
    await input.setInputFiles([]);
    await expect(input).toHaveAttribute('aria-invalid', 'true');                 // required and now empty: still not satisfied
    // ... and it says WHY, on the input itself (an invalid field with nothing read out about it is worse than none)
    await expect(page.locator('#field-documents-status')).toHaveText('This field needs a file. Choose one.');
    expect(await input.getAttribute('aria-describedby')).toContain('field-documents-error');       // the reason is in the error container the input's description points at (W2.10)

    await input.evaluate((el) => el.removeAttribute('aria-required'));
    await input.setInputFiles({ name: 'scan.pdf', mimeType: 'application/pdf', buffer: mb(11) });
    await input.setInputFiles([]);
    await expect(input).not.toHaveAttribute('aria-invalid', /.*/);               // optional and empty: nothing to fix
    // the field's red goes with it: a field that is optional and empty is not in error
    await expect(page.locator('.field--error:has(#field-documents)')).toHaveCount(0);
  });

  test('clearing the choice on an OPTIONAL field after the server refused it removes the red, the message and aria-invalid', async ({ page, request }) => {
    await refusedPage(page, request);
    const input = page.locator(FIELD);
    await expect(page.locator('.field--error:has(#field-documents)')).toHaveCount(1);

    await input.setInputFiles({ name: 'ok.pdf', mimeType: 'application/pdf', buffer: tinyPdf('ok.pdf').buffer });
    await input.setInputFiles([]);

    await expect(page.locator('.field--error:has(#field-documents)')).toHaveCount(0);
    await expect(input).not.toHaveAttribute('aria-invalid', /.*/);
    await expect(page.locator('#field-documents-error')).toBeHidden();
  });

  test('a send that never finishes gives the button back, and says sending again is safe', async ({ page }) => {
    await page.clock.install();
    const form = await liveForm(page.request, FORM);
    await page.addInitScript(() => {
      window.addEventListener('submit', (event) => event.preventDefault());       // the post is abandoned: nothing navigates, nothing answers
    });
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
    await page.locator(FIELD).setInputFiles(tinyPdf('lease.pdf'));
    const button = submitButton(page);

    await button.click();
    await expect(button).toHaveAttribute('aria-disabled', 'true');
    await expect(page.locator('#field-documents-status')).toContainText('Uploading 1 file');

    await page.clock.fastForward(31_000);

    await expect(button).not.toHaveAttribute('aria-disabled', /.*/);
    await expect(button).toHaveText('Submit');
    await expect(page.locator('#field-documents-status')).toContainText('taking a long time');
    await expect(page.locator('#field-documents-status')).toContainText('not register you twice');
  });

  test.describe('JavaScript off', () => {
    test.use({ javaScriptEnabled: false });

    test('a form with a file is posted and received', async ({ page, request }) => {
      const form = await liveForm(request, FORM);
      await page.goto(ROUTES.publicForm(FORM));
      await fillForm(page, form.fields.filter((f) => f.type !== 'file_multi'), syntheticValues(form.fields));
      await page.locator(FIELD).setInputFiles(tinyPdf('lease.pdf'));
      const before = counts();
      await page.getByRole('button', { name: SUBMIT }).click();

      await expect(page.getByRole('heading', { level: 1 })).toContainText(/received/i);
      await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
      // "received" alone would also be said for a form that posted only the file's NAME (no multipart enctype): the file itself must be there.
      const after = counts();
      expect(after.documents).toBe(before.documents + 1);
      expect(after.files).toBe(before.files + 1);
      await page.goto('about:blank');   // the fixture runs axe after each test and axe needs script; the failed-state spec says the same
    });
  });
});
