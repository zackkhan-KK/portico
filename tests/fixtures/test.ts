import { test as base, expect, type APIRequestContext } from '@playwright/test';
import { assertNoBlockingViolations } from './a11y.ts';
import { loadAccounts, type TestAccounts } from './accounts.ts';
import { probeSurface, SURFACES, type SurfaceId } from './surfaces.ts';
import { signIn } from './sessions.ts';
import { strictSurfaces } from '../lib/paths.ts';
import type { Role } from '../authz/matrix.ts';

type WorkerFixtures = { sessionCache: Map<Role, Promise<APIRequestContext>> };

type Fixtures = {
  /** Run the axe gate now, at an intermediate state the final state may not show. */
  a11y: (label: string) => Promise<void>;
  /** Skip (or, in strict mode, fail) unless every listed surface exists. */
  surfaces: { require: (ids: readonly SurfaceId[]) => Promise<void> };
  accounts: TestAccounts;
  /**
   * API session for a role, signed in through the real auth endpoints. Cached per
   * worker: re-signing staff costs a fresh TOTP window (30 s) per sign-in.
   */
  as: (role: Role) => Promise<APIRequestContext>;
};

/**
 * Base test for every spec that touches the app. The page fixture runs the axe
 * gate on the final page state after each passing test, so no spec can forget it.
 */
export const test = base.extend<Fixtures, WorkerFixtures>({
  page: async ({ page }, use, testInfo) => {
    await use(page);
    if (testInfo.status === 'passed' && /^https?:/.test(page.url())) {
      await assertNoBlockingViolations(page, 'final state');
    }
  },
  a11y: async ({ page }, use) => {
    await use((label) => assertNoBlockingViolations(page, label));
  },
  // The page probes use the WORKER's browser (Playwright's own `browser` fixture: launched once per worker, closed by Playwright, and neither counted against a test's
  // timeout). This fixture used to launch a SECOND Chromium for the probes and close it in its own teardown. That put a cold launch, the probe's first page load and a
  // close inside the 30 s budget of the first test of every worker, and on a loaded machine (a 2 vCPU runner, a shared agent box) it timed out "tearing down the
  // `surfaces` fixture" (a11y-sweep, flaky:1, then skips:check: "A PINNED PASS IS GONE"). Nothing here launches or closes a browser now; each probe closes its own context.
  // MITIGATED, NOT REPRODUCED: the 30 s timeout never fired on the machine where this was measured, even under heavy CPU load; what was measured is that the first test's cost fell about 7x. If it recurs, look elsewhere.
  surfaces: async ({ request, browser, baseURL }, use, testInfo) => {
    await use({
      require: async (ids) => {
        const missing: string[] = [];
        for (const id of ids) {
          const s = SURFACES[id];
          testInfo.annotations.push({ type: 'waits-on', description: `${s.workstream}: ${id} (${s.what})` });
          const r = await probeSurface(id, { request, browser: async () => browser, baseURL: baseURL! });
          if (!r.present) missing.push(`${s.workstream}: ${id} - ${r.detail}`);
        }
        if (missing.length) {
          const msg = `waiting on ${missing.join('; ')}`;
          if (strictSurfaces()) throw new Error(`[strict] ${msg}`);
          testInfo.skip(true, msg);
        }
      },
    });
  },
  accounts: async ({}, use) => {
    const a = loadAccounts();
    if (!a) throw new Error('accounts fixture used without surfaces.require(["env:accounts"])');
    await use(a);
  },
  sessionCache: [
    async ({}, use) => {
      const cache = new Map<Role, Promise<APIRequestContext>>();
      await use(cache);
      await Promise.all([...cache.values()].map(async (c) => (await c.catch(() => null))?.dispose()));
    },
    { scope: 'worker' },
  ],
  as: async ({ baseURL, sessionCache }, use) => {
    await use((role) => {
      if (!sessionCache.has(role)) sessionCache.set(role, signIn(role, baseURL!, loadAccounts()));
      return sessionCache.get(role)!;
    });
  },
});

export { expect };
