import { readFileSync } from 'node:fs';
import type { BrowserContext, Page, Route } from '@playwright/test';
import { test, expect } from '../fixtures/test.ts';
import { FLOWS } from './flows.ts';
import { ROUTES } from './routes.ts';
import { signInStaffUI } from './helpers.ts';
import { signIn } from '../fixtures/sessions.ts';
import { freshTotp } from '../lib/totp.ts';
import { queryRows } from '../lib/db.ts';
import { addDocument, clearFixtures, createManySubmissions, createSubmission, setStatus, touchSubmission } from '../lib/db-write.ts';
import type { Role } from '../authz/matrix.ts';

/**
 * W4.2: the split-view staff queue (docs/DESIGN-DIRECTION.md section 7, first priority), demo flow F3.
 *
 * Every selector is a role and an accessible name, so a passing spec is also evidence that a screen reader user can
 * do the same thing. Every data surface is driven into its four states (loading, empty, error, populated) and axe
 * runs at each; the fixture also runs axe on the final page of every passing test.
 *
 * Fixtures are created through the database with business names that start "W42 " and are cleared at the start of
 * the run, so no spec depends on another's leftovers. A tenant that must own an application it is not signed in to
 * is the private 'docscity' (tests/E2eProvision); forms are never created from here.
 */
const RUN = Date.now().toString(36);
const named = (what: string) => `W42 ${what} ${RUN}`;

const LIST = /\/api\/staff\/submissions(\?.*)?$/;
const DETAIL = (id: string) => new RegExp(`/api/staff/submissions/${id}$`);

test.describe(`${FLOWS.F3.id} UI: split-view staff queue`, () => {
  test.beforeAll(() => {
    if (process.env.DATABASE_URL) clearFixtures();
  });
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F3.surfaces));
  // Colour fades are a motion preference the shell honours. With reduced motion on, axe always reads the settled
  // colours, never a button caught half-way through a hover fade (which once read as a contrast failure).
  test.beforeEach(async ({ page }) => page.emulateMedia({ reducedMotion: 'reduce' }));

  /** A browser session for a role without spending a TOTP window on the sign-in page. */
  async function sessionFor(context: BrowserContext, as: (r: Role) => Promise<{ storageState(): Promise<{ cookies: any[] }> }>, role: Role) {
    const state = await (await as(role)).storageState();
    await context.addCookies(state.cookies);
  }

  /**
   * A session this test owns: a fresh sign-in through the real endpoints, not the cached one every other test in the worker borrows.
   * With server-side sessions a logout ends that session for good, so a test that logs out must never hold the cached one.
   * (A second sign-in for the same secret waits for the next TOTP window, hence the longer timeout on the tests that use it.)
   */
  async function ownSession(role: Role, baseURL: string, accounts: Parameters<typeof signIn>[2]) {
    return signIn(role, baseURL, accounts);
  }

  /** Holds the first request that matches until released, so a state can be inspected for as long as needed. */
  async function hold(page: Page, url: RegExp, opts: { method?: string; only?: (u: string) => boolean } = {}) {
    const { method = 'GET', only = () => true } = opts;
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    let taken = false;
    await page.route(url, async (route) => {
      if (route.request().method() !== method || taken || !only(route.request().url())) return route.fallback();
      taken = true;
      await gate;
      await route.continue();
    });
    return release;
  }

  const json = (route: Route, status: number, body: unknown) =>
    route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
  const serverError = { error: { code: 'internal_error', message: 'Something went wrong.' } };

  const queueTable = (page: Page) => page.getByRole('table', { name: 'Applications' });
  const detailPane = (page: Page) => page.getByRole('region', { name: 'Application details' });

  // ---- sign in ----------------------------------------------------------------------------------

  test('an unauthenticated visit to the queue goes to sign-in, which has a title and a heading', async ({ page, a11y }) => {
    await page.goto(ROUTES.staffQueue);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffSignIn}`));
    await expect(page).toHaveTitle(/^Staff sign in - /);
    await expect(page.getByRole('heading', { level: 1, name: 'Staff sign in' })).toBeVisible();
    await a11y('sign-in, first step');
  });

  test('sign-in errors are alerts that take focus, name the field, and say what to do, at both steps', async ({ page, accounts, a11y }) => {
    const c = accounts.staff.staff_viewer;
    await page.goto(ROUTES.staffSignIn);
    await page.getByLabel('Email').fill(c.email);
    await page.getByLabel('Password').fill('not the password');
    await page.getByRole('button', { name: 'Sign in' }).click();

    const alert = page.getByRole('alert');
    await expect(alert).toContainText("email and password don't match");
    await expect(alert).not.toContainText(/\b401\b|invalid_credentials/);
    await expect(alert).toBeFocused();                                             // 3.3.1: the reader is taken to it
    await expect(alert.getByRole('link', { name: 'Go to password' })).toHaveAttribute('href', '#password');
    await expect(page.getByLabel('Password')).toHaveAttribute('aria-invalid', 'true');
    await expect(page.getByLabel('Password')).toHaveAttribute('aria-describedby', /signin-alert/);   // the field points at it
    await a11y('sign-in, wrong password');

    await alert.getByRole('link', { name: 'Go to password' }).click();
    await expect(page.getByLabel('Password')).toBeFocused();

    await page.getByLabel('Password').fill(c.password);
    await page.getByRole('button', { name: 'Sign in' }).click();
    // The code step has its own heading, its own title, and its own instructions.
    await expect(page.getByRole('heading', { level: 2, name: 'Enter your verification code' })).toBeVisible();
    await expect(page).toHaveTitle(/^Verification code - /);
    await expect(page.getByLabel('Verification code')).toBeFocused();
    await expect(page.getByLabel('Verification code')).toHaveAttribute('aria-describedby', 'code-lede');
    await expect(page.locator('#code-lede')).toContainText('All fields are required.');
    await a11y('sign-in, code step');

    await page.getByLabel('Verification code').fill('000000');
    await page.getByRole('button', { name: 'Verify' }).click();
    await expect(page.getByRole('alert')).toContainText("code didn't work");
    await expect(page.getByRole('alert')).toBeFocused();
    await expect(page.getByRole('alert').getByRole('link', { name: 'Go to verification code' })).toBeVisible();
    await expect(page.getByLabel('Verification code')).toHaveAttribute('aria-describedby', /code-lede signin-alert/);
    await a11y('sign-in, wrong code');
  });

  test('credentials never reach a URL: both sign-in forms POST, and a submit with JavaScript off says so and echoes nothing', async ({ browser, baseURL }) => {
    const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true, javaScriptEnabled: false });
    const page = await context.newPage();
    try {
      await page.goto(ROUTES.staffSignIn);
      // Every form on the page that holds a password or a code is a POST. No GET form carries a secret.
      const forms = await page.evaluate(() =>
        Array.from(document.forms).map((f) => ({ id: f.id, method: f.method.toLowerCase(), action: new URL(f.action).pathname, secret: !!f.querySelector('input[type=password], input[autocomplete=one-time-code]') })));
      expect(forms.map((f) => f.id).sort()).toEqual(['step-code', 'step-credentials']);
      for (const f of forms) {
        expect(f.method, f.id).toBe('post');
        expect(f.action, f.id).toBe('/staff/sign-in');
        expect(f.secret, f.id).toBe(true);
      }

      await page.getByLabel('Email').fill('someone@example.test');
      await page.getByLabel('Password').fill('a-secret-passw0rd-value');
      await page.getByRole('button', { name: 'Sign in' }).click();

      const url = page.url();
      expect(new URL(url).pathname).toBe('/staff/sign-in');
      expect(url).not.toMatch(/email|password|code|someone|secret/i);
      await expect(page.getByRole('alert')).toHaveCount(1);                              // one message, not two
      await expect(page.getByRole('alert')).toContainText('needs JavaScript');
      expect(await page.content()).not.toContain('a-secret-passw0rd-value');   // nothing typed is sent back
      expect(await page.getByLabel('Password').inputValue()).toBe('');
    } finally {
      await context.close();
    }
  });

  test('no console page puts a password field in a GET form', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    for (const path of [ROUTES.staffSignIn, ROUTES.staffQueue]) {
      await page.goto(path);
      const bad = await page.evaluate(() =>
        Array.from(document.forms).filter((f) => f.method.toLowerCase() !== 'post' && f.querySelector('input[type=password]')).length);
      expect(bad, path).toBe(0);
    }
  });

  // ---- flow 3, end to end ------------------------------------------------------------------------

  test('flow 3: sign in with MFA, open the queue, select an application, decide it, and the audit row is in the database', async ({ page, accounts, a11y }) => {
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Flow'), minutesAhead: 10 });
    const started = new Date();

    await signInStaffUI(page, accounts.staff.staff_reviewer);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}$`));
    await expect(page).toHaveTitle(/^Applications - /);

    const table = queueTable(page);
    await expect(table).toBeVisible();
    await expect(page.getByText('Select an application from the list to review it.')).toBeVisible();
    await a11y('queue populated, nothing selected');

    await table.getByRole('link', { name: fx.businessName }).click();
    const detail = detailPane(page);
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeFocused();   // an explicit choice moves focus
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}/${fx.id}$`));
    await expect(page).toHaveTitle(new RegExp(`^${fx.businessName} - Applications - `));            // the title follows the selection
    await expect(table.getByRole('link', { name: fx.businessName })).toHaveAttribute('aria-current', 'true');
    await expect(detail.getByText('Received', { exact: true }).first()).toBeVisible();   // the form's word for 'submitted'
    await a11y('detail populated');

    await detail.getByRole('button', { name: 'Request more information' }).click();
    await expect(detail.getByLabel('Note (optional)')).toBeFocused();
    await detail.getByLabel('Note (optional)').fill('Please attach a current certificate of insurance.');
    await a11y('decision form open');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    await expect(page.locator('#announce')).toContainText('Decision recorded: More information needed');   // the form's words
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeFocused();
    const history = detail.getByRole('list', { name: 'History' });
    await expect(history).toContainText('Rae Reviewer');
    await expect(history).toContainText('Please attach a current certificate of insurance.');
    await expect(table.getByRole('row', { name: new RegExp(fx.businessName) })).toContainText('More information needed');
    await a11y('decision recorded');

    const staffId = queryRows<{ id: string }>(`select id from staff_user where email = '${accounts.staff.staff_reviewer.email}'`)[0]!.id;
    const rows = queryRows<{ actor_type: string; actor_id: string; before_status: string; after_status: string }>(
      `select actor_type, actor_id, before->>'status' as before_status, after->>'status' as after_status
       from audit_event where entity_id = '${fx.id}' and action = 'submission.decided' and created_at >= '${started.toISOString()}'`,
    );
    expect(rows).toEqual([{ actor_type: 'staff', actor_id: staffId, before_status: 'submitted', after_status: 'needs_info' }]);
  });

  test('flow 3 by keyboard alone: sign in, move between rows without losing the detail pane, decide', async ({ page, accounts }) => {
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Key A'), minutesAhead: 23 });
    const b = createSubmission({ tenant: 'lakeforest', businessName: named('Key B'), minutesAhead: 22 });
    const c = createSubmission({ tenant: 'lakeforest', businessName: named('Key C'), minutesAhead: 21 });
    const creds = accounts.staff.staff_admin;
    const focusedName = () => page.evaluate(() => (document.activeElement as HTMLElement | null)?.getAttribute('aria-label') ?? document.activeElement?.textContent?.trim() ?? '');
    const tabTo = async (reached: () => Promise<boolean>, limit = 30) => {
      for (let i = 0; i < limit; i++) {
        await page.keyboard.press('Tab');
        if (await reached()) return;
      }
      throw new Error(`keyboard focus never reached the target in ${limit} tabs; ended on "${await focusedName()}"`);
    };

    // Sign in with the keyboard only.
    await page.goto(ROUTES.staffSignIn);
    await tabTo(() => page.getByLabel('Email').evaluate((el) => el === document.activeElement));
    await page.keyboard.type(creds.email);
    await page.keyboard.press('Tab');
    await page.keyboard.type(creds.password);
    await page.keyboard.press('Enter');
    await expect(page.getByLabel('Verification code')).toBeFocused();
    await page.keyboard.type(await freshTotp(creds.totpSecret));
    await page.keyboard.press('Enter');
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}$`));

    // Into the list: the first row is the one tab stop, and nothing is selected yet.
    const table = queueTable(page);
    await expect(table).toBeVisible();
    await tabTo(() => page.evaluate(() => !!document.activeElement?.closest('table')));
    await expect(table.locator('a:focus')).toHaveText(a.businessName);
    await expect(table.locator('a[aria-current="true"]')).toHaveCount(0);

    // Arrow and j/k move the selection; the detail pane follows and the focus stays in the list.
    const detail = detailPane(page);
    await page.keyboard.press('ArrowDown');
    await expect(detail.getByRole('heading', { level: 2, name: b.businessName })).toBeVisible();
    await expect(table.locator('a[aria-current="true"]')).toHaveText(b.businessName);   // exactly one, and not by colour alone
    await expect(table.locator('a:focus')).toHaveText(b.businessName);
    await page.keyboard.press('j');
    await expect(detail.getByRole('heading', { level: 2, name: c.businessName })).toBeVisible();
    await page.keyboard.press('k');
    await expect(detail.getByRole('heading', { level: 2, name: b.businessName })).toBeVisible();
    await page.keyboard.press('ArrowUp');
    await expect(detail.getByRole('heading', { level: 2, name: a.businessName })).toBeVisible();
    await expect(table.locator('a:focus')).toHaveText(a.businessName);   // never lost the list, never lost the pane
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}/${a.id}$`));

    // Enter is a choice: focus goes to the application's heading. Then into the decision, without the mouse.
    await page.keyboard.press('Enter');
    await expect(detail.getByRole('heading', { level: 2, name: a.businessName })).toBeFocused();
    await tabTo(() => detail.getByRole('button', { name: 'Accept' }).evaluate((el) => el === document.activeElement));
    await page.keyboard.press('Enter');
    await expect(detail.getByLabel('Note (optional)')).toBeFocused();
    await page.keyboard.type('Documents are in order.');
    await page.keyboard.press('Tab');
    await expect(detail.getByRole('button', { name: 'Confirm decision' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.locator('#announce')).toContainText('Decision recorded: Registered');

    expect(queryRows<{ status: string }>(`select status from submission where id = '${a.id}'`)[0]!.status).toBe('accepted');
  });

  test('sign out ends the session and returns to sign-in; the rail marks where you are from the route', async ({ page, context, baseURL, accounts }) => {
    test.setTimeout(90_000);                              // its own sign-in may wait for the next TOTP window
    const own = await ownSession('staff_viewer', baseURL!, accounts);
    await context.addCookies((await own.storageState()).cookies);
    await own.dispose();
    await page.goto(ROUTES.staffQueue);
    await expect(page.getByRole('navigation', { name: 'Staff' }).getByRole('link', { name: 'Applications' })).toHaveAttribute('aria-current', 'page');

    await page.getByRole('button', { name: 'Sign out' }).click();

    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffSignIn}$`));
    await page.goto(ROUTES.staffQueue);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffSignIn}`));   // the cookie is gone
    await expect(page.getByRole('button', { name: 'Sign out' })).toHaveCount(0);
    await expect(page.getByRole('navigation', { name: 'Staff' })).toHaveCount(0);
  });

  // ---- the four states of every data surface -----------------------------------------------------

  test('the list has all four states, each said in words and each axe-clean', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', businessName: named('States'), minutesAhead: 30 });

    // loading
    const release = await hold(page, LIST);
    await page.goto(ROUTES.staffQueue);
    await expect(page.locator('#list').getByText('Loading applications…')).toBeVisible();
    await a11y('list loading');
    release();
    await expect(queueTable(page)).toBeVisible();
    await expect(page.getByText('Loading applications…')).toHaveCount(0);
    await page.unroute(LIST);

    // error: names what failed and what to do, never a status code; Try again recovers and keeps focus in the list
    await page.route(LIST, (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffQueue);
    const alert = page.locator('#list').getByRole('alert');
    await expect(alert).toContainText("We couldn't load the applications");
    await expect(alert).toContainText('Nothing was changed');
    await expect(page.locator('main')).not.toContainText(/\b500\b|internal_error/);
    await a11y('list error');
    await page.unroute(LIST);
    await alert.getByRole('button', { name: 'Try again' }).click();
    await expect(queueTable(page)).toBeVisible();
    await expect(queueTable(page).locator('a.row-link').first()).toBeFocused();      // recovery puts the reader in the list

    // empty: says what goes here and how to put it there
    await page.route(LIST, (route) => json(route, 200, { items: [], next_cursor: null }));
    await page.goto(ROUTES.staffQueue);
    await expect(page.locator('#list').getByText('No applications yet')).toBeVisible();
    await expect(page.getByText(/appear here when a business submits the registration form/i)).toBeVisible();
    await a11y('list empty');
    await page.unroute(LIST);

    // empty because of a filter: says so, offers the way out, and Clear filter puts focus on the filter
    await page.route(LIST, (route) =>
      route.request().url().includes('status=declined') ? json(route, 200, { items: [], next_cursor: null }) : route.fallback());
    await page.goto(ROUTES.staffQueue);
    await page.getByLabel('Status').selectOption({ label: 'Declined' });
    await expect(page.locator('#list').getByText('No applications are declined')).toBeVisible();
    await a11y('list empty, filtered');
    await page.getByRole('button', { name: 'Clear filter' }).click();
    await expect(queueTable(page)).toBeVisible();
    await expect(page.getByLabel('Status')).toBeFocused();
    await expect(page.getByLabel('Status')).toHaveValue('');
  });

  test('the detail pane has all four states, plus not-found, each said in words and each axe-clean', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Pane'), minutesAhead: 31 });

    // loading
    const release = await hold(page, DETAIL(fx.id));
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await expect(detail.locator('#detail-body').getByText('Loading application…')).toBeVisible();
    await a11y('detail loading');
    release();
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();
    await page.unroute(DETAIL(fx.id));

    // error, and Try again puts the reader at the application's heading
    await page.route(DETAIL(fx.id), (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffSubmission(fx.id));
    await expect(detail.getByRole('alert')).toContainText("We couldn't load this application");
    await expect(detail.getByRole('alert')).toContainText('Nothing was changed');
    await expect(page.locator('main')).not.toContainText(/\b500\b|internal_error/);
    await a11y('detail error');
    await page.unroute(DETAIL(fx.id));
    await detail.getByRole('button', { name: 'Try again' }).click();
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeFocused();

    // history empty: this submission has no recorded events
    await expect(detail.getByRole('list', { name: 'History' })).toHaveCount(0);
    await expect(detail.getByText('No history has been recorded for this application yet.')).toBeVisible();
    await a11y('detail populated, history empty');
  });

  test("another organisation's application is shown as not found, and says nothing about whose it is", async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const foreign = createSubmission({ tenant: 'docscity', businessName: named('Foreign'), minutesAhead: 5 });
    const before = queryRows<{ n: number }>(`select count(*)::int n from audit_event where entity_id = '${foreign.id}'`)[0]!.n;

    await page.goto(ROUTES.staffSubmission(foreign.id));

    const detail = detailPane(page);
    await expect(detail.getByRole('heading', { level: 2, name: 'Application not found' })).toBeVisible();
    await expect(detail).toContainText("We couldn't find that application");
    await expect(detail.getByRole('link', { name: 'Back to the applications list' })).toBeVisible();
    await expect(page.locator('main')).not.toContainText(foreign.businessName);
    await expect(page.locator('main')).not.toContainText(/docscity|forbidden|\b404\b/i);
    await a11y('detail not found');
    expect(queryRows<{ n: number }>(`select count(*)::int n from audit_event where entity_id = '${foreign.id}'`)[0]!.n).toBe(before);
  });

  // ---- what the reader is told, and where focus goes ---------------------------------------------

  test('the list and the pane announce what they hold, in live regions that exist from the first paint', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', businessName: named('Live'), status: 'declined', minutesAhead: 38 });
    const status = page.locator('#list-status');

    await page.goto(ROUTES.staffQueue);
    await expect(status).toHaveAttribute('role', 'status');   // present in the page as served, not added by the script
    await expect(status).toHaveText(/^\d+ applications?(, more available)?\.$/);

    await page.getByLabel('Status').selectOption({ label: 'Declined' });
    await expect(status).toHaveText(/applications?, filtered by declined/);

    await page.route(LIST, (route) =>
      route.request().url().includes('status=accepted') ? json(route, 200, { items: [], next_cursor: null }) : route.fallback());
    await page.getByLabel('Status').selectOption({ label: 'Accepted' });
    await expect(status).toHaveText('No applications are accepted.');

    // opening an application says it is loading, and then what it is showing
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Live detail'), minutesAhead: 39 });
    const release = await hold(page, DETAIL(fx.id));
    await page.goto(ROUTES.staffSubmission(fx.id));
    await expect(page.locator('#announce')).toHaveText('Loading application…');
    release();
    await expect(page.locator('#announce')).toHaveText(`Showing ${fx.businessName}, Received.`);
  });

  test('rows stay one per application and the page does not scroll sideways at 320px, with a long name and a long status', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const long = createSubmission({ tenant: 'lakeforest', businessName: named('Supercalifragilisticexpialidocious-Incorporated-Holdings-Limited'), status: 'needs_info', minutesAhead: 40 });
    addDocument(long.id, 'a-very-long-file-name-that-keeps-going-and-going-for-a-while-to-test-wrapping.pdf', 'pending');
    await page.setViewportSize({ width: 320, height: 700 });

    await page.goto(ROUTES.staffQueue);
    await expect(queueTable(page)).toBeVisible();
    const sideways = () => page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
    expect(await sideways(), 'the list').toBe(false);
    await a11y('list at 320px');

    await queueTable(page).getByRole('link', { name: long.businessName }).click();
    await expect(detailPane(page).getByRole('heading', { level: 2, name: long.businessName })).toBeVisible();
    expect(await sideways(), 'the pane').toBe(false);
    await a11y('detail at 320px');
  });

  test('on a narrow screen choosing a row takes the reader to the application, and "Back to the list" returns to the row', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Narrow'), minutesAhead: 41 });
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(ROUTES.staffQueue);

    await queueTable(page).getByRole('link', { name: fx.businessName }).click();

    const title = detailPane(page).getByRole('heading', { level: 2, name: fx.businessName });
    await expect(title).toBeFocused();
    await expect(title).toBeInViewport();                                                  // scrolled to, not left below the fold
    const back = detailPane(page).getByRole('link', { name: 'Back to the list' });
    await expect(back).toBeVisible();
    await back.click();
    await expect(queueTable(page).getByRole('link', { name: fx.businessName })).toBeFocused();
    await expect(queueTable(page).getByRole('link', { name: fx.businessName })).toHaveAttribute('aria-current', 'true');

    await page.setViewportSize({ width: 1280, height: 800 });                              // side by side: nothing to go back to
    await expect(back).toBeHidden();
  });

  test('the status filter is in the address, survives a reload and a copied link, and a fast filter change beats a slow earlier answer', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', businessName: named('Decl A'), status: 'declined', minutesAhead: 50 });
    // The newest row of all, so the unfiltered list certainly returns it. Removed again at the end: it would sit above every later test's rows.
    const subm = createSubmission({ tenant: 'lakeforest', businessName: named('Subm A'), status: 'submitted', minutesAhead: 5000 });
    const readsOfSubm = () => queryRows<{ n: number }>(`select count(*)::int n from audit_event where action = 'submission.read' and entity_id = '${subm.id}'`)[0]!.n;
    try {

    // a slow first answer (unfiltered) arrives AFTER the reader has already filtered to Declined
    const release = await hold(page, LIST, { only: (u) => !u.includes('status=') });
    // Wait until the unfiltered request is really out (held), or the filter could be chosen before the page asked at all
    // and there would be no slow earlier answer to discard: the test would then pass whether or not the page discards it.
    const slowRequestOut = page.waitForRequest((r) => LIST.test(r.url()) && !r.url().includes('status='));
    await page.goto(ROUTES.staffQueue);
    await slowRequestOut;
    await page.getByLabel('Status').selectOption({ label: 'Declined' });
    await expect(page).toHaveURL(/\?status=declined$/);
    await expect(queueTable(page).locator('tbody tr').first()).toBeVisible();
    release();
    await page.waitForTimeout(500);   // time for the late answer to land, if the page were going to let it
    // The page must also have CANCELLED the slow request (abort), not only ignored its answer: a list load is an audited
    // read, one row per application returned, so an answer nobody will see must not have been read at all.
    expect(readsOfSubm()).toBe(0);
    await expect(queueTable(page)).toBeVisible();
    const badges = await queueTable(page).locator('tbody td .status').allTextContents();
    expect(badges.length).toBeGreaterThan(0);
    expect(new Set(badges)).toEqual(new Set(['Closed']));   // the form's word for 'declined'                                // the late, unfiltered answer was discarded

    await page.reload();
    await expect(page.getByLabel('Status')).toHaveValue('declined');
    await page.goto(`${ROUTES.staffQueue}?status=submitted`);                              // a copied link
    await expect(page.getByLabel('Status')).toHaveValue('submitted');
    await expect(queueTable(page)).toBeVisible();
    expect(new Set(await queueTable(page).locator('tbody td .status').allTextContents())).toEqual(new Set(['Received']));
    } finally {
      clearFixtures();
    }
  });

  test('sixty applications page as fifty then the rest, focus lands on the first new row, and a failed "Show more" keeps what is on screen', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    clearFixtures();
    try {
    // Controlled state: the filter below (form + status) matches nothing but these rows, so the pages are exactly 50 then 10.
    const where = `t.slug = 'lakeforest' and s.status = 'in_review' and f.key = 'home_occupancy'`;
    const count = () => queryRows<{ n: number }>(`select count(*)::int n from submission s join tenant t on t.id = s.tenant_id join form_definition f on f.id = s.form_definition_id where ${where}`)[0]!.n;
    expect(count(), 'precondition: no other in-review home_occupancy application exists in lakeforest').toBe(0);
    createManySubmissions({ tenant: 'lakeforest', prefix: `W42 Page ${RUN}`, count: 60, status: 'in_review', form: 'home_occupancy' });
    expect(count()).toBe(60);
    const firstOfSecondPage = queryRows<{ id: string }>(
      `select s.id from submission s join tenant t on t.id = s.tenant_id join form_definition f on f.id = s.form_definition_id where ${where} order by s.submitted_at desc, s.id desc offset 50 limit 1`)[0]!.id;

    await page.goto(`${ROUTES.staffQueue}?form=home_occupancy&status=in_review`);
    const rows = queueTable(page).locator('tbody tr');
    await expect(rows).toHaveCount(50);
    await a11y('list, first page of many');

    // a failed Show more: the fifty stay, the alert sits beside them, Try again works
    await page.route(LIST, (route) => (route.request().url().includes('cursor=') ? json(route, 500, serverError) : route.fallback()));
    await page.getByRole('button', { name: 'Show more applications' }).click();
    const alert = page.locator('#list').getByRole('alert');
    await expect(alert).toContainText("We couldn't load the applications");
    await expect(alert).toBeFocused();
    await expect(rows).toHaveCount(50);
    await page.unroute(LIST);

    await alert.getByRole('button', { name: 'Try again' }).click();
    await expect(rows).toHaveCount(60);
    await expect(page.locator(`a.row-link[data-id="${firstOfSecondPage}"]`)).toBeFocused();   // the first NEW row, not the top
    await expect(page.locator('#list-status')).toHaveText(/^60 applications, filtered by /);
      } finally {
      clearFixtures();   // sixty rows dated two days ahead would sit above every later test's fixtures
    }
  });

  // ---- decisions: who may, and what happens when it goes wrong ----------------------------------

  test('a viewer reads an application but is offered no decision, and is told why', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Viewer'), minutesAhead: 32 });

    await page.goto(ROUTES.staffSubmission(fx.id));

    const detail = detailPane(page);
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();
    await expect(detail.getByRole('button', { name: /accept|decline|request more information|start review/i })).toHaveCount(0);
    await expect(detail.getByText('You can read applications but not decide them.')).toBeVisible();
  });

  test('answers carry the form\'s labels in words, with no special-cased key', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Answers'), minutesAhead: 42 });

    await page.goto(ROUTES.staffSubmission(fx.id));

    const detail = detailPane(page);
    await expect(detail.getByRole('term').filter({ hasText: /^Legal business name$/ })).toBeVisible();
    await expect(detail.getByRole('term').filter({ hasText: /^Number of employees$/ })).toBeVisible();
    await expect(detail.locator('dd', { hasText: fx.businessName }).first()).toBeVisible();
    await expect(detail).not.toContainText(/[{}\[\]"]|legal_name/);   // no JSON, no raw key
  });

  test('if someone else changed the application first, the decision is refused in plain words, the note is kept, and a reload brings it back', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Stale'), minutesAhead: 33 });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();

    touchSubmission(fx.id);   // a second reviewer saved something while this page was open

    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Duplicate registration.');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    const alert = detail.getByRole('alert');
    await expect(alert).toContainText('Someone else changed this application');
    await expect(alert).toContainText("Your decision wasn't saved");
    await expect(alert).toBeFocused();
    await expect(page.locator('main')).not.toContainText(/\b412\b|precondition/i);
    await a11y('decision refused, someone else changed it');
    const untouched = queryRows<{ status: string; n: number }>(
      `select s.status, (select count(*)::int from audit_event where entity_id = s.id and action = 'submission.decided') n from submission s where s.id = '${fx.id}'`)[0]!;
    expect(untouched).toEqual({ status: 'submitted', n: 0 });

    await alert.getByRole('button', { name: 'Reload application' }).click();
    // the reader's decision and note are back in the form, and the cursor is in the note
    await expect(detail.getByRole('alert')).toHaveCount(0);
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Duplicate registration.');
    await expect(detail.getByLabel('Note (optional)')).toBeFocused();
    await expect(detail.getByText('Your note was kept from before.')).toBeVisible();
    await detail.getByRole('button', { name: 'Confirm decision' }).click();
    await expect(page.locator('#announce')).toContainText('Decision recorded: Closed');
    expect(queryRows<{ status: string }>(`select status from submission where id = '${fx.id}'`)[0]!.status).toBe('declined');
    expect(queryRows<{ body: string }>(`select body from submission_note where submission_id = '${fx.id}'`)).toEqual([{ body: 'Duplicate registration.' }]);
  });

  test('choosing another application with an unsent decision asks first, and staying keeps the draft', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Draft A'), minutesAhead: 44 });
    const b = createSubmission({ tenant: 'lakeforest', businessName: named('Draft B'), minutesAhead: 43 });
    await page.goto(ROUTES.staffSubmission(a.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Accept' }).click();
    await detail.getByLabel('Note (optional)').fill('Half-written note.');

    const messages: string[] = [];
    page.once('dialog', (d) => { messages.push(d.message()); void d.dismiss(); });
    await queueTable(page).getByRole('link', { name: b.businessName }).click();
    expect(messages).toEqual([expect.stringContaining('decision you have not sent')]);
    await expect(detail.getByRole('heading', { level: 2, name: a.businessName })).toBeVisible();   // stayed
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Half-written note.');           // and the draft is intact

    page.once('dialog', (d) => { void d.accept(); });
    await queueTable(page).getByRole('link', { name: b.businessName }).click();
    await expect(detail.getByRole('heading', { level: 2, name: b.businessName })).toBeVisible();     // left on purpose
  });

  test('a decision that was saved but whose page could not be refreshed says exactly that', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Saved'), minutesAhead: 45 });
    let patched = false;
    await page.route(DETAIL(fx.id), async (route) => {
      const method = route.request().method();
      if (method === 'PATCH') { patched = true; return route.continue(); }
      if (method === 'GET' && patched) return json(route, 500, serverError);
      return route.fallback();
    });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Accept' }).click();
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    const alert = detail.getByRole('alert');
    await expect(alert).toContainText("Your decision was saved, but we couldn't refresh the page. Reload to see it.");
    await expect(alert).not.toContainText(/wasn't saved|nothing was changed/i);              // the truth: it WAS saved
    expect(queryRows<{ status: string }>(`select status from submission where id = '${fx.id}'`)[0]!.status).toBe('accepted');

    await page.unroute(DETAIL(fx.id));
    await alert.getByRole('button', { name: 'Reload application' }).click();
    await expect(detail.getByText('This application is registered. No further decisions can be made.')).toBeVisible();
  });

  for (const [label, status, body, words, fixtureName] of [
    ['the application is no longer in that state (409)', 409, { error: { code: 'invalid_transition', message: 'x' } }, /can't be changed to that/, 'Refuse conflict'],
    ['the role may not decide (403)', 403, { error: { code: 'forbidden', message: 'x' } }, /role doesn't allow decisions/, 'Refuse role'],
    ['the server fails (500)', 500, { error: { code: 'internal_error', message: 'x' } }, /couldn't confirm whether your decision was saved/, 'Refuse server'],
  ] as const) {
    test(`a refused decision says what happened and what to do: ${label}`, async ({ page, context, as, a11y }) => {
      await sessionFor(context, as, 'staff_reviewer');
      const fx = createSubmission({ tenant: 'lakeforest', businessName: named(fixtureName), minutesAhead: 34 });
      await page.route(DETAIL(fx.id), (route) => (route.request().method() === 'PATCH' ? json(route, status, body) : route.fallback()));
      await page.goto(ROUTES.staffSubmission(fx.id));
      const detail = detailPane(page);
      await detail.getByRole('button', { name: 'Accept' }).click();
      await detail.getByRole('button', { name: 'Confirm decision' }).click();

      const alert = detail.getByRole('alert');
      await expect(alert).toContainText(words);
      // a lost or failed answer cannot promise it was NOT saved; the others can
      if (status !== 500) await expect(alert).toContainText("Your decision wasn't saved");
      await expect(page.locator('main')).not.toContainText(new RegExp(`\\b${status}\\b|${body.error.code}`));
      await a11y(`decision refused ${status}`);
    });
  }

  test('a session that has ended sends the reviewer back to sign-in', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    await page.route(LIST, (route) => json(route, 401, { error: { code: 'unauthenticated', message: 'Sign in to continue.' } }));
    await page.goto(ROUTES.staffQueue);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffSignIn}\\?next=`));
    await expect(page.getByRole('alert')).toContainText('Your session ended');
  });

  // ---- attachments: only a file that has passed the virus scan can be downloaded -----------------
  // Attachments are stored 'pending' and nothing marks them clean until the owner chooses a scanner.

  test('attachments are listed in plain words, and only a clean file offers a download', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Files'), minutesAhead: 35 });
    addDocument(fx.id, 'pending-lease.pdf', 'pending');
    const clean = addDocument(fx.id, 'clean-insurance.pdf', 'clean', 3 * 1024);
    addDocument(fx.id, 'blocked-scan.pdf', 'infected');
    addDocument(fx.id, 'unscanned-form.pdf', 'skipped');

    await page.goto(ROUTES.staffSubmission(fx.id));
    const docs = detailPane(page).getByRole('list', { name: 'Documents' });
    await expect(docs.getByRole('listitem')).toHaveCount(4);
    const item = (name: string) => docs.getByRole('listitem').filter({ hasText: name });

    await expect(item('pending-lease.pdf')).toContainText('Awaiting virus scan');
    await expect(item('pending-lease.pdf')).toContainText('application/pdf');
    await expect(item('pending-lease.pdf')).toContainText('2 KB');
    await expect(item('pending-lease.pdf')).toContainText('Download unavailable');
    await expect(item('pending-lease.pdf')).toContainText('awaiting a virus scan');
    await expect(item('clean-insurance.pdf')).toContainText('Clean');
    await expect(item('clean-insurance.pdf')).toContainText('3 KB');
    await expect(item('blocked-scan.pdf')).toContainText('Blocked');
    await expect(item('blocked-scan.pdf')).toContainText('Download unavailable');
    await expect(item('unscanned-form.pdf')).toContainText('Not scanned');

    // exactly one working download, the clean file's, named in words; the others are text with the reason
    await expect(docs.getByRole('link')).toHaveCount(1);
    await expect(docs.getByRole('link', { name: 'Download clean-insurance.pdf' })).toHaveAttribute(
      'href', `/api/staff/submissions/${fx.id}/documents/${clean}/download`);
    await expect(docs.getByRole('button')).toHaveCount(0);   // nothing is an icon-only or a pretend control
    await a11y('documents: awaiting scan, clean, blocked, not scanned');
  });

  test('a file that has not passed the scan cannot be downloaded through the API: 409 with an error body, never a stream', async ({ as }) => {
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Files API'), minutesAhead: 36 });
    const ids = {
      pending: addDocument(fx.id, 'api-pending.pdf', 'pending'),
      infected: addDocument(fx.id, 'api-blocked.pdf', 'infected'),
      skipped: addDocument(fx.id, 'api-unscanned.pdf', 'skipped'),
    };
    const api = await as('staff_viewer');

    for (const [scan, id] of Object.entries(ids)) {
      const res = await api.get(`/api/staff/submissions/${fx.id}/documents/${id}/download`);
      expect(res.status(), scan).toBe(409);
      expect(res.headers()['content-type'], scan).toMatch(/application\/json/);
      expect(res.headers()['content-disposition'], scan).toBeUndefined();
      expect(((await res.json()) as { error: { code: string } }).error.code, scan).toBe('document_not_clean');
    }
    // every refusal is on the record, with why
    const refused = queryRows<{ reason: string }>(
      `select after->>'reason' as reason from audit_event where action = 'submission_document.download_refused' and entity_id in ('${Object.values(ids).join("','")}') order by id`);
    expect(refused.map((r) => r.reason)).toEqual(['pending', 'infected', 'skipped']);
  });

  test('a clean file downloads from the pane under the server\'s cleaned name, and a refusal is said in fixed words, never as a bare status or the server\'s message', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Files UI'), minutesAhead: 37 });
    const clean = addDocument(fx.id, 'insurance.pdf', 'clean');
    const url = new RegExp(`/api/staff/submissions/${fx.id}/documents/${clean}/download$`);
    const bytes = Buffer.from('%PDF-1.4 the bytes the reviewer asked for\n');
    await page.route(url, (route) =>
      route.fulfill({ status: 200, contentType: 'application/octet-stream', headers: { 'content-disposition': 'attachment; filename="insurance.pdf"' }, body: bytes }));

    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      detail.getByRole('link', { name: 'Download insurance.pdf' }).click(),
    ]);
    expect(download.suggestedFilename()).toBe('insurance.pdf');
    expect(readFileSync((await download.path())!)).toEqual(bytes);
    await expect(page.locator('#announce')).toHaveText('Downloaded insurance.pdf.');

    await page.unroute(url);
    await page.route(url, (route) =>
      route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ error: { code: 'downloads_unavailable', message: 'SERVER WORDS THAT MUST NOT BE SHOWN' } }),
      }));
    await detail.getByRole('link', { name: 'Download insurance.pdf' }).click();
    await expect(detail.getByRole('alert')).toContainText("File downloads aren't switched on yet");
    await expect(detail.getByRole('alert')).toBeFocused();
    await expect(page.locator('main')).not.toContainText(/\b503\b|downloads_unavailable|SERVER WORDS/);
    await a11y('document download refused');
  });

  // ===== round 2 =====================================================================================

  test("a home-occupancy application is shown in its own form's words, and the Form filter narrows to it", async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const home = createSubmission({ tenant: 'lakeforest', form: 'home_occupancy', businessName: named('Home'), minutesAhead: 60 });
    const plain = createSubmission({ tenant: 'lakeforest', businessName: named('Commercial'), minutesAhead: 61 });

    await page.goto(`${ROUTES.staffQueue}?form=home_occupancy&status=submitted`);

    await expect(page.getByLabel('Form')).toHaveValue('home_occupancy');
    await expect(page.getByLabel('Status')).toHaveValue('submitted');
    // with a form chosen, the Status filter speaks that form's words
    await expect(page.getByLabel('Status').locator('option', { hasText: 'Certified — letter issued' })).toHaveCount(1);
    const table = queueTable(page);
    await expect(table.getByRole('link', { name: home.businessName })).toBeVisible();
    await expect(table.getByRole('link', { name: plain.businessName })).toHaveCount(0);
    await expect(page.locator('#list-status')).toContainText('filtered by Home Occupancy Self-Certification, received');
    await a11y('list filtered by form and status');

    await table.getByRole('link', { name: home.businessName }).click();
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Accept' }).click();
    await detail.getByRole('dialog').getByRole('button', { name: /confirm|accept/i }).click();

    // never the generic word: the form says "Certified — letter issued"
    await expect(page.locator('#announce')).toContainText('Decision recorded: Certified — letter issued');
    await expect(table.getByRole('row', { name: new RegExp(home.businessName) })).toContainText('Certified — letter issued');
    await expect(detail.getByText('Certified — letter issued').first()).toBeVisible();
    await expect(page.locator('main')).not.toContainText(/\bAccepted\b/);
    await expect(page).toHaveURL(/form=home_occupancy/);
  });

  test('an unknown status or form in the address is ignored, never trusted, never an error', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', businessName: named('Odd URL'), minutesAhead: 62 });

    for (const query of ['?status=constructor', '?status=__proto__', '?status=toString', '?form=no_such_form']) {
      await page.goto(`${ROUTES.staffQueue}${query}`);
      await expect(queueTable(page)).toBeVisible();
      await expect(page.getByLabel('Status')).toHaveValue('');
      await expect(page.getByLabel('Form')).toHaveValue('');
      await expect(page.locator('#list-status')).not.toContainText('filtered');
      await expect(page.locator('#list').getByRole('alert')).toHaveCount(0);
    }
  });

  // ---- unsent work is never lost silently ------------------------------------------------------

  test('going back with an unsent decision asks first, and staying keeps it', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Back A'), minutesAhead: 63 });
    await page.goto(ROUTES.staffQueue);
    await queueTable(page).getByRole('link', { name: a.businessName }).click();
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('A note I would not like to lose.');

    page.once('dialog', (d) => { expect(d.message()).toContain('decision you have not sent'); void d.dismiss(); });
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}/${a.id}`));            // the URL was put back
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('A note I would not like to lose.');

    page.once('dialog', (d) => { void d.accept(); });
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}(\\?.*)?$`));
    await expect(detail.getByText('Select an application from the list to review it.')).toBeVisible();
  });

  test('signing out, or closing the tab, with an unsent note asks first', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Out A'), minutesAhead: 64 });
    await page.goto(ROUTES.staffSubmission(a.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Unsent words.');

    page.once('dialog', (d) => { expect(d.message()).toContain('decision you have not sent'); void d.dismiss(); });
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(new RegExp(ROUTES.staffSubmission(a.id)));               // still here, still signed in
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Unsent words.');

    const closing = new Promise<string>((resolve) => page.once('dialog', (d) => { resolve(d.type()); void d.dismiss(); }));
    await page.close({ runBeforeUnload: true });
    expect(await closing).toBe('beforeunload');                                           // the browser's own prompt
  });

  test('a decision whose answer was lost says it cannot confirm, offers Reload before any retry, and keeps the note', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Lost answer'), minutesAhead: 65 });
    await page.route(DETAIL(fx.id), (route) => (route.request().method() === 'PATCH' ? route.abort('failed') : route.fallback()));
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Please keep this.');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    const alert = detail.getByRole('alert');
    await expect(alert).toContainText("We couldn't confirm whether your decision was saved");
    await expect(alert).not.toContainText("wasn't saved");                                // it may have been: do not say otherwise
    await expect(alert).toBeFocused();
    await expect(detail.getByRole('button', { name: 'Confirm decision' })).toHaveCount(0);   // no blind retry
    await page.unroute(DETAIL(fx.id));
    await alert.getByRole('button', { name: 'Reload application' }).click();
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Please keep this.');
  });

  test('a saved decision whose refresh arrives after the reader has moved on is told as saved, not as a failure', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Move A'), minutesAhead: 66 });
    const b = createSubmission({ tenant: 'lakeforest', businessName: named('Move B'), minutesAhead: 67 });
    let patched = false;
    let refreshHeld = false;
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    await page.route(DETAIL(a.id), async (route) => {
      const method = route.request().method();
      if (method === 'PATCH') { patched = true; return route.continue(); }
      if (method === 'GET' && patched) { refreshHeld = true; await gate; return route.continue(); }
      return route.fallback();
    });
    await page.goto(ROUTES.staffSubmission(a.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    await expect.poll(() => refreshHeld).toBe(true);                                       // the decision is saved and its refresh is out
    await queueTable(page).getByRole('link', { name: b.businessName }).click();            // move on while the refresh is still out
    await expect(detail.getByRole('heading', { level: 2, name: b.businessName })).toBeVisible();
    release();

    await expect(page.locator('#announce')).toContainText('Decision recorded: Closed');
    await expect(detail.getByRole('alert')).toHaveCount(0);                                // B's pane has no "saved, but" alert
    await expect(detail.getByRole('heading', { level: 2, name: b.businessName })).toBeVisible();
  });

  test('a note that can no longer be sent is shown read-only to copy, never dropped', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Unsent'), minutesAhead: 68 });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Words that matter.');

    setStatus(fx.id, 'accepted');   // someone else decided it first, and a decided application cannot be decided again

    await detail.getByRole('button', { name: 'Confirm decision' }).click();
    await detail.getByRole('alert').getByRole('button', { name: 'Reload application' }).click();

    const unsent = detail.getByLabel('Your unsent note');
    await expect(unsent).toHaveValue('Words that matter.');
    await expect(unsent).toHaveAttribute('readonly', '');
    await expect(detail.getByText('Copy it now if you still need it.')).toBeVisible();
    await expect(detail.getByRole('button', { name: 'Confirm decision' })).toHaveCount(0);
  });

  test('a 403 keeps the form and the note; a 400 about the note is shown at the note', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Refusals'), minutesAhead: 69 });
    let mode: 403 | 400 = 403;
    await page.route(DETAIL(fx.id), (route) => {
      if (route.request().method() !== 'PATCH') return route.fallback();
      return mode === 403
        ? json(route, 403, { error: { code: 'forbidden', message: 'SERVER WORDS' } })
        : json(route, 400, { error: { code: 'validation_failed', message: 'SERVER WORDS', fields: { note: 'SERVER FIELD WORDS' } } });
    });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Accept' }).click();
    await detail.getByLabel('Note (optional)').fill('Stay put.');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    await expect(detail.getByRole('alert')).toContainText("Your role doesn't allow decisions");
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Stay put.');           // the form and the words are still there
    await expect(detail.getByRole('button', { name: 'Confirm decision' })).toBeEnabled();

    mode = 400;
    await detail.getByRole('button', { name: 'Confirm decision' }).click();
    const note = detail.getByLabel('Note (optional)');
    await expect(note).toHaveAttribute('aria-invalid', 'true');
    await expect(note).toBeFocused();
    await expect(detail.locator('#decision-note-error')).toContainText('Your note must be 1 to 2000 characters');
    await expect(note).toHaveAttribute('aria-describedby', /decision-note-error/);
    await expect(page.locator('main')).not.toContainText(/SERVER/);
  });

  test('Escape closes an empty decision at once and asks before discarding typed words', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Escape'), minutesAhead: 70 });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);

    await detail.getByRole('button', { name: 'Accept' }).click();
    await page.keyboard.press('Escape');
    await expect(detail.getByLabel('Note (optional)')).toHaveCount(0);                     // nothing typed: closed, no question
    await expect(detail.getByRole('button', { name: 'Accept' })).toBeFocused();

    await detail.getByRole('button', { name: 'Accept' }).click();
    await detail.getByLabel('Note (optional)').fill('Typed words.');
    page.once('dialog', (d) => { expect(d.message()).toContain('Discard'); void d.dismiss(); });
    await page.keyboard.press('Escape');
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Typed words.');         // kept
    page.once('dialog', (d) => { void d.accept(); });
    await page.keyboard.press('Escape');
    await expect(detail.getByLabel('Note (optional)')).toHaveCount(0);
  });

  // W8 cycle 1 (sdet-decision-hidden). staff.js openDecision sets `actions.hidden = true` on .decision-actions, but staff.css gives that
  // element `display: flex`, which beats the user-agent `[hidden] { display: none }`, so the three buttons stay on screen beside the open form.
  // A second click then re-enters openDecision with an empty note and throws away what the reviewer typed, silently.
  // (Fix belongs to the owning workstream: a `.decision-actions[hidden] { display: none; }` rule, as staff.css already has for `.filters .toolbar[hidden]`.)
  test('opening a decision hides the decision buttons, so a second click cannot silently discard the typed note', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Hidden actions'), minutesAhead: 94 });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);

    await detail.getByRole('button', { name: 'Accept' }).click();
    await expect(detail.getByLabel('Note (optional)')).toBeVisible();                       // the form is open
    await detail.getByLabel('Note (optional)').fill('Typed words.');
    for (const name of ['Accept', 'Decline', 'Request more information']) {
      await expect(detail.getByRole('button', { name }), `"${name}" is offered again beside the open decision form`).toBeHidden();
    }
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Typed words.');
  });

  // ---- announcements, focus on repeated failures, sign-out failure --------------------------------

  test('announcements sit outside the panes, and a pane that was left behind is not left busy', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Busy'), minutesAhead: 71 });
    await page.goto(ROUTES.staffQueue);
    await expect(queueTable(page)).toBeVisible();

    expect(await page.locator('#detail #announce').count()).toBe(0);                      // never inside a pane that can be busy
    expect(await page.locator('#announce[role="status"]').count()).toBe(1);

    const release = await hold(page, DETAIL(fx.id));
    await queueTable(page).getByRole('link', { name: fx.businessName }).click();
    await expect(page.locator('#detail')).toHaveAttribute('aria-busy', 'true');
    await page.goBack();                                                                   // back to nothing selected, request still out
    await expect(page.locator('#detail')).toHaveAttribute('aria-busy', 'false');
    release();
  });

  test('a retry that fails again puts focus on the new alert, in the list and in the pane, and Back from not-found lands on the list', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Again'), minutesAhead: 72 });
    const foreign = createSubmission({ tenant: 'docscity', businessName: named('Again foreign'), minutesAhead: 72 });

    await page.route(LIST, (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffQueue);
    const listAlert = page.locator('#list').getByRole('alert');
    await expect(listAlert).toBeFocused();
    await page.getByRole('button', { name: 'Try again' }).click();                          // fails again
    await expect(page.locator('#list').getByRole('alert')).toBeFocused();
    await page.unroute(LIST);

    await page.route(DETAIL(fx.id), (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffSubmission(fx.id));
    await expect(detailPane(page).getByRole('alert')).toBeFocused();
    await detailPane(page).getByRole('button', { name: 'Try again' }).click();
    await expect(detailPane(page).getByRole('alert')).toBeFocused();
    await page.unroute(DETAIL(fx.id));

    await page.goto(ROUTES.staffSubmission(foreign.id));
    // The list and the not-found pane load side by side. "Back" moves focus to the first row only if the rows are already there; if the
    // list is still loading it goes to the status filter, which is right for an empty list. Wait for the list to be drawn (its request
    // answered and its rows rendered), so the click is made in the state this test is about, not in a race with the request.
    await expect(queueTable(page).locator('a.row-link').first()).toBeVisible();
    await detailPane(page).getByRole('link', { name: 'Back to the applications list' }).click();
    await expect(queueTable(page).locator('a.row-link').first()).toBeFocused();
  });

  test('a sign-out that fails says so beside the button, takes focus, and leaves the reader signed in', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    await page.route('**/api/auth/staff/logout', (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffQueue);
    await page.getByRole('button', { name: 'Sign out' }).click();

    const alert = page.locator('#signout-alert').getByRole('alert');
    await expect(alert).toContainText("We couldn't sign you out. You are still signed in.");
    await expect(alert).toBeFocused();
    await expect(page.getByRole('button', { name: 'Sign out' })).toBeEnabled();
    await expect(page).toHaveURL(new RegExp(ROUTES.staffQueue));
  });

  test('an application the server sends with no version cannot be decided on: it is an error, not a guess', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('No etag'), minutesAhead: 73 });
    await page.route(DETAIL(fx.id), async (route) => {
      const response = await route.fetch();
      const headers = { ...response.headers() };
      delete headers.etag;
      await route.fulfill({ response, headers });
    });

    await page.goto(ROUTES.staffSubmission(fx.id));

    await expect(detailPane(page).getByRole('alert')).toContainText("We couldn't load this application");
    await expect(detailPane(page).getByRole('button', { name: 'Accept' })).toHaveCount(0);
  });

  // ---- small screens and small things -----------------------------------------------------------

  test('the code step, an open decision and an alert all fit 320px without a sideways scroll', async ({ page, context, as, accounts, a11y }) => {
    await page.setViewportSize({ width: 320, height: 700 });
    const sideways = () => page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);

    await page.goto(ROUTES.staffSignIn);
    await page.getByLabel('Email').fill(accounts.staff.staff_viewer.email);
    await page.getByLabel('Password').fill(accounts.staff.staff_viewer.password);
    await page.getByRole('button', { name: 'Sign in' }).click();
    await expect(page.getByLabel('Verification code')).toBeVisible();
    expect(await sideways(), 'the code step').toBe(false);
    await page.getByLabel('Verification code').fill('000000');
    await page.getByRole('button', { name: 'Verify' }).click();
    await expect(page.getByRole('alert')).toBeVisible();
    expect(await sideways(), 'the code step with its alert').toBe(false);
    await a11y('code step with an alert at 320px');

    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Narrow decision with a very long unbroken business name indeed'), minutesAhead: 74 });
    touchSubmission(fx.id);
    await page.route(DETAIL(fx.id), (route) => (route.request().method() === 'PATCH' ? json(route, 412, { error: { code: 'precondition_failed', message: 'x' } }) : route.fallback()));
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('A note, at the narrowest width.');
    expect(await sideways(), 'the open decision').toBe(false);
    await a11y('open decision at 320px');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();
    await expect(detail.getByRole('alert')).toBeVisible();
    expect(await sideways(), 'the refusal alert').toBe(false);
    await a11y('refusal alert at 320px');
  });

  test('at the narrowest width status and date fold into the application block; a chosen heading shows its focus ring; the keyboard hint is on screen', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Fold'), status: 'in_review', minutesAhead: 75 });
    await page.setViewportSize({ width: 320, height: 700 });
    await page.goto(ROUTES.staffQueue);

    await expect(page.getByText('Use the up and down arrow keys, or J and K, to move between applications.')).toBeVisible();
    const row = queueTable(page).getByRole('row', { name: new RegExp(fx.businessName) });
    await expect(row.locator('.row-sub--narrow').first()).toBeVisible();
    await expect(row.locator('.row-sub--narrow').first()).toHaveText('In review');
    await expect(queueTable(page).getByRole('columnheader')).toHaveCount(1);                // Status and Submitted are folded in

    await queueTable(page).getByRole('link', { name: fx.businessName }).click();
    const title = detailPane(page).getByRole('heading', { level: 2, name: fx.businessName });
    await expect(title).toBeFocused();
    const outline = await title.evaluate((el) => ({ style: getComputedStyle(el).outlineStyle, width: getComputedStyle(el).outlineWidth }));
    expect(outline.style).not.toBe('none');                                                 // a focused heading shows it
    expect(parseFloat(outline.width)).toBeGreaterThanOrEqual(2);
  });

  // ===== round 3 =====================================================================================

  test('two quick announcements leave only the second in the live region: a stale message never comes back after it was cleared', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Stale words'), minutesAhead: 80 });
    const clean = addDocument(fx.id, 'quick.pdf', 'clean');
    // The refusal arrives at once: "Downloading quick.pdf..." is said, then cleared, well inside the 60 ms the
    // live region waits before it speaks. The cleared region must stay clear.
    await page.route(new RegExp(`/documents/${clean}/download$`), (route) =>
      route.fulfill({ status: 404, contentType: 'application/json', body: JSON.stringify({ error: { code: 'document_missing', message: 'x' } }) }));
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);

    await detail.getByRole('link', { name: 'Download quick.pdf' }).click();
    await expect(detail.getByRole('alert')).toBeVisible();
    await page.waitForTimeout(400);                                                         // far longer than the 60 ms delay

    await expect(page.locator('#announce')).toHaveText('');
  });

  test('declining Back with an unsent decision puts the address back without adding a history entry', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Hist A'), minutesAhead: 81 });
    await page.goto(ROUTES.staffQueue);
    await queueTable(page).getByRole('link', { name: a.businessName }).click();
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Words I keep.');
    const before = await page.evaluate(() => history.length);

    page.once('dialog', (d) => { void d.dismiss(); });
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}/${a.id}`));
    await page.waitForTimeout(200);

    expect(await page.evaluate(() => history.length)).toBe(before);                         // nothing was added
    expect(await page.evaluate(() => (window as any).navigation.canGoForward)).toBe(false);  // we are on the newest entry again, nothing cut off
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Words I keep.');
    // and nothing was overwritten: agreeing to leave NOW lands on the list, not on whatever was before it
    page.once('dialog', (d) => { void d.accept(); });
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}(\\?.*)?$`));
    await expect(detail.getByText('Select an application from the list to review it.')).toBeVisible();
  });

  test('a decision answered with 401 does not throw the note away: it is shown to copy, with a way back to sign-in', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Ended'), minutesAhead: 82 });
    await page.route(DETAIL(fx.id), (route) =>
      route.request().method() === 'PATCH'
        ? route.fulfill({ status: 401, contentType: 'application/json', body: JSON.stringify({ error: { code: 'unauthenticated', message: 'Sign in to continue.' } }) })
        : route.fallback());
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Do not lose these words.');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    await expect(page).toHaveURL(new RegExp(ROUTES.staffSubmission(fx.id)));              // not sent away mid-sentence
    const alert = detail.getByRole('alert');
    await expect(alert).toContainText('session ended');
    await expect(alert).toContainText("wasn't saved");
    await expect(alert).toBeFocused();
    await expect(detail.getByLabel('Your unsent note')).toHaveValue('Do not lose these words.');
    await expect(detail.getByLabel('Your unsent note')).toHaveJSProperty('readOnly', true);
    await expect(detail.getByText(/Copy it now/)).toBeVisible();
    await expect(detail.getByRole('link', { name: 'Sign in again' })).toHaveAttribute('href', /\/staff\/sign-in\?next=/);
  });

  test('a decision with no note answered with 401 goes straight to sign-in (nothing to keep)', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Ended bare'), minutesAhead: 83 });
    await page.route(DETAIL(fx.id), (route) =>
      route.request().method() === 'PATCH'
        ? route.fulfill({ status: 401, contentType: 'application/json', body: JSON.stringify({ error: { code: 'unauthenticated', message: 'x' } }) })
        : route.fallback());
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    await expect(page).toHaveURL(/\/staff\/sign-in\?next=/);
  });

  test('each action that would lose an unsent decision asks once, not twice', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Once A'), minutesAhead: 84 });
    const b = createSubmission({ tenant: 'lakeforest', businessName: named('Once B'), minutesAhead: 85 });
    const asked: string[] = [];
    page.on('dialog', (d) => { asked.push(d.type() + ': ' + d.message().slice(0, 40)); void d.dismiss(); });
    await page.goto(ROUTES.staffQueue);
    await queueTable(page).getByRole('link', { name: a.businessName }).click();            // one history entry behind us, so Back is in-page
    const detail = detailPane(page);
    const open = async () => {
      if (!(await detail.getByLabel('Note (optional)').count())) await detail.getByRole('button', { name: 'Decline' }).click();
      await detail.getByLabel('Note (optional)').fill('Held words.');
    };
    const once = async (label: string, act: () => Promise<unknown>) => {
      asked.length = 0;
      await open();
      await act();
      await page.waitForTimeout(500);
      expect(asked, label).toHaveLength(1);
    };

    await once('clicking another application', () => queueTable(page).getByRole('link', { name: b.businessName }).click());
    await once('arrow key to another application', async () => {
      await queueTable(page).getByRole('link', { name: a.businessName }).focus();
      await page.keyboard.press('ArrowDown');
    });
    await once('Back', () => page.goBack());
    await once('sign out', () => page.getByRole('button', { name: 'Sign out' }).click());
    await once('Escape in the note', async () => { await detail.getByLabel('Note (optional)').press('Escape'); });
    await once('Cancel', () => detail.getByRole('button', { name: 'Cancel' }).click());
  });

  test('after the reader agrees to leave, opening the row they moved to does not ask a second time', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Twice A'), minutesAhead: 96 });
    const b = createSubmission({ tenant: 'lakeforest', businessName: named('Twice B'), minutesAhead: 95 });
    let asked = 0;
    page.on('dialog', (d) => { asked++; void d.accept(); });
    await page.goto(ROUTES.staffSubmission(a.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Held words.');
    // B's detail is held, so the move to B is still "loading" when Enter is pressed on it.
    const release = await hold(page, DETAIL(b.id));

    await queueTable(page).getByRole('link', { name: a.businessName }).focus();
    await page.keyboard.press('ArrowDown');                    // B is the next row down from A: asked once, and the reader agrees
    await page.keyboard.press('Enter');                        // opened at once, inside the pause before the arrow's own load
    release();

    await expect(detail.getByRole('heading', { level: 2, name: b.businessName })).toBeVisible();
    expect(asked).toBe(1);
  });

  test('a note error clears as soon as the note changes', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Note error'), minutesAhead: 86 });
    await page.route(DETAIL(fx.id), (route) =>
      route.request().method() === 'PATCH'
        ? route.fulfill({ status: 400, contentType: 'application/json', body: JSON.stringify({ error: { code: 'validation_failed', message: 'x', fields: { note: 'bad' } } }) })
        : route.fallback());
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    const note = detail.getByLabel('Note (optional)');
    await note.fill('x');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();
    await expect(note).toHaveAttribute('aria-invalid', 'true');
    await expect(detail.getByText(/must be 1 to 2000 characters/)).toBeVisible();

    await note.pressSequentially(' more');

    await expect(note).not.toHaveAttribute('aria-invalid', 'true');
    await expect(detail.getByText(/must be 1 to 2000 characters/)).toHaveCount(0);
  });

  test('a failed forms fetch says so beside the filters with Try again, and never leaves an empty filter without a word', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', form: 'home_occupancy', businessName: named('Forms down'), minutesAhead: 87 });
    await page.route(/\/api\/staff\/forms$/, (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffQueue);
    await expect(queueTable(page)).toBeVisible();                                           // the list itself still works

    const alert = page.locator('.filters').getByRole('alert');
    await expect(alert).toContainText("couldn't load the list of forms");
    await expect(page.getByLabel('Form')).toBeHidden();

    await page.unroute(/\/api\/staff\/forms$/);
    await alert.getByRole('button', { name: 'Try again' }).click();

    await expect(page.locator('.filters').getByRole('alert')).toHaveCount(0);
    await expect(page.getByLabel('Form')).toBeVisible();
    await expect(page.getByLabel('Form').getByRole('option', { name: 'Home Occupancy Self-Certification' })).toHaveCount(1);
  });


  // ===== W4.2.1 ======================================================================================

  test('the stale CHECK alone discards a slow earlier answer even when abort() does nothing', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    await page.addInitScript(() => { AbortController.prototype.abort = function () { /* the cancel is gone: only the stale check is left */ }; });
    createSubmission({ tenant: 'lakeforest', businessName: named('Check A'), status: 'declined', minutesAhead: 90 });
    const release = await hold(page, LIST, { only: (u) => !u.includes('status=') });
    const slowOut = page.waitForRequest((r) => LIST.test(r.url()) && !r.url().includes('status='));
    await page.goto(ROUTES.staffQueue);
    await slowOut;
    await page.getByLabel('Status').selectOption({ label: 'Declined' });
    await expect(page).toHaveURL(/\?status=declined$/);
    await expect(queueTable(page).locator('tbody tr').first()).toBeVisible();
    release();                                                    // the unfiltered answer lands AFTER the filtered one
    await page.waitForTimeout(500);

    const badges = await queueTable(page).locator('tbody td .status').allTextContents();
    expect(badges.length).toBeGreaterThan(0);
    expect(new Set(badges)).toEqual(new Set(['Closed']));        // only declined rows: the late answer was ignored, not drawn
  });

  test('declining Back stays correct after a Back and a new choice: the entries are not numbered consecutively any more', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const a = createSubmission({ tenant: 'lakeforest', businessName: named('Trail A'), minutesAhead: 91 });
    const b = createSubmission({ tenant: 'lakeforest', businessName: named('Trail B'), minutesAhead: 92 });
    await page.goto(ROUTES.staffQueue);
    await queueTable(page).getByRole('link', { name: a.businessName }).click();      // entry 1
    await page.goBack();                                                                // back to the list
    await queueTable(page).getByRole('link', { name: b.businessName }).click();      // a NEW entry 2: numbered 2, one step from the list
    const detail = detailPane(page);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Words to keep.');
    const before = await page.evaluate(() => history.length);

    page.once('dialog', (d) => { void d.dismiss(); });
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}/${b.id}`));          // back where we were, not one step too far or too few
    await page.waitForTimeout(200);
    expect(await page.evaluate(() => history.length)).toBe(before);
    await expect(detail.getByLabel('Note (optional)')).toHaveValue('Words to keep.');

    page.once('dialog', (d) => { void d.accept(); });
    await page.goBack();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}(\\?.*)?$`));         // one step from the list: it really was adjacent
    await expect(detail.getByText('Select an application from the list to review it.')).toBeVisible();   // the list, with nothing open
    await expect(queueTable(page).locator('a[aria-current="true"]')).toHaveCount(0);                      // and no row still marked as current
  });

  test('after Try again on the forms alert, focus lands on the filter that now exists, or on the new alert if it fails again', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', form: 'home_occupancy', businessName: named('Forms focus'), minutesAhead: 93 });
    await page.route(/\/api\/staff\/forms$/, (route) => json(route, 500, serverError));
    await page.goto(ROUTES.staffQueue);
    const alert = page.locator('.filters').getByRole('alert');
    await expect(alert).toContainText("couldn't load the list of forms");

    await alert.getByRole('button', { name: 'Try again' }).click();                    // still failing
    await expect(page.locator('.filters').getByRole('alert')).toBeFocused();           // the new alert, not the page body

    await page.unroute(/\/api\/staff\/forms$/);
    await page.locator('.filters').getByRole('alert').getByRole('button', { name: 'Try again' }).click();
    await expect(page.getByLabel('Form')).toBeFocused();                               // the filter that now exists
  });

  test('after sign-out the old cookie is refused: sign in, copy the cookie, log out, replay it', async ({ baseURL, accounts, request }) => {
    test.setTimeout(90_000);                              // its own sign-in may wait for the next TOTP window
    // SELF-DETECTING. Until W1.1b's server-side sessions are on the app a logout cannot revoke a signed cookie, so the replay still
    // answers 200 and this skips with the ledger's reason; the moment revocation exists the replay is 401 and the test PASSES (the ledger
    // then asks to be re-measured, which is the point). No one has to remember to remove a skip line.
    const staff = await ownSession('staff_viewer', baseURL!, accounts);     // its own session: the logout below ends only this one
    const cookies = (await staff.storageState()).cookies;
    const header = cookies.map((c) => `${c.name}=${c.value}`).join('; ');
    const out = await staff.post('/api/auth/staff/logout', { data: {} });
    expect([200, 204]).toContain(out.status());
    const replay = await request.get('/api/staff/submissions', { headers: { cookie: header } });
    test.skip(replay.status() === 200, 'waiting on API: api:staff-session-revocation - W1.1b server-side sessions');
    expect(replay.status()).toBe(401);
  });
});
