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
/**
 * FAIL LOUDLY, never skip silently (followup-1 round 2, blocker 2). A probe that says "absent" makes the test SKIP, so "absent" must mean exactly one thing: the
 * surface is not there. That is: the app cannot be reached, the form route is 404, 405 or 501, or a different body under a used key was answered as a replay
 * (200 or 201). EVERYTHING else is "present", so the test runs and fails with the real status: a first registration that is not 201 (400, 429, 5xx, ...), a conflicting
 * body that is not 409 and not a replay, a form that is not 200, a body that is not JSON, a schema of a shape this probe does not know (a TypeError is not an absence).
 */
const NETWORK_ERROR = /ECONNREFUSED|ECONNRESET|ENOTFOUND|EAI_AGAIN|EHOSTUNREACH|ETIMEDOUT|socket hang up|net::ERR|Timeout \d+ms exceeded/i;

export const idempotencyConflictProbe: Surface['probe'] = async ({ request }) => {
  const reach = async <T>(what: string, call: () => Promise<T>): Promise<{ ok: true; value: T } | { ok: false; result: ProbeResult }> => {
    try { return { ok: true, value: await call() }; }
    catch (e) {
      const msg = (e as Error).message.split('\n')[0]!;
      if (NETWORK_ERROR.test(msg)) return { ok: false, result: { present: false, detail: `app not reachable (${what}: ${msg})` } };
      return { ok: false, result: { present: true, detail: `${what} failed in a way that is not an absence: ${msg}` } };
    }
  };

  const formRes = await reach('GET the form', () => request.get('/api/public/forms/commercial_registration', { failOnStatusCode: false }));
  if (!formRes.ok) return formRes.result;
  const fs = formRes.value.status();
  if (fs === 404 || fs === 405 || fs === 501) return { present: false, detail: `the form route answers ${fs}` };
  if (fs !== 200) return { present: true, detail: `the form answers ${fs}` };

  let form: Record<string, any>, fields: FormField[];
  try {
    form = (await formRes.value.json()) as Record<string, any>;
    fields = ((form.schema ?? form).sections as { fields: FormField[] }[]).flatMap((s) => s.fields);
    if (!Array.isArray(fields)) throw new TypeError('sections did not give a list of fields');
  } catch (e) {
    return { present: true, detail: `the form's schema has a shape this probe does not know (${(e as Error).message.split('\n')[0]})` };
  }

  const run = `probe${Date.now().toString(36)}`;
  const headers = { 'Idempotency-Key': `probe-conflict-${Date.now()}-${Math.random().toString(36).slice(2)}` };
  const post = (values: Record<string, unknown>) =>
    request.post('/api/public/submissions', { data: { form: 'commercial_registration', version: form.version, data: values }, headers, failOnStatusCode: false });

  const first = await reach('the probe\'s first registration', () => post(syntheticValues(fields, run)));
  if (!first.ok) return first.result;
  if (first.value.status() !== 201) return { present: true, detail: `the probe's first registration answers ${first.value.status()}, not 201` };

  const second = await reach('the conflicting body', () => post(syntheticValues(fields, `${run}b`)));
  if (!second.ok) return second.result;
  const ss = second.value.status();
  if (ss === 409) return { present: true, detail: 'a different body under a used key answers 409' };
  if (ss === 200 || ss === 201) return { present: false, detail: `a different body under a used key is answered ${ss} (a replay): migration 011 is not in this build` };
  return { present: true, detail: `a different body under a used key answers ${ss}` };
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
