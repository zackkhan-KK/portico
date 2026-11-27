import { test, expect } from '../fixtures/test.ts';

/**
 * The export page's script (src/Portico.Api/Web/Assets/staff-exports.js), in a real browser, against a stubbed API.
 *
 * The page itself is a 404 on an app that does not serve POST /api/staff/exports yet (W5.1), so it cannot be driven end to end here; its markup
 * is pinned by StaffBusinessExportPagesTests, and this spec feeds the SAME script the same element ids from a harness page served from the app's
 * own origin (the pattern shell.spec.ts uses), with the three export endpoints answered by page.route. Time is the browser's fake clock, so no
 * test waits for a real poll interval.
 *
 *   W3.2 round 1: 13 the form and the list are hidden until script runs; 14 a busy button is aria-disabled and its click is blocked;
 *   16 a refused download is said in words on the page (never the API's raw JSON); 17 polling stops on 403, 404 and 410 and pauses while the
 *   tab is hidden; 18 a 429 wait is said in minutes.
 */
const HARNESS = '/__exports-script-harness';
const markup = (admin: boolean) => `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>Data export harness</title></head><body>
<main id="main">
<div id="exports-page" data-admin="${admin ? '1' : '0'}" data-site="Harness">
  <h1>Data export</h1>
  <p id="export-status" class="notice" role="status" aria-atomic="true"></p>
  <div id="export-alert"></div>
  <form id="export-form" class="card stack" hidden novalidate>
    <button type="submit" class="button">Request export</button>
  </form>
  <section id="exports-section" aria-labelledby="exports-heading" hidden>
    <h2 id="exports-heading">Exports</h2>
    <div id="exports" aria-busy="true"><p class="state state--loading">Loading exports…</p></div>
  </section>
</div>
</main>
<script src="/assets/staff-exports.js"></script>
</body></html>`;

const future = () => new Date(Date.now() + 3600_000).toISOString();
const json = (route: import('@playwright/test').Route, status: number, body: unknown, headers: Record<string, string> = {}) =>
  route.fulfill({ status, contentType: 'application/json', headers, body: JSON.stringify(body) });

test.describe('export page script', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:staff-console']));

  async function open(page: import('@playwright/test').Page, admin = true) {
    await page.route(`**${HARNESS}`, (route) => route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: markup(admin) }));
    await page.goto(HARNESS);
  }

  test('the form and the list are hidden until the script runs, then shown', async ({ page }) => {
    await page.route('**/api/staff/exports', (route) => json(route, 200, { items: [] }));
    await page.route(`**${HARNESS}`, (route) => route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: markup(true).replace('<script src="/assets/staff-exports.js"></script>', '') }));
    await page.goto(HARNESS);
    await expect(page.locator('#export-form')).toBeHidden();                       // no script yet: nothing dead, no "Loading" line
    await expect(page.locator('#exports-section')).toBeHidden();

    await page.addScriptTag({ url: '/assets/staff-exports.js' });

    await expect(page.locator('#export-form')).toBeVisible();
    await expect(page.locator('#exports-section')).toBeVisible();
    await expect(page.getByText('No export has been requested yet')).toBeVisible();
  });

  test('a download the API refuses is said in words on this page and the reader stays on it', async ({ page }) => {
    await page.route('**/api/staff/exports', (route) => json(route, 200, { items: [{ id: 'e1', status: 'complete', row_count: 3, expires_at: future(), created_at: new Date().toISOString() }] }));
    await page.route('**/api/staff/exports/e1/download', (route) => json(route, 410, { error: { code: 'export_expired', message: 'raw' } }));
    await open(page);

    await page.getByRole('link', { name: 'Download CSV' }).click();

    await expect(page.getByRole('alert')).toContainText('This export has expired. Request a new one.');
    await expect(page.getByRole('alert')).not.toContainText('export_expired');           // never the API's own words or its JSON
    expect(new URL(page.url()).pathname).toBe(HARNESS);                                // no navigation to a page of raw JSON
  });

  test('a download the API allows is saved as a file', async ({ page }) => {
    await page.route('**/api/staff/exports', (route) => json(route, 200, { items: [{ id: 'e2', status: 'complete', row_count: 3, expires_at: future(), created_at: new Date().toISOString() }] }));
    await page.route('**/api/staff/exports/e2/download', (route) =>
      route.fulfill({ status: 200, contentType: 'text/csv', headers: { 'Content-Disposition': 'attachment; filename="businesses-2026.csv"' }, body: 'id,name\n1,Acme\n' }));
    await open(page);

    const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('link', { name: 'Download CSV' }).click()]);

    expect(download.suggestedFilename()).toBe('businesses-2026.csv');
  });

  for (const status of [403, 404, 410]) {
    test(`polling an export stops for good on a ${status}`, async ({ page }) => {
      await page.clock.install();
      let polls = 0;
      await page.route('**/api/staff/exports', (route) => json(route, 200, { items: [{ id: 'p1', status: 'running', created_at: new Date().toISOString() }] }));
      await page.route('**/api/staff/exports/p1', (route) => { polls += 1; return json(route, status, { error: { code: 'gone' } }); });
      await open(page);

      await page.clock.fastForward(5_500);
      await expect.poll(() => polls).toBe(1);
      await page.clock.fastForward(120_000);                                          // a long time: nothing asks again
      await page.waitForTimeout(200);

      expect(polls).toBe(1);
      await expect(page.locator('#export-status')).toContainText('can no longer be followed');
    });
  }

  test('polling waits while the tab is hidden and runs when it is visible again', async ({ page }) => {
    await page.clock.install();
    let polls = 0;
    await page.route('**/api/staff/exports', (route) => json(route, 200, { items: [{ id: 'h1', status: 'running', created_at: new Date().toISOString() }] }));
    await page.route('**/api/staff/exports/h1', (route) => { polls += 1; return json(route, 200, { id: 'h1', status: 'running' }, { 'Retry-After': '5' }); });
    await page.addInitScript(() => {
      let hidden = true;
      Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden });
      (window as unknown as { __show: () => void }).__show = () => { hidden = false; document.dispatchEvent(new Event('visibilitychange')); };
    });
    await open(page);

    await page.clock.fastForward(30_000);
    await page.waitForTimeout(200);
    expect(polls).toBe(0);                                                            // hidden: the poll that came due waited

    await page.evaluate(() => (window as unknown as { __show: () => void }).__show());
    await expect.poll(() => polls).toBe(1);                                           // visible: it ran at once
  });

  test('a busy request button is aria-disabled, keeps focus, and a second click sends nothing', async ({ page }) => {
    let posts = 0;
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    await page.route('**/api/staff/exports', async (route) => {
      if (route.request().method() === 'POST') { posts += 1; await gate; return json(route, 202, { id: 'n1', status: 'queued', already_open: false }, { Location: '/api/staff/exports/n1', 'Retry-After': '5' }); }
      return json(route, 200, { items: [] });
    });
    await page.route('**/api/staff/exports/n1', (route) => json(route, 200, { id: 'n1', status: 'queued' }));
    await open(page);

    const button = page.getByRole('button', { name: 'Request export' });
    await button.focus();
    await button.click();
    await expect(button).toHaveAttribute('aria-disabled', 'true');
    await expect(button).not.toHaveAttribute('disabled', /.*/);
    await expect(button).toBeFocused();                                              // a disabled button would have dropped focus
    await button.click({ force: true });                                             // Playwright treats aria-disabled as disabled and would wait: force the click a person could make
    release();

    await expect(button).not.toHaveAttribute('aria-disabled', 'true');
    expect(posts).toBe(1);
  });

  test('a 429 says how long to wait, in minutes', async ({ page }) => {
    await page.route('**/api/staff/exports', (route) =>
      route.request().method() === 'POST' ? json(route, 429, { error: { code: 'retry_later' } }, { 'Retry-After': '130' }) : json(route, 200, { items: [] }));
    await open(page);

    await page.getByRole('button', { name: 'Request export' }).click();

    await expect(page.getByRole('alert')).toContainText('try again in about 3 minutes');
  });
});
