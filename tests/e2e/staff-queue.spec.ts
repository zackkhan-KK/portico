import type { BrowserContext, Page, Route } from '@playwright/test';
import { test, expect } from '../fixtures/test.ts';
import { FLOWS } from './flows.ts';
import { ROUTES } from './routes.ts';
import { signInStaffUI } from './helpers.ts';
import { freshTotp } from '../lib/totp.ts';
import { queryRows } from '../lib/db.ts';
import { addDocument, clearFixtures, createSubmission, touchSubmission } from '../lib/db-write.ts';
import { readFileSync } from 'node:fs';
import type { Role } from '../authz/matrix.ts';

/**
 * W4.2: the split-view staff queue (docs/DESIGN-DIRECTION.md section 7, first priority), demo flow F3.
 *
 * Every selector is a role and an accessible name, so a passing spec is also evidence that a screen reader
 * user can do the same thing. Every data surface is driven into its four states (loading, empty, error,
 * populated) and axe runs at each; the fixture also runs axe on the final page of every passing test.
 *
 * Fixtures are created through the database with names that start "W42 " and are cleared at the start of
 * the run, so the queue stays one page long and no spec depends on another's leftovers.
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

  /** A browser session for a role without spending a TOTP window on the sign-in page. */
  async function sessionFor(context: BrowserContext, as: (r: Role) => Promise<{ storageState(): Promise<{ cookies: any[] }> }>, role: Role) {
    const state = await (await as(role)).storageState();
    await context.addCookies(state.cookies);
  }

  /** Holds a request until released, so a loading state can be inspected for as long as the test needs. */
  async function hold(page: Page, url: RegExp, method = 'GET') {
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    await page.route(url, async (route) => {
      if (route.request().method() !== method) return route.fallback();
      await gate;
      await route.continue();
    });
    return release;
  }

  const json = (route: Route, status: number, body: unknown) =>
    route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

  // ---- sign in ----------------------------------------------------------------------------------

  test('an unauthenticated visit to the queue goes to sign-in, which has a title and a heading', async ({ page, a11y }) => {
    await page.goto(ROUTES.staffQueue);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffSignIn}`));
    await expect(page).toHaveTitle(/^Staff sign in - /);
    await expect(page.getByRole('heading', { level: 1, name: 'Staff sign in' })).toBeVisible();
    await a11y('sign-in, first step');
  });

  test('sign-in errors say what went wrong in plain words, at both steps', async ({ page, accounts, a11y }) => {
    const c = accounts.staff.staff_viewer;
    await page.goto(ROUTES.staffSignIn);
    await page.getByLabel('Email').fill(c.email);
    await page.getByLabel('Password').fill('not the password');
    await page.getByRole('button', { name: 'Sign in' }).click();
    const alert = page.getByRole('alert');
    await expect(alert).toContainText("email and password don't match");
    await expect(alert).not.toContainText(/\b401\b|invalid_credentials/);
    await a11y('sign-in, wrong password');

    await page.getByLabel('Password').fill(c.password);
    await page.getByRole('button', { name: 'Sign in' }).click();
    await expect(page.getByLabel('Verification code')).toBeVisible();
    await expect(page.getByLabel('Verification code')).toBeFocused();   // the new step is where the cursor is
    await a11y('sign-in, code step');

    await page.getByLabel('Verification code').fill('000000');
    await page.getByRole('button', { name: 'Verify' }).click();
    await expect(page.getByRole('alert')).toContainText("code didn't work");
    await a11y('sign-in, wrong code');
  });

  // ---- flow 3, end to end ------------------------------------------------------------------------

  test('flow 3: sign in with MFA, open the queue, select an application, decide it, and the audit row is in the database', async ({ page, accounts, a11y }) => {
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Flow'), minutesAhead: 10 });
    const started = new Date();

    await signInStaffUI(page, accounts.staff.staff_reviewer);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}$`));
    await expect(page).toHaveTitle(/^Applications - /);

    const table = page.getByRole('table', { name: 'Applications' });
    await expect(table).toBeVisible();
    await expect(page.getByText('Select an application from the list to review it.')).toBeVisible();
    await a11y('queue populated, nothing selected');

    await table.getByRole('link', { name: fx.businessName }).click();
    const detail = page.getByRole('region', { name: 'Application details' });
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffQueue}/${fx.id}$`));
    await expect(table.getByRole('link', { name: fx.businessName })).toHaveAttribute('aria-current', 'true');
    await expect(detail.getByText('Submitted', { exact: true }).first()).toBeVisible();
    await a11y('detail populated');

    await detail.getByRole('button', { name: 'Request more information' }).click();
    await expect(detail.getByLabel('Note (optional)')).toBeFocused();
    await detail.getByLabel('Note (optional)').fill('Please attach a current certificate of insurance.');
    await a11y('decision form open');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    await expect(page.getByRole('status')).toContainText('Decision recorded: Needs more information');
    const history = detail.getByRole('list', { name: 'History' });
    await expect(history).toContainText('Rae Reviewer');
    await expect(history).toContainText('Please attach a current certificate of insurance.');
    await expect(table.getByRole('row', { name: new RegExp(fx.businessName) })).toContainText('Needs more information');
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
    const table = page.getByRole('table', { name: 'Applications' });
    await expect(table).toBeVisible();
    await tabTo(() => page.evaluate(() => !!document.activeElement?.closest('table')));
    await expect(table.locator('a:focus')).toHaveText(a.businessName);
    await expect(table.locator('a[aria-current="true"]')).toHaveCount(0);

    // Arrow and j/k move the selection; the detail pane follows and the focus stays in the list.
    const detail = page.getByRole('region', { name: 'Application details' });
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

    // From the list into the pane, and decide without touching the mouse.
    await tabTo(() => detail.getByRole('button', { name: 'Accept' }).evaluate((el) => el === document.activeElement));
    await page.keyboard.press('Enter');
    await expect(detail.getByLabel('Note (optional)')).toBeFocused();
    await page.keyboard.type('Documents are in order.');
    await page.keyboard.press('Tab');
    await expect(detail.getByRole('button', { name: 'Confirm decision' })).toBeFocused();
    await page.keyboard.press('Enter');
    await expect(page.getByRole('status')).toContainText('Decision recorded: Accepted');

    const decided = queryRows<{ status: string }>(`select status from submission where id = '${a.id}'`)[0]!;
    expect(decided.status).toBe('accepted');
  });

  // ---- the four states of every data surface -----------------------------------------------------

  test('the list has all four states, each said in words and each axe-clean', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    createSubmission({ tenant: 'lakeforest', businessName: named('States'), minutesAhead: 30 });

    // loading
    const release = await hold(page, LIST);
    await page.goto(ROUTES.staffQueue);
    await expect(page.getByText('Loading applications')).toBeVisible();
    await a11y('list loading');
    release();
    await expect(page.getByRole('table', { name: 'Applications' })).toBeVisible();
    await expect(page.getByText('Loading applications')).toHaveCount(0);
    await page.unroute(LIST);

    // error: names what failed and what to do, and never shows a status code
    await page.route(LIST, (route) => json(route, 500, { error: { code: 'internal_error', message: 'Something went wrong.' } }));
    await page.goto(ROUTES.staffQueue);
    const alert = page.getByRole('alert');
    await expect(alert).toContainText("We couldn't load the applications");
    await expect(alert).toContainText('Nothing was changed');
    await expect(alert.getByRole('button', { name: 'Try again' })).toBeVisible();
    await expect(page.locator('main')).not.toContainText(/\b500\b|internal_error/);
    await a11y('list error');
    await page.unroute(LIST);
    await alert.getByRole('button', { name: 'Try again' }).click();
    await expect(page.getByRole('table', { name: 'Applications' })).toBeVisible();   // recovery

    // empty: says what goes here and how to put it there
    await page.route(LIST, (route) => json(route, 200, { items: [], next_cursor: null }));
    await page.goto(ROUTES.staffQueue);
    await expect(page.getByText('No applications yet')).toBeVisible();
    await expect(page.getByText(/appear here when a business submits the registration form/i)).toBeVisible();
    await a11y('list empty');
    await page.unroute(LIST);

    // empty because of a filter: says so, and offers the way out
    await page.route(LIST, (route) =>
      route.request().url().includes('status=declined') ? json(route, 200, { items: [], next_cursor: null }) : route.fallback());
    await page.goto(ROUTES.staffQueue);
    await page.getByLabel('Status').selectOption({ label: 'Declined' });
    await expect(page.getByText('No applications are declined')).toBeVisible();
    await a11y('list empty, filtered');
    await page.getByRole('button', { name: 'Clear filter' }).click();
    await expect(page.getByRole('table', { name: 'Applications' })).toBeVisible();
  });

  test('the detail pane has all four states, plus not-found, each said in words and each axe-clean', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Pane'), minutesAhead: 31 });

    // loading
    const release = await hold(page, DETAIL(fx.id));
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = page.getByRole('region', { name: 'Application details' });
    await expect(detail.getByText('Loading application')).toBeVisible();
    await a11y('detail loading');
    release();
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();
    await page.unroute(DETAIL(fx.id));

    // error
    await page.route(DETAIL(fx.id), (route) => json(route, 500, { error: { code: 'internal_error', message: 'Something went wrong.' } }));
    await page.goto(ROUTES.staffSubmission(fx.id));
    await expect(detail.getByRole('alert')).toContainText("We couldn't load this application");
    await expect(detail.getByRole('alert')).toContainText('Nothing was changed');
    await expect(page.locator('main')).not.toContainText(/\b500\b|internal_error/);
    await a11y('detail error');
    await page.unroute(DETAIL(fx.id));
    await detail.getByRole('button', { name: 'Try again' }).click();
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();

    // history empty: a viewer reads it; this submission has no recorded events
    await expect(detail.getByRole('list', { name: 'History' })).toHaveCount(0);
    await expect(detail.getByText('No history has been recorded for this application yet.')).toBeVisible();
    await a11y('detail populated, history empty');
  });

  test('another organisation\'s application is shown as not found, and says nothing about whose it is', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const foreign = createSubmission({ tenant: 'othercity', businessName: named('Foreign'), minutesAhead: 5 });
    const before = queryRows<{ n: number }>(`select count(*)::int n from audit_event where entity_id = '${foreign.id}'`)[0]!.n;

    await page.goto(ROUTES.staffSubmission(foreign.id));

    const detail = page.getByRole('region', { name: 'Application details' });
    await expect(detail.getByRole('heading', { level: 2, name: 'Application not found' })).toBeVisible();
    await expect(detail).toContainText("We couldn't find that application");
    await expect(detail.getByRole('link', { name: 'Back to the applications list' })).toBeVisible();
    await expect(page.locator('main')).not.toContainText(foreign.businessName);
    await expect(page.locator('main')).not.toContainText(/othercity|elsewhere|forbidden|\b404\b/i);
    await a11y('detail not found');
    expect(queryRows<{ n: number }>(`select count(*)::int n from audit_event where entity_id = '${foreign.id}'`)[0]!.n).toBe(before);
  });

  // ---- decisions: who may, and what happens when it goes wrong ----------------------------------

  test('a viewer reads an application but is offered no decision, and is told why', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Viewer'), minutesAhead: 32 });

    await page.goto(ROUTES.staffSubmission(fx.id));

    const detail = page.getByRole('region', { name: 'Application details' });
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();
    await expect(detail.getByRole('button', { name: /accept|decline|request more information|start review/i })).toHaveCount(0);
    await expect(detail.getByText('You can read applications but not decide them.')).toBeVisible();
  });

  test('if someone else changed the application first, the decision is refused in plain words and a reload recovers', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_reviewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Stale'), minutesAhead: 33 });
    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = page.getByRole('region', { name: 'Application details' });
    await expect(detail.getByRole('heading', { level: 2, name: fx.businessName })).toBeVisible();

    touchSubmission(fx.id);   // a second reviewer saved something while this page was open

    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByLabel('Note (optional)').fill('Duplicate registration.');
    await detail.getByRole('button', { name: 'Confirm decision' }).click();

    const alert = detail.getByRole('alert');
    await expect(alert).toContainText('Someone else changed this application');
    await expect(alert).toContainText("Your decision wasn't saved");
    await expect(page.locator('main')).not.toContainText(/\b412\b|precondition/i);
    await a11y('decision refused, someone else changed it');
    const untouched = queryRows<{ status: string; n: number }>(
      `select s.status, (select count(*)::int from audit_event where entity_id = s.id and action = 'submission.decided') n from submission s where s.id = '${fx.id}'`)[0]!;
    expect(untouched).toEqual({ status: 'submitted', n: 0 });

    await alert.getByRole('button', { name: 'Reload application' }).click();
    await expect(detail.getByRole('alert')).toHaveCount(0);
    await detail.getByRole('button', { name: 'Decline' }).click();
    await detail.getByRole('button', { name: 'Confirm decision' }).click();
    await expect(page.getByRole('status')).toContainText('Decision recorded: Declined');
    expect(queryRows<{ status: string }>(`select status from submission where id = '${fx.id}'`)[0]!.status).toBe('declined');
  });

  for (const [label, status, body, words, fixtureName] of [
    ['the application is no longer in that state (409)', 409, { error: { code: 'invalid_transition', message: 'x' } }, /can't be changed to that/, 'Refuse conflict'],
    ['the role may not decide (403)', 403, { error: { code: 'forbidden', message: 'x' } }, /role doesn't allow decisions/, 'Refuse role'],
    ['the server fails (500)', 500, { error: { code: 'internal_error', message: 'x' } }, /Something went wrong on our side/, 'Refuse server'],
  ] as const) {
    test(`a refused decision says what happened and what to do: ${label}`, async ({ page, context, as, a11y }) => {
      await sessionFor(context, as, 'staff_reviewer');
      const fx = createSubmission({ tenant: 'lakeforest', businessName: named(fixtureName), minutesAhead: 34 });
      await page.route(DETAIL(fx.id), (route) => (route.request().method() === 'PATCH' ? json(route, status, body) : route.fallback()));
      await page.goto(ROUTES.staffSubmission(fx.id));
      const detail = page.getByRole('region', { name: 'Application details' });
      await detail.getByRole('button', { name: 'Accept' }).click();
      await detail.getByRole('button', { name: 'Confirm decision' }).click();

      const alert = detail.getByRole('alert');
      await expect(alert).toContainText(words);
      await expect(alert).toContainText("Your decision wasn't saved");
      await expect(page.locator('main')).not.toContainText(new RegExp(`\\b${status}\\b|${body.error.code}`));
      await a11y(`decision refused ${status}`);
    });
  }

  // ---- attachments: only a file that has passed the virus scan can be downloaded -----------------------
  // Attachments are stored 'pending' and nothing marks them clean until the owner chooses a scanner.

  test('attachments are listed in plain words, and only a clean file offers a download', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Files'), minutesAhead: 35 });
    addDocument(fx.id, 'pending-lease.pdf', 'pending');
    const clean = addDocument(fx.id, 'clean-insurance.pdf', 'clean', 3 * 1024);
    addDocument(fx.id, 'blocked-scan.pdf', 'infected');
    addDocument(fx.id, 'unscanned-form.pdf', 'skipped');

    await page.goto(ROUTES.staffSubmission(fx.id));
    const docs = page.getByRole('region', { name: 'Application details' }).getByRole('list', { name: 'Documents' });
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
  });

  test('a clean file downloads from the pane, and a refusal is said in words, never as a bare status', async ({ page, context, as, a11y }) => {
    await sessionFor(context, as, 'staff_viewer');
    const fx = createSubmission({ tenant: 'lakeforest', businessName: named('Files UI'), minutesAhead: 37 });
    const clean = addDocument(fx.id, 'insurance.pdf', 'clean');
    const url = new RegExp(`/api/staff/submissions/${fx.id}/documents/${clean}/download$`);
    const bytes = Buffer.from('%PDF-1.4 the bytes the reviewer asked for\n');
    await page.route(url, (route) =>
      route.fulfill({ status: 200, contentType: 'application/octet-stream', headers: { 'content-disposition': 'attachment; filename="insurance.pdf"' }, body: bytes }));

    await page.goto(ROUTES.staffSubmission(fx.id));
    const detail = page.getByRole('region', { name: 'Application details' });
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      detail.getByRole('link', { name: 'Download insurance.pdf' }).click(),
    ]);
    expect(download.suggestedFilename()).toBe('insurance.pdf');
    expect(readFileSync((await download.path())!)).toEqual(bytes);

    await page.unroute(url);
    await page.route(url, (route) =>
      route.fulfill({
        status: 503,
        contentType: 'application/json',
        body: JSON.stringify({ error: { code: 'downloads_unavailable', message: "File downloads aren't switched on yet. Nothing was changed. Ask an administrator to switch them on." } }),
      }));
    await detail.getByRole('link', { name: 'Download insurance.pdf' }).click();
    await expect(detail.getByRole('alert')).toContainText("File downloads aren't switched on yet");
    await expect(page.locator('main')).not.toContainText(/\b503\b|downloads_unavailable/);
    await a11y('document download refused');
  });

  test('a session that has ended sends the reviewer back to sign-in', async ({ page, context, as }) => {
    await sessionFor(context, as, 'staff_viewer');
    await page.route(LIST, (route) => json(route, 401, { error: { code: 'unauthenticated', message: 'Sign in to continue.' } }));
    await page.goto(ROUTES.staffQueue);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffSignIn}\\?next=`));
    await expect(page.getByRole('alert')).toContainText('Your session ended');
  });
});
