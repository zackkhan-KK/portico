import type { APIRequestContext } from '@playwright/test';
import { test, expect } from '../fixtures/test.ts';
import { loadOperations } from '../lib/openapi.ts';
import { classifyApiProbe } from '../fixtures/surfaces.ts';
import { loadAccounts } from '../fixtures/accounts.ts';
import { ignoreTls, strictSurfaces } from '../lib/paths.ts';
import { MATRIX, ROLES, type MatrixRow, type Role } from './matrix.ts';

/**
 * Live role x endpoint matrix. Every operation in api/openapi.yaml, every role.
 * An operation's row runs the moment its route exists (anything but 404/405/501
 * for an anonymous call); until then it is skipped with the reason.
 *
 * Not serial-mode on purpose: one failing cell must not hide the others.
 * Ordering within the file is still sequential (workers: 1 in the config).
 */

/** placeholderOk: with no accounts file an ANONYMOUS call has no fixture ids, and needs none: it is refused (401) before any lookup. */
function resolvePath(path: string, row: MatrixRow, placeholderOk = false): string {
  const records = loadAccounts()?.records;
  return path.replace(/\{(\w+)\}/g, (_, name: string) => {
    const ref = row.params?.[name];
    if (!ref) throw new Error(`matrix row has no value for {${name}} in ${path}`);
    if (typeof ref === 'object') return encodeURIComponent(ref.literal);
    if (!records) {
      if (placeholderOk) return '00000000-0000-4000-8000-000000000000';
      throw new Error(`{${name}} needs fixture record "${ref}" from PORTICO_TEST_ACCOUNTS`);
    }
    return records[ref];
  });
}

const send = (ctx: APIRequestContext, method: string, url: string, row: MatrixRow) =>
  ctx.fetch(url, { method, data: row.multipart ? undefined : row.body, multipart: row.multipart, failOnStatusCode: false, maxRedirects: 0 });

/** Whether the business sign-in route exists, asked once per worker with a request that cannot sign anyone in. */
let businessLoginProbe: Promise<boolean> | undefined;
function businessLoginExists(playwright: { request: { newContext(o: object): Promise<APIRequestContext> } }, baseURL: string): Promise<boolean> {
  return (businessLoginProbe ??= (async () => {
    const anon = await playwright.request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
    try {
      const status = (await anon.post('/api/auth/business/login', { data: { email: 'probe@authz.example', password: 'wrong' }, failOnStatusCode: false })).status();
      return classifyApiProbe({ status }).present;
    } catch {
      return false;
    } finally {
      await anon.dispose();
    }
  })());
}

for (const op of loadOperations()) {
  test.describe(op.key, () => {
    const row = MATRIX[op.key];
    test.skip(!row, `no matrix row for ${op.key} (harness/authz-matrix.spec.ts will fail)`);

    let probe: { present: boolean; detail: string } | undefined;
    test.beforeAll(async ({ playwright, baseURL }) => {
      const anon = await playwright.request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
      try {
        const literalOnly = Object.values(row!.params ?? {}).every((p) => typeof p === 'object');
        const url = literalOnly ? resolvePath(op.path, row!) : op.path.replace(/\{\w+\}/g, '00000000-0000-4000-8000-000000000000');
        probe = classifyApiProbe({ status: (await send(anon, op.method, url, row!)).status() });
      } catch (e) {
        probe = classifyApiProbe({ error: (e as Error).message.split('\n')[0]! });
      } finally {
        await anon.dispose();
      }
    });

    for (const role of ROLES) {
      const expected = row?.expect[role as Role];
      test(`${role} -> ${expected === 'allow' ? 'allowed' : expected}`, async ({ as, sessionCache, playwright, baseURL }) => {
        // A logout row ends the cached session for that role (server-side sessions: a logout revokes it), so the row after it would
        // borrow a dead one. The session is dropped and signed in again HERE, where a wait for the next TOTP window is paid for.
        const logsOut = op.path.endsWith('/logout');
        if (logsOut) test.setTimeout(90_000);
        test.info().annotations.push({ type: 'waits-on', description: `API: ${op.key}` });
        if (row!.unproven?.includes(role as Role)) test.info().annotations.push({ type: 'unproven', description: 'needs PORTICO_TEST_ACCOUNTS: nothing provisions the test accounts yet' });
        const gate = (msg: string) => {
          if (strictSurfaces()) throw new Error(`[strict] ${msg}`);
          test.skip(true, msg);
        };
        if (!probe!.present) gate(`waiting on API: ${op.key} - ${probe!.detail}`);
        if (role !== 'anonymous' && !loadAccounts()) gate('waiting on Platform/DevOps: env:accounts - PORTICO_TEST_ACCOUNTS not set');
        // A business actor signs in through POST /api/auth/business/login. With accounts provisioned but that route not built yet, the
        // row cannot be proven either way: it waits on that route (named, so the ledger can say what it waits on), it does not fail.
        if ((role === 'business_owner' || role === 'business_other') && !(await businessLoginExists(playwright, baseURL!)))
          gate('waiting on API: POST /api/auth/business/login - route answers 404');

        const ctx = await as(role);
        const res = await send(ctx, op.method, resolvePath(op.path, row!, role === 'anonymous'), row!);
        const status = res.status();
        const body = await res.text();
        if (logsOut && role !== 'anonymous') {
          const dead = sessionCache.get(role);
          sessionCache.delete(role);
          await (await dead)?.dispose().catch(() => undefined);
          await as(role);
        }

        // A 404 with no error envelope is "no such route", not an answer from the app (an authorised "not found" always carries
        // { error: { code } }). The anonymous probe above cannot see it for /api/staff and /api/business: the session middleware
        // answers 401 there before routing, so an unbuilt staff route looks present. Signed in, the truth shows: the row waits on the route.
        if (status === 404 && expected !== 404 && !/"error"\s*:/.test(body))
          gate(`waiting on API: ${op.key} - route answers 404 with no handler for ${role}`);

        if (expected === 'allow') {
          expect([401, 403, 404], `${role} should pass authorisation on ${op.key}`).not.toContain(status);
          expect(status, `${role} on ${op.key} must not error`).toBeLessThan(500);
        } else {
          expect(status, `${role} on ${op.key}${row!.why ? ` (${row!.why})` : ''}`).toBe(expected);
        }

        // Contract: stable error envelope, machine-readable code, no internals leaked.
        if (status >= 400 && status !== 429 && !row!.html) {
          const json = JSON.parse(body) as { error?: { code?: unknown; message?: unknown } };
          expect(typeof json.error?.code, `error envelope on ${status}`).toBe('string');
          expect(json.error!.code as string).toMatch(/^[a-z0-9_.]+$/);
        }
        expect(body).not.toMatch(/\bat [\w.<>]+\(|Exception:|Npgsql|SQLSTATE|stack/i);
      });
    }

    // Extra probes on the same route, anonymous (they need no accounts): e.g. a complete valid body that still lacks the token.
    for (const extra of row?.also ?? []) {
      test(`anonymous, ${extra.label} -> ${extra.expect}`, async ({ playwright, baseURL }) => {
        test.info().annotations.push({ type: 'waits-on', description: `API: ${op.key}` });
        if (!probe!.present) {
          if (strictSurfaces()) throw new Error(`[strict] waiting on API: ${op.key} - ${probe!.detail}`);
          test.skip(true, `waiting on API: ${op.key} - ${probe!.detail}`);
        }
        const anon = await playwright.request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
        try {
          const res = await send(anon, op.method, resolvePath(op.path, row!), { ...row!, multipart: extra.multipart });
          expect(res.status(), `${extra.label} on ${op.key}`).toBe(extra.expect);
          expect(await res.text()).not.toMatch(/\bat [\w.<>]+\(|Exception:|Npgsql|SQLSTATE|stack/i);
        } finally {
          await anon.dispose();
        }
      });
    }
  });
}
