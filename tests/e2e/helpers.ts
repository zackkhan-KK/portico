import type { APIRequestContext, Page } from '@playwright/test';
import { expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { freshTotp } from '../lib/totp.ts';
import type { FormField } from '../lib/forms.ts';
import { queryRows } from '../lib/db.ts';

/**
 * Shared steps for the demo flows. Selectors are accessible names and labels
 * (what a screen reader user hears), never CSS classes or test ids, so a spec
 * that passes is also evidence the UI is operable by assistive technology.
 * Field labels come from the live form definition, never from this file.
 */

export type LiveForm = { key: string; version: number; title: string; fields: FormField[]; statuses: { key: string; label: string }[] };

/** GET /api/public/forms/{key}. Tolerates the schema at top level or under `schema`. */
export async function liveForm(request: APIRequestContext, key: string): Promise<LiveForm> {
  const res = await request.get(`/api/public/forms/${key}`);
  expect(res.status(), `form ${key}`).toBe(200);
  const body = (await res.json()) as Record<string, any>;
  const schema = body.schema ?? body;
  return {
    key,
    version: body.version,
    title: body.title,
    fields: schema.sections.flatMap((s: { fields: FormField[] }) => s.fields),
    statuses: schema.statuses ?? [],
  };
}

export const statusLabel = (form: LiveForm, key: string) => {
  const s = form.statuses.find((x) => x.key === key);
  if (!s) throw new Error(`form ${form.key} has no status ${key}`);
  return s.label;
};

/** Unique, obviously synthetic values for one run. */
export function syntheticValues(fields: FormField[], run = Date.now().toString(36)): Record<string, string | boolean> {
  const v: Record<string, string | boolean> = {};
  for (const f of fields) {
    switch (f.type) {
      case 'select': v[f.key] = f.options![0]!; break;
      case 'checkbox': v[f.key] = true; break;
      case 'email': v[f.key] = `e2e-${run}@portico-e2e.example`; break;
      case 'phone': v[f.key] = '(949) 555-0142'; break;
      case 'url': v[f.key] = `https://e2e-${run}.example`; break;
      case 'date': v[f.key] = '2025-06-01'; break;
      case 'number': v[f.key] = '3'; break;
      case 'file_multi': break;
      default:
        v[f.key] = f.key === 'legal_name' ? `Zanivo E2E ${run} LLC` : f.key === 'postal_code' ? '92630' : `Synthetic ${f.label} ${run}`;
    }
  }
  return v;
}

export async function fillForm(page: Page, fields: FormField[], values: Record<string, string | boolean>) {
  for (const f of fields) {
    const value = values[f.key];
    if (value === undefined) continue;
    const control = page.getByLabel(f.label, { exact: true });
    if (f.type === 'select') await control.selectOption({ label: String(value) });
    else if (f.type === 'checkbox') await (value ? control.check() : control.uncheck());
    else await control.fill(String(value));
  }
}

/** An attachment that is not what its name and MIME type say: its bytes start with the DOS "MZ" header of an executable. */
export const disguisedExe = (name: string) => ({
  name,
  mimeType: 'application/pdf',
  buffer: Buffer.from('MZ\x90\x00\x03\x00\x00\x00synthetic test bytes, not a program', 'latin1'),
});

/**
 * Rows the database holds for a registration, found by its run-unique legal name: businesses, submissions and
 * documents. Needs $DATABASE_URL (surface env:database). The name goes into the SQL as a literal, so it is escaped.
 */
export function rowsForLegalName(legalName: string): { businesses: number; submissions: number; documents: number } {
  const n = legalName.replace(/'/g, "''");
  return {
    businesses: queryRows(`select id from business where legal_name = '${n}'`).length,
    submissions: queryRows(`select id from submission where data->>'legal_name' = '${n}'`).length,
    documents: queryRows(
      `select d.id from submission_document d join submission s on s.id = d.submission_id where s.data->>'legal_name' = '${n}'`,
    ).length,
  };
}

/**
 * A registration POSTed straight to the page's URL, the way the browser does it, without a browser: GET the page (which sets the
 * antiforgery cookie on this context and issues the token, the form version and an idempotency key), then POST the form as multipart.
 * `token: false` leaves the antiforgery token out. `idempotencyKey` overrides the key the page issued.
 */
export async function postRegistration(
  request: APIRequestContext,
  formKey: string,
  values: Record<string, string | boolean>,
  opts: { token?: boolean; idempotencyKey?: string; path?: string } = {},
): Promise<{ status: number; html: string; reference: string | null }> {
  const path = opts.path ?? ROUTES.publicForm(formKey);
  const page = await request.get(path);
  expect(page.status(), `GET ${path}`).toBe(200);
  const html = await page.text();
  const hidden = (name: string): string => {
    const tag = [...html.matchAll(/<input\b[^>]*>/gi)].map((m) => m[0]).find((t) => new RegExp(`name="${name}"`).test(t));
    const value = tag?.match(/\bvalue="([^"]*)"/)?.[1];
    if (value === undefined) throw new Error(`the page has no hidden input ${name}`);
    return value;
  };
  const multipart: Record<string, string> = { form_version: hidden('form_version'), idempotency_key: opts.idempotencyKey ?? hidden('idempotency_key') };
  if (opts.token !== false) multipart.__RequestVerificationToken = hidden('__RequestVerificationToken');
  for (const [k, v] of Object.entries(values)) {
    if (v === false) continue;
    multipart[`f.${k}`] = v === true ? 'on' : String(v);
  }
  const res = await request.post(path, { multipart, maxRedirects: 0, failOnStatusCode: false });
  const body = await res.text();
  return { status: res.status(), html: body, reference: body.match(/class="reference">([^<]+)</)?.[1] ?? null };
}

/** A minimal, valid PDF (correct magic bytes) for upload tests. */
export const tinyPdf = (name: string, extraBytes = 0) => ({
  name,
  mimeType: 'application/pdf',
  // extraBytes pads after %%EOF (still a PDF to the sniffer), so two attachments can have different sizes.
  buffer: Buffer.concat([
    Buffer.from('%PDF-1.4\n1 0 obj<</Type/Catalog>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n'),
    Buffer.alloc(extraBytes, 0x20),
  ]),
});

export async function signInStaffUI(page: Page, creds: { email: string; password: string; totpSecret: string }) {
  await page.goto(ROUTES.staffSignIn);
  await page.getByLabel(/^email/i).fill(creds.email);
  await page.getByLabel(/^password/i).fill(creds.password);
  await page.getByRole('button', { name: /sign in|log in|continue/i }).click();
  await page.getByLabel(/code/i).fill(await freshTotp(creds.totpSecret));
  await page.getByRole('button', { name: /verify|continue|sign in/i }).click();
  await expect(page).not.toHaveURL(new RegExp(ROUTES.staffSignIn));
}

export async function signInBusinessUI(page: Page, creds: { email: string; password: string }) {
  await page.goto(ROUTES.businessSignIn);
  await page.getByLabel(/^email/i).fill(creds.email);
  await page.getByLabel(/^password/i).fill(creds.password);
  await page.getByRole('button', { name: /sign in|log in/i }).click();
}

/** Body for POST /api/public/submissions. Shape ASSUMED until the contract has request schemas. */
export const submissionBody = (form: LiveForm, data: Record<string, unknown>) => ({ form: form.key, version: form.version, data });
