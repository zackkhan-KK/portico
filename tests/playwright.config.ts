import { defineConfig, devices } from '@playwright/test';
import { ignoreTls } from './lib/paths.ts';

/**
 * Projects
 *   harness  Tests of the harness itself: contrast math and Portico colours, TOTP,
 *            the axe gate, seed generator, matrix completeness. Run today; no app needed.
 *   db       Loads migrations + synthetic seed into an in-process Postgres (PGlite).
 *   authz    Role x endpoint matrix against the running API. Skips per endpoint
 *            until that endpoint exists.
 *   e2e      The six demo flows. Skip per surface until it exists. Every test is
 *            gated by axe: a serious or critical violation fails the run.
 *
 * Environment
 *   PORTICO_BASE_URL          app origin for the lakeforest tenant (default http://localhost:8080)
 *   PORTICO_WEB_SERVER_CMD    if set, Playwright starts the app with this command
 *   PORTICO_IGNORE_HTTPS_ERRORS=1 accept the self-signed certificate of a locally served app
 *   PORTICO_STRICT_SURFACES=1 a missing surface FAILS instead of skipping (release gate)
 *   PORTICO_TEST_ACCOUNTS     path to the test-accounts JSON (see fixtures/accounts.ts)
 */
const baseURL = process.env.PORTICO_BASE_URL ?? 'http://localhost:8080';
const webServerCmd = process.env.PORTICO_WEB_SERVER_CMD;

export default defineConfig({
  // One worker: specs share fixture accounts, and a TOTP code may only be used once per window.
  workers: 1,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI
    ? [['list'], ['html', { open: 'never' }], ['github'], ['json', { outputFile: 'test-results/results.json' }]]
    : [['list'], ['html', { open: 'never' }]],
  // PORTICO_IGNORE_HTTPS_ERRORS=1: the app under test is served with a self-signed certificate (the __Host- cookies and the
  // antiforgery cookie need HTTPS, so plain HTTP is not an option). Never set against a real deployment.
  use: { baseURL, ignoreHTTPSErrors: ignoreTls(), trace: 'retain-on-failure', screenshot: 'only-on-failure' },
  projects: [
    { name: 'harness', testDir: './harness', use: { ...devices['Desktop Chrome'] } },
    { name: 'db', testDir: './db', timeout: 120_000 },
    { name: 'authz', testDir: './authz' },
    { name: 'e2e', testDir: './e2e', use: { ...devices['Desktop Chrome'] } },
  ],
  webServer: webServerCmd
    ? { command: webServerCmd, url: baseURL, reuseExistingServer: !process.env.CI, timeout: 180_000 }
    : undefined,
});
