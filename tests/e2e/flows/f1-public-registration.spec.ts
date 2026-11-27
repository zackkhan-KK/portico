import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { fillForm, liveForm, submissionBody, syntheticValues, tinyPdf } from '../helpers.ts';

const FORM = 'commercial_registration';

test.describe(`${FLOWS.F1.id}: ${FLOWS.F1.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F1.surfaces));

  test('anonymous visitor registers a business with two attachments and gets a reference number', async ({ page, request, a11y }) => {
    const form = await liveForm(request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);

    // The page renders from the stored schema: every field is present by its label.
    for (const f of form.fields) await expect(page.getByLabel(f.label, { exact: true }), f.key).toBeVisible();
    await a11y('empty form');

    // Submitting empty reports each required field, in text, and moves focus to the errors.
    await page.getByRole('button', { name: /submit|register/i }).click();
    for (const f of form.fields.filter((x) => x.required && x.default === undefined)) {
      await expect(page.getByLabel(f.label, { exact: true }), `${f.key} invalid`).toHaveAttribute('aria-invalid', 'true');
    }
    await expect(page.locator(':focus')).toBeVisible();
    await a11y('validation errors');

    await fillForm(page, form.fields, syntheticValues(form.fields));
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.getByLabel(files.label, { exact: true }).setInputFiles([tinyPdf('lease.pdf'), tinyPdf('insurance.pdf')]);
    await expect(page.getByText('lease.pdf')).toBeVisible();

    // The attachments travel as parts of the form POST itself: one multipart request to the registration URL,
    // carrying both files. There is no separate upload call.
    const posted = page.waitForRequest((r) => r.method() === 'POST' && new URL(r.url()).pathname === ROUTES.publicForm(FORM));
    await page.getByRole('button', { name: /submit|register/i }).click();
    const req = await posted;
    expect(req.headers()['content-type'] ?? '', 'form POST content type').toMatch(/^multipart\/form-data; boundary=/);
    const raw = req.postDataBuffer()?.toString('latin1') ?? '';
    expect(raw, 'first attachment is a part of the POST').toContain('filename="lease.pdf"');
    expect(raw, 'second attachment is a part of the POST').toContain('filename="insurance.pdf"');

    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
  });

  test('a double submit with the same Idempotency-Key creates one registration', async ({ request }) => {
    const form = await liveForm(request, FORM);
    const body = submissionBody(form, syntheticValues(form.fields));
    const headers = { 'Idempotency-Key': `e2e-${Date.now()}` };
    const first = await request.post('/api/public/submissions', { data: body, headers });
    const second = await request.post('/api/public/submissions', { data: body, headers });
    expect(first.status()).toBe(201);
    expect([200, 201]).toContain(second.status());
    expect(await second.json()).toEqual(await first.json());
  });

  test('unknown fields are rejected with 400, never silently stripped', async ({ request }) => {
    const form = await liveForm(request, FORM);
    const res = await request.post('/api/public/submissions', {
      data: submissionBody(form, { ...syntheticValues(form.fields), favourite_colour: 'teal' }),
    });
    expect(res.status()).toBe(400);
    expect(JSON.stringify(await res.json())).toContain('favourite_colour');
  });

  test('an attachment whose type is outside the allowlist is refused on the form POST, and nothing is created', async ({ page, request }) => {
    const form = await liveForm(request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields, syntheticValues(form.fields));
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    const exe = { name: 'tool.exe', mimeType: 'application/x-msdownload', buffer: Buffer.from('MZ\x90\x00synthetic, not executable') };
    await page.getByLabel(files.label, { exact: true }).setInputFiles([exe]);
    await page.getByRole('button', { name: /submit|register/i }).click();

    // Refused in text, on the file field, and the page is still the form (no confirmation, no reference number).
    await expect(page.getByLabel(files.label, { exact: true })).toHaveAttribute('aria-invalid', 'true');
    await expect(page.getByText(/tool\.exe/i).first()).toBeVisible();
    await expect(page.getByText(/not (an )?allowed|unsupported|file type|pdf|image/i).first()).toBeVisible();
    await expect(page.getByText(/reference/i)).toHaveCount(0);
  });
});
