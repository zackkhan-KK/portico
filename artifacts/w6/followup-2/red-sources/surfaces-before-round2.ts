import { existsSync, statSync } from 'node:fs';
import type { APIRequestContext, Browser } from '@playwright/test';
import { ROUTES } from '../e2e/routes.ts';
import { ignoreTls } from '../lib/paths.ts';
import { syntheticValues, type FormField } from '../lib/forms.ts';
import { loadAccounts } from './accounts.ts';

/**
 * A surface is a piece of the product a spec depends on. Specs declare their
 * surfaces; each is probed once per worker. Missing => the spec is skipped
 * with the owning workstream named, or FAILS when PORTICO_STRICT_SURFACES=1.
 * A 5xx counts as present: a broken surface must fail, never skip.
 */
export type ProbeResult = { present: boolean; detail: string };
type Ctx = { request: APIRequestContext; browser: () => Promise<Browser>; baseURL: string };
export type Surface = { workstream: string; what: string; probe: (ctx: Ctx) => Promise<ProbeResult> };

export function classifyApiProbe(r: { status?: number; error?: string }): ProbeResult {
  if (r.error !== undefined) return { present: false, detail: `app not reachable (${r.error})` };
  const s = r.status!;
  if (s === 404 || s === 405 || s === 501) return { present: false, detail: `route answers ${s}` };
  return { present: true, detail: `route answers ${s}` };
}

const ZERO = '00000000-0000-4000-8000-000000000000';

const api = (method: string, path: string): Surface['probe'] => async ({ request }) => {
  try {
    const res = await request.fetch(path, { method, data: method === 'GET' ? undefined : {}, failOnStatusCode: false, maxRedirects: 0 });
    return classifyApiProbe({ status: res.status() });
  } catch (e) {
    return classifyApiProbe({ error: (e as Error).message.split('\n')[0]! });
  }
};

/** A page exists if it does not 404 and does not render a "not found" heading (SPA fallback). */
const page = (path: string): Surface['probe'] => async ({ browser, baseURL }) => {
  const ctx = await (await browser()).newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
  const p = await ctx.newPage();
  try {
    const res = await p.goto(path, { waitUntil: 'domcontentloaded' });
    if (!res || res.status() === 404) return { present: false, detail: `page ${path} answers ${res?.status() ?? 'nothing'}` };
    await p.locator('h1').first().waitFor({ timeout: 5_000 }).catch(() => undefined);
    const h1 = (await p.locator('h1').first().textContent().catch(() => null)) ?? '';
    if (!h1 || /not found|404/i.test(h1)) return { present: false, detail: `page ${path} has no content (h1: "${h1}")` };
    return { present: true, detail: `page ${path} renders "${h1.trim()}"` };
  } catch (e) {
    return { present: false, detail: `app not reachable (${(e as Error).message.split('\n')[0]})` };
  } finally {
    await ctx.close();
  }
};

/** The page's HTML carries a file input. The server renders it, so a plain GET is enough (no browser). */
const fileControl = (path: string): Surface['probe'] => async ({ request }) => {
  try {
    const res = await request.fetch(path, { failOnStatusCode: false, maxRedirects: 0 });
    if (res.status() >= 500) return { present: true, detail: `page ${path} answers ${res.status()}` };
    if (res.status() !== 200) return { present: false, detail: `page ${path} answers ${res.status()}` };
    const html = await res.text();
    return /<input\b[^>]*\btype\s*=\s*["']?file\b/i.test(html)
      ? { present: true, detail: `page ${path} has a file input` }
      : { present: false, detail: `page ${path} has no file input` };
  } catch (e) {
    return { present: false, detail: `app not reachable (${(e as Error).message.split('\n')[0]})` };
  }
};

/**
 * A key belongs to its first body: a DIFFERENT body under the same Idempotency-Key is 409 idempotency_conflict (W2, migration 011). Before 011 the
 * second body is answered as a replay (201). The probe makes that observation itself: it registers one synthetic business under a fresh key, then
 * sends a different body under the same key. It leaves that one registration behind (a unique legal name).
 */
export const idempotencyConflictProbe: Surface["probe"] = async ({ request }) => {
  try {
    const formRes = await request.get('/api/public/forms/commercial_registration', { failOnStatusCode: false });
    if (formRes.status() !== 200) return { present: false, detail: `the form answers ${formRes.status()}` };
    const form = (await formRes.json()) as Record<string, any>;
    const fields = ((form.schema ?? form).sections as { fields: FormField[] }[]).flatMap((s) => s.fields);
    const run = `probe${Date.now().toString(36)}`;
    const headers = { 'Idempotency-Key': `probe-conflict-${Date.now()}-${Math.random().toString(36).slice(2)}` };
    const post = (values: Record<string, unknown>) =>
      request.post('/api/public/submissions', { data: { form: 'commercial_registration', version: form.version, data: values }, headers, failOnStatusCode: false });
    const first = await post(syntheticValues(fields, run));
    if (first.status() >= 500) return { present: true, detail: `the probe's first registration answers ${first.status()}` };
    if (first.status() !== 201) return { present: false, detail: `the probe's first registration answers ${first.status()}` };
    const second = await post(syntheticValues(fields, `${run}b`));
    if (second.status() >= 500) return { present: true, detail: `the conflicting body answers ${second.status()}` };
    return second.status() === 409
      ? { present: true, detail: 'a different body under a used key answers 409' }
      : { present: false, detail: `a different body under a used key is answered ${second.status()} (a replay): migration 011 is not in this build` };
  } catch (e) {
    return { present: false, detail: `app not reachable (${(e as Error).message.split('\n')[0]})` };
  }
};

const env = (check: () => Promise<string | null>): Surface['probe'] => async () => {
  const problem = await check();
  return problem ? { present: false, detail: problem } : { present: true, detail: 'configured' };
};

const API = 'API';
const WEB = 'Web';
const PLATFORM = 'Platform/DevOps';

export const SURFACES = {
  'api:public-forms': { workstream: API, what: 'GET /api/public/forms/{key}', probe: api('GET', '/api/public/forms/commercial_registration') },
  'api:public-submissions': { workstream: API, what: 'POST /api/public/submissions', probe: api('POST', '/api/public/submissions') },
  'api:business-auth': { workstream: API, what: 'POST /api/auth/business/login', probe: api('POST', '/api/auth/business/login') },
  'api:business-claim': { workstream: API, what: 'POST /api/auth/business/claim/*', probe: api('POST', '/api/auth/business/claim/verify') },
  'api:business-records': { workstream: API, what: '/api/business/me, records, submissions', probe: api('GET', '/api/business/me') },
  'api:staff-auth': { workstream: API, what: 'POST /api/auth/staff/login + mfa/verify', probe: api('POST', '/api/auth/staff/login') },
  'api:staff-review': { workstream: API, what: '/api/staff/submissions (queue + decision)', probe: api('GET', '/api/staff/submissions') },
  'api:staff-businesses': { workstream: API, what: 'GET /api/staff/businesses/{id}', probe: api('GET', `/api/staff/businesses/${ZERO}`) },
  'api:staff-exports': { workstream: API, what: 'POST /api/staff/exports', probe: api('POST', '/api/staff/exports') },
  'api:staff-claim-invite': { workstream: API, what: 'POST /api/staff/businesses/{id}/claim-invite', probe: api('POST', `/api/staff/businesses/${ZERO}/claim-invite`) },
  'ui:public-form': { workstream: WEB, what: `public form page ${ROUTES.publicForm('{key}')}`, probe: page(ROUTES.publicForm('commercial_registration')) },
  // W2.2: the file control on the public form. W2.1's page has no file input yet, so the specs that choose files skip (and the
  // ledger names this surface) instead of failing on a control that has not been built; strict mode still turns the skip into a failure.
  'ui:attachments': { workstream: WEB, what: `file control on the public form page ${ROUTES.publicForm('commercial_registration')}`, probe: fileControl(ROUTES.publicForm('commercial_registration')) },
  // W2, migration 011: a different body under a used Idempotency-Key is 409. Main (W2.1) answers it as a replay, so the test that asserts the 409 waits on this.
  'api:idempotency-conflict': { workstream: API, what: 'a different body under a used Idempotency-Key is 409 (W2, migration 011)', probe: idempotencyConflictProbe },
  'ui:business-portal': { workstream: WEB, what: `business sign-in + portal ${ROUTES.businessSignIn}`, probe: page(ROUTES.businessSignIn) },
  'ui:business-claim': { workstream: WEB, what: `claim page ${ROUTES.businessClaimBase}`, probe: page(ROUTES.businessClaimBase) },
  'ui:staff-console': { workstream: WEB, what: `staff sign-in + review console ${ROUTES.staffSignIn}`, probe: page(ROUTES.staffSignIn) },
  'ui:staff-exports': { workstream: WEB, what: `staff exports page ${ROUTES.staffExports}`, probe: page(ROUTES.staffExports) },
  'env:accounts': {
    workstream: PLATFORM,
    what: 'provisioned test accounts ($PORTICO_TEST_ACCOUNTS)',
    probe: env(async () => (loadAccounts() ? null : 'PORTICO_TEST_ACCOUNTS not set')),
  },
  // Mail in tests is the app's file outbox (W1.1c, docs/reviews/W3-contract.md), not a mail container.
  'env:outbox': {
    workstream: PLATFORM,
    what: "the app's mail outbox directory ($PORTICO_OUTBOX_PATH, the same directory as Mail:OutboxPath)",
    probe: env(async () => {
      const dir = process.env.PORTICO_OUTBOX_PATH;
      if (!dir) return 'PORTICO_OUTBOX_PATH not set';
      return existsSync(dir) && statSync(dir).isDirectory() ? null : `outbox directory ${dir} does not exist`;
    }),
  },
  'env:database': {
    workstream: PLATFORM,
    what: 'read access to the app database for audit assertions ($DATABASE_URL)',
    probe: env(async () => (process.env.DATABASE_URL ? null : 'DATABASE_URL not set')),
  },
} satisfies Record<string, Surface>;

export type SurfaceId = keyof typeof SURFACES;

const cache = new Map<string, Promise<ProbeResult>>();
export function probeSurface(id: SurfaceId, ctx: Ctx): Promise<ProbeResult> {
  if (!cache.has(id)) cache.set(id, SURFACES[id].probe(ctx));
  return cache.get(id)!;
}
