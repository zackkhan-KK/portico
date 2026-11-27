import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { fillForm, liveForm, submissionBody, syntheticValues, tinyPdf } from '../helpers.ts';

const FORM = 'commercial_registration';

// W2.1 delivers everything in F1 except attachments. The surfaces it needs today:
const WITHOUT_ATTACHMENTS = ['api:public-forms', 'api:public-submissions', 'ui:public-form'] as const;

test.describe(`${FLOWS.F1.id}: ${FLOWS.F1.title}`, () => {
  test('anonymous visitor registers a business (no attachments yet) and gets a reference number', async ({ page, request, a11y, surfaces }) => {
    await surfaces.require(WITHOUT_ATTACHMENTS);
    const form = await liveForm(request, FORM);
    // Attachments arrive with W2.2; every other field is rendered, labelled and required exactly as the schema says.
    const fields = form.fields.filter((f) => f.type !== 'file_multi');
    await page.goto(ROUTES.publicForm(FORM));
    await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);

    // The page renders from the stored schema: every field is present by its label.
    for (const f of fields) await expect(page.getByLabel(f.label, { exact: true }), f.key).toBeVisible();
    await a11y('empty form');

    // Submitting empty reports each required field, in text, and moves focus to the errors.
    await page.getByRole('button', { name: /submit|register/i }).click();
    for (const f of fields.filter((x) => x.required && x.default === undefined)) {
      await expect(page.getByLabel(f.label, { exact: true }), `${f.key} invalid`).toHaveAttribute('aria-invalid', 'true');
    }
    await expect(page.locator(':focus')).toBeVisible();
    // Item 5: the title says the page now holds errors, so a screen reader announces it on load.
    expect(await page.title()).toContain(`Error: ${form.title}`);
    // Item 6: focus is on the error summary itself, not merely on something visible.
    await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe('error-summary');
    await a11y('validation errors');

    await fillForm(page, fields, syntheticValues(fields));
    await page.getByRole('button', { name: /submit|register/i }).click();

    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
  });

  // W2.2: the attachment step. Files go through the form itself (multipart), so this needs the same surfaces as the
  // step above; flows.ts F1.surfaces also lists api:public-uploads (a presigned-upload endpoint this design does not have).
  test('anonymous visitor registers a business with two attachments and gets a reference number', async ({ page, request, a11y, surfaces }) => {
    await surfaces.require(WITHOUT_ATTACHMENTS);
    const form = await liveForm(request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);

    for (const f of form.fields) await expect(page.getByLabel(f.label, { exact: true }), f.key).toBeVisible();
    await a11y('empty form');

    await page.getByRole('button', { name: /submit|register/i }).click();
    for (const f of form.fields.filter((x) => x.required && x.default === undefined)) {
      await expect(page.getByLabel(f.label, { exact: true }), `${f.key} invalid`).toHaveAttribute('aria-invalid', 'true');
    }
    await expect(page.locator(':focus')).toBeVisible();
    await a11y('validation errors');

    await fillForm(page, form.fields, syntheticValues(form.fields));
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.getByLabel(files.label, { exact: true }).setInputFiles([tinyPdf('lease.pdf'), tinyPdf('insurance.pdf')]);
    await expect(page.getByText('lease.pdf')).toBeVisible();      // the chosen-files list the control shows
    await a11y('files chosen');
    await page.getByRole('button', { name: /submit|register/i }).click();

    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
  });

  test('a double submit with the same Idempotency-Key creates one registration', async ({ request, surfaces }) => {
    await surfaces.require(WITHOUT_ATTACHMENTS);
    const form = await liveForm(request, FORM);
    const body = submissionBody(form, syntheticValues(form.fields));
    // At least 22 characters (review item 12).
    const headers = { 'Idempotency-Key': `e2e-${Date.now()}-${Math.random().toString(36).slice(2)}` };
    const first = await request.post('/api/public/submissions', { data: body, headers });
    const second = await request.post('/api/public/submissions', { data: body, headers });
    expect(first.status()).toBe(201);
    expect([200, 201]).toContain(second.status());
    expect(await second.json()).toEqual(await first.json());
  });

  test('unknown fields are rejected with 400, never silently stripped', async ({ request, surfaces }) => {
    await surfaces.require(WITHOUT_ATTACHMENTS);
    const form = await liveForm(request, FORM);
    const res = await request.post('/api/public/submissions', {
      data: submissionBody(form, { ...syntheticValues(form.fields), favourite_colour: 'teal' }),
    });
    expect(res.status()).toBe(400);
    expect(JSON.stringify(await res.json())).toContain('favourite_colour');
  });

  // PENDING W2.2: POST /api/public/uploads does not exist yet, so the surface probe skips this.
  test('a content type outside the allowlist is refused', async ({ request, surfaces }) => {
    await surfaces.require(['api:public-uploads']);
    const res = await request.post('/api/public/uploads', {
      data: { filename: 'tool.exe', content_type: 'application/x-msdownload', byte_size: 2048 },
    });
    expect(res.status()).toBe(415);
  });
});
