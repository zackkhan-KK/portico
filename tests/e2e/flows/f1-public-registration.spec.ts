import { test, expect } from '../../fixtures/test.ts';
import type { Page, Request } from '@playwright/test';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { queryRows } from '../../lib/db.ts';
import { disguisedExe, fillForm, liveForm, postRegistration, rowsForLegalName, submissionBody, syntheticValues, tinyPdf } from '../helpers.ts';

const FORM = 'commercial_registration';

// W2.1 delivers everything in F1 except attachments; W2.2 adds them. The surfaces F1 needs today (the page, its form POST
// and the JSON form endpoint). Attachments are multipart parts of the page's own POST: there is no upload surface.
const PUBLIC = ['api:public-forms', 'api:public-submissions', 'ui:public-form'] as const;
const PUBLIC_WITH_DB = [...PUBLIC, 'env:database'] as const;
// Specs that choose files also need the file control, which W2.2 adds to the page (surface ui:attachments; skips until it exists).
const WITH_FILES = [...PUBLIC, 'ui:attachments'] as const;
const WITH_FILES_DB = [...WITH_FILES, 'env:database'] as const;

const escapeRe = (s: string) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
const isFormPost = (r: Request) => r.method() === 'POST' && new URL(r.url()).pathname === ROUTES.publicForm(FORM);
const submitButton = (page: Page) => page.getByRole('button', { name: /submit|register/i });

test.describe(`${FLOWS.F1.id}: ${FLOWS.F1.title}`, () => {
  test('anonymous visitor registers a business (no attachments) and gets a reference number', async ({ page, request, a11y, surfaces }) => {
    await surfaces.require(PUBLIC);
    const form = await liveForm(request, FORM);
    const fields = form.fields.filter((f) => f.type !== 'file_multi');
    await page.goto(ROUTES.publicForm(FORM));
    await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);

    // The page renders from the stored schema: every field is present by its label.
    for (const f of fields) await expect(page.getByLabel(f.label, { exact: true }), f.key).toBeVisible();
    await a11y('empty form');

    // Submitting empty reports each required field, in text, and moves focus to the errors.
    await submitButton(page).click();
    for (const f of fields.filter((x) => x.required && x.default === undefined)) {
      await expect(page.getByLabel(f.label, { exact: true }), `${f.key} invalid`).toHaveAttribute('aria-invalid', 'true');
    }
    await expect(page.locator(':focus')).toBeVisible();
    // The title says the page now holds errors, so a screen reader announces it on load.
    expect(await page.title()).toContain(`Error: ${form.title}`);
    // Focus is on the error summary itself, not merely on something visible.
    await expect.poll(() => page.evaluate(() => document.activeElement?.id)).toBe('error-summary');
    await a11y('validation errors');

    await fillForm(page, fields, syntheticValues(fields));
    await submitButton(page).click();

    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
  });

  test('anonymous visitor registers a business with two attachments: ONE multipart POST, no upload call, a reference number', async ({ page, request, a11y, surfaces }) => {
    await surfaces.require(WITH_FILES);
    const form = await liveForm(request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields, syntheticValues(form.fields));
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.getByLabel(files.label, { exact: true }).setInputFiles([tinyPdf('lease.pdf'), tinyPdf('insurance.pdf')]);
    await expect(page.getByText('lease.pdf')).toBeVisible();      // the chosen-files list the control shows
    await a11y('files chosen');

    // What the browser is about to send, read from the form itself: multipart, and the file input contributes one part PER FILE
    // under the one name f.documents. (Chromium does not expose the bytes of a multipart request with file parts, neither through
    // Playwright nor the DevTools protocol, so the wire body cannot be read back. The server side is proven in the next test:
    // two document rows for the one registration.)
    const outgoing = await page.evaluate(() => {
      const f = document.querySelector('form')!;
      return { enctype: f.enctype, method: f.method, parts: new FormData(f).getAll('f.documents').map((v) => (v as File).name) };
    });
    expect(outgoing).toEqual({ enctype: 'multipart/form-data', method: 'post', parts: ['lease.pdf', 'insurance.pdf'] });

    // Record every request from here on, BEFORE the click: exactly one POST to the form, and nothing at the removed upload path.
    const posts: Request[] = [];
    const uploadCalls: string[] = [];
    page.on('request', (r) => {
      if (isFormPost(r)) posts.push(r);
      if (new URL(r.url()).pathname.startsWith('/api/public/uploads')) uploadCalls.push(r.url());
    });
    await submitButton(page).click();
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);

    expect(posts, 'POSTs to the registration URL').toHaveLength(1);
    expect(uploadCalls, 'requests to /api/public/uploads').toEqual([]);
    expect(posts[0]!.headers()['content-type'] ?? '', 'form POST content type').toMatch(/^multipart\/form-data; boundary=/);
  });

  // The two attachments differ in size, so a registration that stored one file twice, or only the first, cannot pass.
  const LEASE = tinyPdf('lease.pdf');
  const INSURANCE = tinyPdf('insurance.pdf', 137);

  test('both attachments are stored against the one registration, in the right tenant, pending or clean, and never downloadable before they are clean', async ({ page, request, surfaces, baseURL, as }) => {
    await surfaces.require([...WITH_FILES_DB, 'env:accounts']);
    const form = await liveForm(request, FORM);
    const values = syntheticValues(form.fields);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields, values);
    const files = form.fields.find((f) => f.type === 'file_multi')!;
    await page.getByLabel(files.label, { exact: true }).setInputFiles([LEASE, INSURANCE]);
    await submitButton(page).click();
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    const shownReference = (await page.getByText(/your reference number is/i).locator('strong').textContent())?.trim();
    expect(shownReference).toMatch(/[A-Z0-9][A-Z0-9-]{5,}/);

    const name = String(values.legal_name);
    expect(rowsForLegalName(name)).toEqual({ businesses: 1, submissions: 1, documents: 2 });
    const lit = name.replace(/'/g, "''");

    // Tenant isolation is never on trust: every row belongs to the tenant of the HOST the form was posted to.
    const slug = new URL(baseURL!).hostname.split('.')[0]!;
    const [tenant] = queryRows<{ id: string }>(`select id from tenant where slug = '${slug}'`);
    expect(tenant, `tenant ${slug} exists`).toBeDefined();
    const [business] = queryRows<{ id: string; tenant_id: string }>(`select id, tenant_id from business where legal_name = '${lit}'`);
    const [submission] = queryRows<{ id: string; tenant_id: string; business_id: string; reference: string }>(
      `select id, tenant_id, business_id, reference from submission where data->>'legal_name' = '${lit}'`,
    );
    const docs = queryRows<{ id: string; tenant_id: string; submission_id: string; content_type: string; scan_status: string; byte_size: number }>(
      `select d.id, d.tenant_id, d.submission_id, d.content_type, d.scan_status, d.byte_size from submission_document d join submission s on s.id = d.submission_id where s.data->>'legal_name' = '${lit}' order by d.byte_size`,
    );
    // And absent for the other tenant: a row made on this host must not exist under othercity.
    const [other] = queryRows<{ id: string }>(`select id from tenant where slug = 'othercity'`);
    expect(other, 'othercity is seeded in the served database (tests/fixtures/serve-othercity.sql)').toBeDefined();
    expect(queryRows(`select id from business where legal_name = '${lit}' and tenant_id = '${other!.id}'`), 'business under othercity').toEqual([]);
    expect(queryRows(`select id from submission where data->>'legal_name' = '${lit}' and tenant_id = '${other!.id}'`), 'submission under othercity').toEqual([]);
    expect(business!.tenant_id, 'business tenant').toBe(tenant!.id);
    expect(submission!.tenant_id, 'submission tenant').toBe(tenant!.id);
    for (const d of docs) expect(d.tenant_id, 'document tenant').toBe(tenant!.id);
    // The submission is linked to THIS registration's business, and every document to THIS submission.
    expect(submission!.business_id, 'submission.business_id').toBe(business!.id);
    for (const d of docs) expect(d.submission_id, 'document.submission_id').toBe(submission!.id);
    // What the visitor was told is what was stored.
    expect(shownReference).toBe(submission!.reference);

    // Both files, with their own sizes, awaiting a scan. Not asserted: the file NAMES. The database stores the storage key in
    // submission_document.filename, so the visitor's original names are not kept anywhere (migration 011, item 3, is where they go).
    expect(docs.map((d) => d.byte_size)).toEqual([LEASE.buffer.length, INSURANCE.buffer.length]);
    expect(docs.map((d) => d.content_type)).toEqual(['application/pdf', 'application/pdf']);
    // Not "pending": an app with a scan worker running may have scanned them by the time this reads. The invariant that holds either way is that a file is
    // `pending` or `clean` (never infected or skipped: these are harmless PDFs), and that a staff download is refused unless the file is clean.
    for (const d of docs) expect(['pending', 'clean'], `scan status of a fresh upload (${d.byte_size} bytes)`).toContain(d.scan_status);

    // The download, checked against the status read on BOTH sides of the request so a scan landing in between cannot make this flaky: still pending on both
    // sides means refused (not 2xx, no attachment stream); clean on both sides means served. (Once clean, a file never goes back.)
    const api = await as('staff_viewer');
    for (const d of docs) {
      const statusOf = () => queryRows<{ scan_status: string }>(`select scan_status from submission_document where id = '${d.id}'`)[0]!.scan_status;
      const before = statusOf();
      // The route W2's scan feature serves (DocumentEndpoints: GET /api/staff/documents/{id}/download). W3's staff queue links to /api/staff/submissions/{id}/documents/{id}/download
      // (tests/e2e/staff-queue.spec.ts); the two are not yet one route, and until they are this test follows the app that stores the attachments.
      const res = await api.get(`/api/staff/documents/${d.id}/download`);
      const after = statusOf();
      const what = `download of the ${d.byte_size}-byte file (scan ${before} -> ${after}, HTTP ${res.status()})`;
      // A route that does not exist answers 404, which would satisfy "refused" without testing anything: never accept it.
      expect(res.status(), `${what}: the download route exists`).not.toBe(404);
      if (before === 'pending' && after === 'pending') {
        expect(res.status(), what).toBeGreaterThanOrEqual(400);
        expect(res.headers()['content-disposition'], what).toBeUndefined();
      } else if (before === 'clean') {
        expect(res.status(), what).toBe(200);
      }
      // Whatever the timing, a file is only ever served once it is clean.
      if (res.ok()) expect(after, what).toBe('clean');
    }
  });

  test('a double click on Submit creates one registration, and the page that answers shows its reference', async ({ page, request, surfaces }) => {
    await surfaces.require(PUBLIC_WITH_DB);
    const form = await liveForm(request, FORM);
    const fields = form.fields.filter((f) => f.type !== 'file_multi');
    const values = syntheticValues(fields);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, fields, values);
    const posts: Request[] = [];
    page.on('request', (r) => { if (isFormPost(r)) posts.push(r); });
    await submitButton(page).dblclick();
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    const shown = (await page.getByText(/your reference number is/i).locator('strong').textContent())?.trim();

    // However many POSTs left the browser, they carry one idempotency key, so the database holds one registration.
    expect(posts.length, 'POSTs sent by a double click').toBeGreaterThanOrEqual(1);
    expect(rowsForLegalName(String(values.legal_name))).toEqual({ businesses: 1, submissions: 1, documents: 0 });
    const [stored] = queryRows<{ reference: string }>(`select reference from submission where data->>'legal_name' = '${String(values.legal_name).replace(/'/g, "''")}'`);
    expect(shown).toBe(stored!.reference);
  });

  // An attachment that is refused is refused as a whole: the POST answers 400, the summary names the file and says what is
  // accepted, the file field is marked invalid, and NOTHING is written (no business, no submission, no document).
  const refusals = [
    { title: 'a .exe attachment (its name and type say so)', file: { name: 'tool.exe', mimeType: 'application/x-msdownload', buffer: Buffer.from('MZ\x90\x00synthetic, not a program', 'latin1') } },
    { title: 'a renamed .exe: lease.pdf, MIME application/pdf, but the bytes of an executable (the end-to-end proof of the magic-byte check)', file: disguisedExe('lease.pdf') },
  ];
  for (const { title, file } of refusals) {
    test(`${title} is refused on the form POST, and nothing is created`, async ({ page, request, surfaces }) => {
      await surfaces.require(WITH_FILES_DB);
      const form = await liveForm(request, FORM);
      const values = syntheticValues(form.fields);
      await page.goto(ROUTES.publicForm(FORM));
      await fillForm(page, form.fields, values);
      const files = form.fields.find((f) => f.type === 'file_multi')!;
      await page.getByLabel(files.label, { exact: true }).setInputFiles([file]);

      const response = page.waitForResponse((r) => isFormPost(r.request()));
      await submitButton(page).click();
      expect((await response).status(), 'status of the form POST').toBe(400);

      // The error summary holds a LINK that names the file and says what is accepted (not the hint, which says the same words).
      const link = page.locator('#error-summary').getByRole('link', { name: new RegExp(`${escapeRe(file.name)} is not a type we accept`) });
      await expect(link).toBeVisible();
      await expect(link).toHaveAttribute('href', `#field-${files.key}`);
      await expect(page.locator(`#field-${files.key}`)).toHaveAttribute('aria-invalid', 'true');
      await expect(page.getByText(/your reference number is/i)).toHaveCount(0);

      expect(rowsForLegalName(String(values.legal_name))).toEqual({ businesses: 0, submissions: 0, documents: 0 });
    });
  }

  // Tenant isolation is never on trust. The served database holds TWO tenants (tests/fixtures/serve-othercity.sql seeds the second, with
  // its own active form); the tenant is the first label of the HOST. A registration posted on othercity's host must be othercity's, and
  // must not exist for lakeforest, and the reverse.
  test('a registration posted on the OTHER tenant\'s host belongs to that tenant, and is absent for this one', async ({ page, request, surfaces, baseURL }) => {
    await surfaces.require(PUBLIC_WITH_DB);
    const here = new URL(baseURL!);
    const there = new URL(baseURL!);
    there.hostname = 'othercity.localhost';
    const tenantId = (slug: string) => queryRows<{ id: string }>(`select id from tenant where slug = '${slug}'`)[0]?.id;
    const mine = tenantId(here.hostname.split('.')[0]!);
    const theirs = tenantId('othercity');
    expect(theirs, 'othercity is seeded in the served database (tests/fixtures/serve-othercity.sql)').toBeDefined();
    expect(mine).not.toBe(theirs);

    const form = await liveForm(request, FORM);
    const fields = form.fields.filter((f) => f.type !== 'file_multi');
    const values = syntheticValues(fields);
    await page.goto(new URL(ROUTES.publicForm(FORM), there).toString());
    await expect(page.getByRole('heading', { level: 1 })).toContainText('Other City Business Registration');   // the OTHER tenant's form
    await fillForm(page, fields, values);
    await submitButton(page).click();
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);

    const lit = String(values.legal_name).replace(/'/g, "''");
    const countFor = (table: 'business' | 'submission', tenant: string) =>
      queryRows(`select id from ${table} where ${table === 'business' ? 'legal_name' : "data->>'legal_name'"} = '${lit}' and tenant_id = '${tenant}'`).length;
    expect({ business: countFor('business', theirs!), submission: countFor('submission', theirs!) }, 'rows for othercity').toEqual({ business: 1, submission: 1 });
    expect({ business: countFor('business', mine!), submission: countFor('submission', mine!) }, 'rows for this tenant').toEqual({ business: 0, submission: 0 });
  });

  // The same registration through the page's own POST, twice, with the same idempotency key: one business, one submission, and the
  // visitor is told the same reference both times. (The browser double-click above is a UI check; this is the proof.)
  test('two POSTs to the form with the same idempotency key give one registration and the same reference', async ({ request, surfaces }) => {
    await surfaces.require(PUBLIC_WITH_DB);
    const form = await liveForm(request, FORM);
    const fields = form.fields.filter((f) => f.type !== 'file_multi');
    const values = syntheticValues(fields);
    const key = `idem-${Date.now()}-${Math.random().toString(36).slice(2)}-form`;
    const first = await postRegistration(request, FORM, values, { idempotencyKey: key });
    const second = await postRegistration(request, FORM, values, { idempotencyKey: key });
    expect([first.status, second.status], 'statuses').toEqual([200, 200]);
    expect(first.reference, 'first reference').toMatch(/[A-Z0-9][A-Z0-9-]{5,}/);
    expect(second.reference, 'the replay shows the same reference').toBe(first.reference);
    expect(rowsForLegalName(String(values.legal_name))).toEqual({ businesses: 1, submissions: 1, documents: 0 });
  });

  // Antiforgery is real: the SAME complete body is accepted with the token the page issued and refused without it, and the refusal
  // writes nothing. (The authz matrix pins the token-less side for every role; this pins the accepted side.)
  test('a complete body is accepted WITH its antiforgery token and refused WITHOUT it', async ({ request, surfaces }) => {
    await surfaces.require(PUBLIC_WITH_DB);
    const form = await liveForm(request, FORM);
    const fields = form.fields.filter((f) => f.type !== 'file_multi');
    const withToken = syntheticValues(fields);
    const withoutToken = syntheticValues(fields, `${Date.now().toString(36)}x`);
    const ok = await postRegistration(request, FORM, withToken);
    expect(ok.status, 'with the token').toBe(200);   // pinned: the page answers its received page with 200, not 201 or a redirect (QA F8)
    expect(ok.reference).toMatch(/[A-Z0-9][A-Z0-9-]{5,}/);
    const refused = await postRegistration(request, FORM, withoutToken, { token: false });
    expect(refused.status, 'without the token').toBe(400);
    expect(rowsForLegalName(String(withoutToken.legal_name))).toEqual({ businesses: 0, submissions: 0, documents: 0 });
    expect(rowsForLegalName(String(withToken.legal_name))).toEqual({ businesses: 1, submissions: 1, documents: 0 });
  });

  test('a double submit with the same Idempotency-Key creates one registration', async ({ request, surfaces }) => {
    await surfaces.require(PUBLIC);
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

  // The same isolation on the JSON route. A registration is written by two doors (the form page and POST /api/public/submissions); the page test above
  // cannot see a defect that only one door has. A body posted to othercity's host must be othercity's and absent for lakeforest (followup-1 round 1, item 9).
  test('a registration POSTed as JSON on the OTHER tenant\'s host belongs to that tenant, and is absent for this one', async ({ request, surfaces, baseURL }) => {
    await surfaces.require(PUBLIC_WITH_DB);
    const there = new URL(baseURL!);
    there.hostname = 'othercity.localhost';
    const tenantId = (slug: string) => queryRows<{ id: string }>(`select id from tenant where slug = '${slug}'`)[0]?.id;
    const mine = tenantId(new URL(baseURL!).hostname.split('.')[0]!);
    const theirs = tenantId('othercity');
    expect(theirs, 'othercity is seeded in the served database (tests/fixtures/serve-othercity.sql)').toBeDefined();
    expect(mine).not.toBe(theirs);

    // othercity's own copy of the form (a different title; the same fields), fetched on ITS host
    const formRes = await request.get(new URL(`/api/public/forms/${FORM}`, there).toString());
    expect(formRes.status(), 'othercity serves its own form').toBe(200);
    const body = (await formRes.json()) as Record<string, any>;
    expect(String(body.title), 'it is the other tenant\'s form').toContain('Other City');
    const fields = ((body.schema ?? body).sections as { fields: Parameters<typeof syntheticValues>[0] }[]).flatMap((s) => s.fields);
    const values = syntheticValues(fields);
    const headers = { 'Idempotency-Key': `e2e-tenant-json-${Date.now()}-${Math.random().toString(36).slice(2)}` };
    const res = await request.post(new URL('/api/public/submissions', there).toString(), { data: { form: FORM, version: body.version, data: values }, headers });
    expect(res.status(), 'the JSON registration on othercity\'s host').toBe(201);

    const lit = String(values.legal_name).replace(/'/g, "''");
    const countFor = (table: 'business' | 'submission', tenant: string) =>
      queryRows(`select id from ${table} where ${table === 'business' ? 'legal_name' : "data->>'legal_name'"} = '${lit}' and tenant_id = '${tenant}'`).length;
    expect({ business: countFor('business', theirs!), submission: countFor('submission', theirs!) }, 'rows for othercity').toEqual({ business: 1, submission: 1 });
    expect({ business: countFor('business', mine!), submission: countFor('submission', mine!) }, 'rows for this tenant').toEqual({ business: 0, submission: 0 });
  });

  // The key belongs to the first body. A second body under the same key is a different registration pretending to be a retry: it must be
  // refused (409 idempotency_conflict, the API's own refusal) and must write nothing, and the first registration must stay exactly as it was.
  test('the same Idempotency-Key with a DIFFERENT body is refused with 409 and writes no rows', async ({ request, surfaces }) => {
    await surfaces.require([...PUBLIC_WITH_DB, 'api:idempotency-conflict']);   // waits on migration 011 (W2); main answers the second body as a replay
    const form = await liveForm(request, FORM);
    const first = syntheticValues(form.fields);
    const second = syntheticValues(form.fields, `${Date.now().toString(36)}y`);
    expect(second.legal_name, 'the two bodies differ').not.toBe(first.legal_name);
    const headers = { 'Idempotency-Key': `e2e-conflict-${Date.now()}-${Math.random().toString(36).slice(2)}` };
    const created = await request.post('/api/public/submissions', { data: submissionBody(form, first), headers });
    expect(created.status(), 'the first body is created').toBe(201);
    const refused = await request.post('/api/public/submissions', { data: submissionBody(form, second), headers });
    expect(refused.status(), 'the second body under the same key').toBe(409);
    expect((await refused.json()).error?.code, 'the refusal names the conflict').toBe('idempotency_conflict');
    expect(rowsForLegalName(String(second.legal_name)), 'rows for the refused body').toEqual({ businesses: 0, submissions: 0, documents: 0 });
    expect(rowsForLegalName(String(first.legal_name)), 'rows for the first body').toEqual({ businesses: 1, submissions: 1, documents: 0 });
  });

  test('unknown fields are rejected with 400, never silently stripped', async ({ request, surfaces }) => {
    await surfaces.require(PUBLIC);
    const form = await liveForm(request, FORM);
    const res = await request.post('/api/public/submissions', {
      data: submissionBody(form, { ...syntheticValues(form.fields), favourite_colour: 'teal' }),
    });
    expect(res.status()).toBe(400);
    expect(JSON.stringify(await res.json())).toContain('favourite_colour');
  });
});
