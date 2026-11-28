import { test, expect } from '../fixtures/test.ts';
import type { Page } from '@playwright/test';
import { ROUTES } from './routes.ts';
import { tinyPdf } from './helpers.ts';

/**
 * The file-size pre-check on the public form, in a real browser (PILOT-READINESS gap 27; W9's spec docs/design/surface-upload-precheck.md, acceptance checks 1 to 12).
 * The 413 page and the raw-socket proofs (checks 13 and 14) are in public-attachments.spec.ts and request-limits.spec.ts.
 * Not measured here, and recorded as NOT MEASURED (a person is needed): spec checks 15 to 18 (keyboard-only pass, NVDA and VoiceOver on the input, the blocked submit and the 413 page,
 * and forced colours).
 */
const FORM = 'commercial_registration';
const FIELD = '#field-documents';
const MB = 1024 * 1024;
const SUBMIT = 'form button[type="submit"]';

/** A PDF-looking file of EXACTLY n bytes (n at least 17). */
const bytes = (n: number, name = 'x.pdf') => ({ name, mimeType: 'application/pdf', buffer: Buffer.concat([Buffer.from('%PDF-1.4\n'), Buffer.alloc(n - 16, 0x20), Buffer.from('\n%%EOF\n')]) });

const posts = (page: Page) => {
  const seen: string[] = [];
  page.on('request', (r) => { if (r.method() === 'POST' && r.url().includes('/register/')) seen.push(r.url()); });
  return seen;
};

const sentence = (page: Page, selector = `${FIELD}-error .field-error`) =>
  page.locator(selector).first().evaluate((el) => {
    const clone = el.cloneNode(true) as HTMLElement;
    clone.querySelectorAll('.visually-hidden').forEach((x) => x.remove());      // the hidden "Error: " prefix is not part of the sentence
    return (clone.textContent ?? '').trim();
  });

test.describe('public form: the file size pre-check (script on)', () => {
  test.beforeEach(async ({ surfaces, page }) => {
    await surfaces.require(['ui:public-form', 'api:public-forms']);
    await page.goto(ROUTES.publicForm(FORM));
  });

  // ---- check 1 and 2: one file too large ---------------------------------------------------------------------------------------------

  test('one file over the limit: the status, the one sentence, the list, the input and where focus is (check 1)', async ({ page }) => {
    const input = page.locator(FIELD);
    await input.focus();
    await input.setInputFiles(bytes(13_107_200, 'contract.pdf'));                  // exactly 12.5 MB

    await expect(page.locator(`${FIELD}-status`)).toHaveText('1 of 1 files cannot be sent. Each problem is listed below.');
    await expect(page.locator(`${FIELD}-error .field-error`)).toHaveCount(1);
    expect(await sentence(page)).toBe('contract.pdf is 12.5 MB. Each file can be up to 10 MB. Choose a smaller file.');
    await expect(page.locator(`${FIELD}-files li`)).toHaveCount(1);
    await expect(page.locator(`${FIELD}-files li.file-bad`)).toContainText('contract.pdf (12.5 MB)');
    await expect(page.locator(`${FIELD}-files li.file-bad .visually-hidden`)).toHaveText('Problem: ');
    await expect(input).toHaveAttribute('aria-invalid', 'true');
    const described = (await input.getAttribute('aria-describedby')) ?? '';
    expect(described.split(/\s+/)).toEqual(expect.arrayContaining(['field-documents-hint', 'field-documents-error']));
    expect(await page.evaluate(() => document.activeElement?.id)).toBe('field-documents');     // a change never takes focus
  });

  test('a file of 10.04 MB reads 10.1 MB against 10 MB, never equal to the limit (check 2)', async ({ page }) => {
    await page.locator(FIELD).setInputFiles(bytes(10_527_704, 'a.pdf'));

    expect(await sentence(page)).toBe('a.pdf is 10.1 MB. Each file can be up to 10 MB. Choose a smaller file.');
    await expect(page.locator(`${FIELD}-files li`)).toContainText('a.pdf (10.1 MB)');
  });

  // ---- checks 3 and 4: the blocked submit ----------------------------------------------------------------------------------------------

  test('Submit with a too-large file sends no request, shows the summary first in main, moves focus there and prefixes the title (check 3)', async ({ page }) => {
    const sent = posts(page);
    const title = await page.title();
    await page.locator(FIELD).setInputFiles(bytes(11 * MB + 1, 'big.pdf'));

    await page.locator(SUBMIT).click();

    await expect(page.locator('#error-summary')).toBeVisible();
    expect(await page.evaluate(() => document.querySelector('main')?.firstElementChild?.id)).toBe('error-summary');      // before the h1
    await expect(page.locator('#error-summary')).toHaveAttribute('role', 'group');
    await expect(page.locator('#error-summary h2')).toHaveText('There is a problem');
    await expect(page.locator('#error-summary li')).toHaveCount(1);
    await expect(page.locator('#error-summary li a')).toHaveAttribute('href', '#field-documents');
    await expect(page.locator('#error-summary li a')).toHaveText('big.pdf is 11.1 MB. Each file can be up to 10 MB. Choose a smaller file.');
    expect(await page.evaluate(() => document.activeElement?.id)).toBe('error-summary');
    expect(await page.title()).toBe(`Error: ${title}`);
    await expect(page.locator(SUBMIT)).toHaveText('Submit');                          // not "Uploading..."
    await expect(page.locator(SUBMIT)).not.toHaveAttribute('aria-disabled', /.*/);
    await page.waitForTimeout(500);
    expect(sent).toEqual([]);                                                          // NOTHING was posted
  });

  test('pressing Submit again with the problem unfixed rebuilds the one summary, it does not stack (check 3)', async ({ page }) => {
    await page.locator(FIELD).setInputFiles(bytes(11 * MB + 1, 'big.pdf'));
    await page.locator(SUBMIT).click();
    await page.locator(SUBMIT).click();

    await expect(page.locator('#error-summary')).toHaveCount(1);
    await expect(page.locator('#error-summary li')).toHaveCount(1);
    expect(await page.title()).toMatch(/^Error: (?!Error: )/);
  });

  test('the summary link focuses the input; a valid choice clears the entry, the red and aria-invalid, restores the title and does not move focus (check 4)', async ({ page }) => {
    const title = await page.title();
    const input = page.locator(FIELD);
    await input.setInputFiles(bytes(11 * MB + 1, 'big.pdf'));
    await page.locator(SUBMIT).click();

    await page.locator('#error-summary li a').click();
    expect(await page.evaluate(() => document.activeElement?.id)).toBe('field-documents');

    await input.setInputFiles(tinyPdf('ok.pdf'));
    await expect(page.locator('#error-summary')).toHaveCount(0);
    await expect(page.locator(`${FIELD}-error`)).toHaveCount(0);
    await expect(input).not.toHaveAttribute('aria-invalid', /.*/);
    await expect(page.locator('.field--error:has(#field-documents)')).toHaveCount(0);
    await expect(page.locator(`${FIELD}-status`)).toHaveText('1 file chosen.');
    expect(await page.title()).toBe(title);
    expect(await page.evaluate(() => document.activeElement?.id)).toBe('field-documents');      // the registrant is choosing files: focus stays
    expect((await input.getAttribute('aria-describedby')) ?? '').not.toContain('field-documents-error');
  });

  // ---- check 5: too many files ---------------------------------------------------------------------------------------------------------

  test('six files against a limit of five: the status says it, the error container says it once, and Submit sends nothing (check 5)', async ({ page }) => {
    const sent = posts(page);
    await page.locator(FIELD).setInputFiles(Array.from({ length: 6 }, (_, i) => tinyPdf(`f${i}.pdf`)));

    await expect(page.locator(`${FIELD}-status`)).toHaveText('You chose 6 files and you can attach up to 5 files. Choose up to 5 files again.');
    await expect(page.locator(`${FIELD}-error .field-error`)).toHaveCount(1);
    expect(await sentence(page)).toBe('You chose 6 files and you can attach up to 5 files. Choose up to 5 files again.');
    await expect(page.locator(`${FIELD}-files li.file-bad`)).toHaveCount(0);           // none marked individually
    await page.locator(SUBMIT).click();
    await expect(page.locator('#error-summary li')).toHaveCount(1);
    await page.waitForTimeout(300);
    expect(sent).toEqual([]);
  });

  // ---- check 6: the total, one field and two fields -----------------------------------------------------------------------------------

  test('files that add up over the post cap less the headroom are refused with the total sentence naming the cap (check 6)', async ({ page }) => {
    const sent = posts(page);
    // The seeded form cannot be made to exceed 56 MB (5 files of 10 MB), so the cap the SERVER wrote on the form is lowered here: the script reads it from the form, never from itself.
    expect(await page.locator('form').getAttribute('data-max-total')).toBe(String(56 * MB));
    expect(await page.locator('form').getAttribute('data-total-headroom')).toBe(String(256 * 1024));
    await page.locator('form').evaluate((f, mb) => { (f as HTMLElement).dataset.maxTotal = String(3 * mb); }, MB);

    await page.locator(FIELD).setInputFiles([bytes(2 * MB, 'a.pdf'), bytes(2 * MB, 'b.pdf')]);

    await expect(page.locator(`${FIELD}-status`)).toHaveText('The files you chose add up to 4 MB. All the files together can be up to 3 MB. Remove some files or choose smaller ones.');
    expect(await sentence(page)).toBe('The files you chose add up to 4 MB. All the files together can be up to 3 MB. Remove some files or choose smaller ones.');
    await expect(page.locator(FIELD)).toHaveAttribute('aria-invalid', 'true');
    await page.locator(SUBMIT).click();
    await expect(page.locator('#error-summary li')).toHaveCount(1);
    await page.waitForTimeout(300);
    expect(sent).toEqual([]);
  });

  test('the headroom is silent: a total just under the cap but over cap minus 256 KB is refused, one just under that is accepted (check 6)', async ({ page }) => {
    await page.locator('form').evaluate((f, mb) => { (f as HTMLElement).dataset.maxTotal = String(3 * mb); }, MB);

    // cap 3 MB = 3 145 728 B; the pre-check stops at the cap less 256 KB (262 144 B) = 2 883 584 B
    await page.locator(FIELD).setInputFiles([bytes(MB + 400_000, 'a.pdf'), bytes(MB + 400_000, 'b.pdf')]);       // 2 897 152 B: under the cap, over cap minus headroom
    await expect(page.locator(`${FIELD}-status`)).toContainText('The files you chose add up to 2.8 MB. All the files together can be up to 3 MB.');

    await page.locator(FIELD).setInputFiles([bytes(MB + 300_000, 'a.pdf'), bytes(MB + 300_000, 'b.pdf')]);       // 2 697 152 B: under both
    await expect(page.locator(`${FIELD}-status`)).toHaveText('2 files chosen, 2.6 MB in all.');
  });

  test('two file fields that together exceed the cap are both marked and the summary lists the total once (check 6)', async ({ page }) => {
    await page.locator('form').evaluate((form, mb) => {
      const wrap = document.querySelector('#field-documents')!.closest('.field')!;
      const copy = wrap.cloneNode(true) as HTMLElement;
      copy.innerHTML = copy.innerHTML.replaceAll('field-documents', 'field-extra').replaceAll('f.documents', 'f.extra');
      wrap.after(copy);
      (form as HTMLElement).dataset.maxTotal = String(3 * mb);
    }, MB);

    await page.locator(FIELD).setInputFiles(bytes(2 * MB, 'a.pdf'));
    await page.locator('#field-extra').setInputFiles(bytes(2 * MB, 'b.pdf'));

    await expect(page.locator(FIELD)).toHaveAttribute('aria-invalid', 'true');
    await expect(page.locator('#field-extra')).toHaveAttribute('aria-invalid', 'true');
    await page.locator(SUBMIT).click();
    await expect(page.locator('#error-summary li')).toHaveCount(1);
    await expect(page.locator('#error-summary li')).toContainText('The files you chose add up to 4 MB');
  });

  // ---- check 7: an empty file ---------------------------------------------------------------------------------------------------------

  test('an empty file is marked and blocks, with the empty-file sentence (check 7)', async ({ page }) => {
    const sent = posts(page);
    await page.locator(FIELD).setInputFiles({ name: 'blank.pdf', mimeType: 'application/pdf', buffer: Buffer.alloc(0) });

    expect(await sentence(page)).toBe('blank.pdf is empty. Choose a file that has content.');
    await expect(page.locator(`${FIELD}-files li.file-bad`)).toContainText('blank.pdf');
    await page.locator(SUBMIT).click();
    await expect(page.locator('#error-summary li a')).toHaveText('blank.pdf is empty. Choose a file that has content.');
    await page.waitForTimeout(300);
    expect(sent).toEqual([]);
  });

  test('every bad file is listed in the summary, one item each, as the server does (spec section 6)', async ({ page }) => {
    await page.locator(FIELD).setInputFiles([bytes(11 * MB, 'one.pdf'), bytes(12 * MB, 'two.pdf'), tinyPdf('fine.pdf')]);
    await page.locator(SUBMIT).click();

    await expect(page.locator(`${FIELD}-status`)).toHaveText('2 of 3 files cannot be sent. Each problem is listed below.');
    await expect(page.locator('#error-summary li')).toHaveCount(2);
    await expect(page.locator(`${FIELD}-error .field-error`)).toHaveCount(2);
    await expect(page.locator(`${FIELD}-files li.file-bad`)).toHaveCount(2);
  });

  // ---- check 8: the good path is unchanged --------------------------------------------------------------------------------------------

  test('a valid choice is not blocked: no summary, the state is the fine one, and the Submit is the normal one (check 8)', async ({ page }) => {
    await page.locator(FIELD).setInputFiles([tinyPdf('a.pdf'), tinyPdf('b.pdf'), tinyPdf('c.pdf')]);

    await expect(page.locator(`${FIELD}-status`)).toHaveText(/^3 files chosen, [\d.]+ KB in all\.$|^3 files chosen, [\d.]+ MB in all\.$/);
    await expect(page.locator('#error-summary')).toHaveCount(0);
    await expect(page.locator(FIELD)).not.toHaveAttribute('aria-invalid', /.*/);
  });

  // ---- check 9: one live region -------------------------------------------------------------------------------------------------------

  test('only the status line is a live region: the wrapper and the list are not (check 9)', async ({ page }) => {
    await page.locator(FIELD).setInputFiles([tinyPdf('a.pdf'), tinyPdf('b.pdf')]);

    await expect(page.locator('.file-state')).not.toHaveAttribute('aria-live', /.*/);
    await expect(page.locator(`${FIELD}-status`)).toHaveAttribute('role', 'status');
    expect(await page.locator(`${FIELD}-files`).evaluate((el) => el.closest('[aria-live], [role="status"], [role="alert"], [role="log"]'))).toBeNull();
    expect(await page.locator('[aria-live], [role="status"]').count()).toBe(1);
  });

  // ---- check 10: a long name, 320 px, axe ----------------------------------------------------------------------------------------------

  test('a 100-character file name wraps at 320 px in the list, the error container and the summary (check 10)', async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 800 });
    const long = `${'a'.repeat(96)}.pdf`;
    await page.locator(FIELD).setInputFiles(bytes(11 * MB, long));
    await page.locator(SUBMIT).click();

    await expect(page.locator(`${FIELD}-files li`)).toContainText(long);
    await expect(page.locator(`${FIELD}-error`)).toContainText(long);
    await expect(page.locator('#error-summary')).toContainText(long);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
  });

  test('axe is clean in the fine state, a too-large file, too many files, the total, and with the summary shown (check 10)', async ({ page, a11y }) => {
    await page.locator(FIELD).setInputFiles(tinyPdf('ok.pdf'));
    await a11y('state 2: chosen, fine');

    await page.locator(FIELD).setInputFiles(bytes(11 * MB, 'big.pdf'));
    await a11y('state 3: a file too large');
    await page.locator(SUBMIT).click();
    await a11y('state 3 with the summary');

    await page.locator(FIELD).setInputFiles(Array.from({ length: 6 }, (_, i) => tinyPdf(`f${i}.pdf`)));
    await a11y('state 5: too many');

    await page.locator('form').evaluate((f, mb) => { (f as HTMLElement).dataset.maxTotal = String(3 * mb); }, MB);
    await page.locator(FIELD).setInputFiles([bytes(2 * MB, 'a.pdf'), bytes(2 * MB, 'b.pdf')]);
    await a11y('state 6: the total');
  });
});

// ---- check 11 and 12: one wording, whoever answers; and with no script the server answers ---------------------------------------------------

test.describe('public form: the pre-check and the server say the same words (script off for the server half)', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form', 'api:public-forms']));

  for (const [label, size] of [['one byte over 10 MB', 10 * MB + 1], ['10.04 MB', 10_527_704], ['11 MB and a byte', 11 * MB + 1], ['exactly 12.5 MB', 13_107_200]] as const) {
    test(`a file of ${label}: the pre-check's sentence equals the server's (check 11)`, async ({ page, browser, baseURL }) => {
      await page.goto(ROUTES.publicForm(FORM));
      await page.locator(FIELD).setInputFiles(bytes(size, 'same.pdf'));
      const client = await sentence(page);

      const ctx = await browser.newContext({ javaScriptEnabled: false, ignoreHTTPSErrors: true, baseURL });
      try {
        const bare = await ctx.newPage();
        await bare.goto(ROUTES.publicForm(FORM));
        await bare.locator('#field-legal_name').fill('Kept Answers LLC');
        await bare.locator(FIELD).setInputFiles(bytes(size, 'same.pdf'));
        const [response] = await Promise.all([bare.waitForResponse((r) => r.request().method() === 'POST'), bare.locator(SUBMIT).click()]);

        expect(response.status()).toBe(400);
        const server = await sentence(bare);
        expect(server).toBe(client);
        // check 12, the same post: the answers are kept and the files must be chosen again, in the sentence the server already adds
        await expect(bare.locator('#field-legal_name')).toHaveValue('Kept Answers LLC');
        await expect(bare.locator('#error-summary')).toContainText('Choose your files again. Your browser cannot keep them after an error.');
      } finally { await ctx.close(); }
    });
  }
});
