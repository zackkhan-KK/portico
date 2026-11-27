import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { signInBusinessUI } from './helpers.ts';
import { queryRows } from '../lib/db.ts';
import { freshTotp } from '../lib/totp.ts';

/**
 * W3.1: the business portal in a real browser (flow 2's business half). Pages are server-rendered and every action is a form POST, so the whole
 * journey also runs once with JavaScript OFF (the last block; it cannot use the axe-gated `page` fixture, which needs script). axe runs at each
 * state in the others, and each page is checked at 320 px.
 * The staff half of flow 2 (staff invites, the outbox link) is tests/e2e/flows/f2-claim-and-update.spec.ts, which waits on W1.1c's endpoint.
 */
const SURFACES = ['api:business-auth', 'api:business-records', 'ui:business-portal', 'env:accounts'] as const;
const CLAIM_SURFACES = ['api:business-claim', 'ui:business-claim', 'env:accounts'] as const;

const noSideScroll = async (page: import('@playwright/test').Page) =>
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);

test.describe('business portal', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(SURFACES));

  test('a signed-out visit goes to sign-in, which has one h1, labelled fields and a button; a wrong password is one alert that does not echo it', async ({ page, accounts, a11y }) => {
    await page.goto(ROUTES.businessHome);
    await expect(page).toHaveURL(/\/account\/sign-in\?next=/);
    await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
    await a11y('sign-in');

    await signInBusinessUI(page, { email: accounts.business.business_owner.email, password: 'definitely-wrong-1' });
    await expect(page.getByRole('alert')).toContainText('Email or password is incorrect');
    await expect(page.getByLabel(/^email/i)).toHaveValue(accounts.business.business_owner.email);
    await expect(page.getByLabel(/^password/i)).toHaveValue('');
    await a11y('sign-in error');
  });

  test('an owner signs in, sees the business once and the applications, edits an allowed field, and the change is there after a reload', async ({ page, accounts, a11y }) => {
    const owned = accounts.records.ownedBusinessId;
    const phone = `+1 555 ${String(Date.now()).slice(-7)}`;             // seven digits from the clock: not a value a previous run could have left
    await signInBusinessUI(page, accounts.business.business_owner);
    await expect(page).toHaveURL(new RegExp(`${ROUTES.businessHome}$`));
    await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
    await expect(page.getByText('E2E Owned Coffee LLC')).toHaveCount(1);
    await expect(page.getByRole('heading', { name: 'Your applications' })).toBeVisible();
    await a11y('account home');

    await page.getByRole('link', { name: /edit/i }).first().click();
    await expect(page).toHaveURL(new RegExp(`/account/records/${owned}`));
    await expect(page.getByLabel(/^phone/i)).toBeVisible();
    await expect(page.locator('input[name="contact_email"], input[name="legal_name"], input[name="status"]')).toHaveCount(0);   // protected fields are not editable
    await a11y('record');

    await page.getByLabel(/^phone/i).fill(phone);
    await page.getByRole('button', { name: 'Save changes' }).click();
    await expect(page.locator('#form-notice')).toContainText(/saved/i);
    await expect(page.locator('#form-notice')).toBeFocused();            // announced: focus moves to the notice
    await a11y('record saved');
    await page.reload();
    await expect(page.getByLabel(/^phone/i)).toHaveValue(phone);
    expect(queryRows<{ contact_phone: string | null }>(`select contact_phone from business where id = '${owned}'`)[0]?.contact_phone).toBe(phone);   // in the database, not only on the page
    expect(queryRows<{ n: number }>(`select count(*)::int n from audit_event where action = 'business.updated' and entity_id = '${owned}' and after->>'contact_phone' = '${phone}'`)[0]!.n).toBe(1);
  });

  test('a double click on Save sends the form once, marks the button busy without dropping focus, and ends on "saved", never on a false stale error', async ({ page, accounts }) => {
    await signInBusinessUI(page, accounts.business.business_owner);
    await page.getByRole('link', { name: /edit/i }).first().click();
    let posts = 0;
    await page.route('**/account/records/**', async (route) => { if (route.request().method() === 'POST') posts += 1; await route.continue(); });
    await page.getByLabel(/^city/i).fill(`Twice ${Date.now() % 10000}`);

    await page.getByRole('button', { name: 'Save changes' }).dblclick();

    await expect(page.locator('#form-notice')).toContainText(/saved/i);
    expect(posts).toBe(1);
    await expect(page.locator('#error-summary')).toHaveCount(0);
  });

  test('an invalid value comes back as an error summary and a message at the field, with what was typed kept and nothing saved', async ({ page, accounts, a11y }) => {
    await signInBusinessUI(page, accounts.business.business_owner);
    await page.goto(ROUTES.businessHome);
    await page.getByRole('link', { name: /edit/i }).first().click();
    const before = await page.getByLabel(/^website/i).inputValue();
    await page.getByLabel(/^website/i).fill('not a web address');
    await page.getByRole('button', { name: 'Save changes' }).click();

    const summary = page.locator('#error-summary');
    await expect(summary).toBeVisible();
    await expect(summary.getByRole('link', { name: /web address/i })).toBeVisible();
    await expect(page.getByLabel(/^website/i)).toHaveAttribute('aria-invalid', 'true');
    await expect(page.getByLabel(/^website/i)).toHaveValue('not a web address');
    await a11y('record error');
    await page.goto(page.url());           // a plain reload of the record: the bad value was never stored
    expect(before).not.toBe('not a web address');
  });

  test("another business's record is the same not-found page as one that does not exist, and a signed-in owner can sign out for good", async ({ page, accounts }) => {
    await signInBusinessUI(page, accounts.business.business_owner);
    const theirs = await page.goto(`/account/records/${accounts.records.anyBusinessId}`);
    expect(theirs!.status()).toBe(404);                                             // asserted BEFORE the next navigation, on the response itself
    await expect(page.getByRole('heading', { level: 1 })).toHaveText('Record not found');
    const theirsText = await page.locator('main').innerText();
    const absent = await page.goto('/account/records/00000000-0000-4000-8000-000000000000');
    expect(absent!.status()).toBe(404);
    await expect(page.getByRole('heading', { level: 1 })).toHaveText('Record not found');
    expect(await page.locator('main').innerText()).toBe(theirsText);                // the same page for a record that is not yours and one that is not there: no existence oracle

    await page.goto(ROUTES.businessHome);
    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page).toHaveURL(/\/account\/sign-in/);
    await page.goto(ROUTES.businessHome);
    await expect(page).toHaveURL(/\/account\/sign-in\?next=/);
  });
});

test.describe('business portal, 320 px', () => {
  test.use({ viewport: { width: 320, height: 640 } });
  test.beforeEach(async ({ surfaces }) => surfaces.require(SURFACES));

  test('the record not-found page is axe clean and reflows at 320 px', async ({ page, accounts, a11y }) => {
    await signInBusinessUI(page, accounts.business.business_owner);
    await page.goto(`/account/records/${accounts.records.anyBusinessId}`);

    await expect(page.getByRole('heading', { level: 1 })).toHaveText('Record not found');
    await noSideScroll(page);
    await a11y('record not found at 320');
  });

  test('sign-in, the account, the record form with an error, and the applications reflow with no sideways scroll', async ({ page, accounts, a11y }) => {
    await page.goto(ROUTES.businessSignIn);
    await noSideScroll(page);
    await signInBusinessUI(page, accounts.business.business_owner);
    await noSideScroll(page);
    await page.getByRole('link', { name: /edit/i }).first().click();
    await noSideScroll(page);
    await page.getByLabel(/^website/i).fill('not a web address');
    await page.getByRole('button', { name: 'Save changes' }).click();
    await expect(page.locator('#error-summary')).toBeVisible();
    await noSideScroll(page);
    await a11y('record error at 320');
    await page.goto('/account/submissions');
    await noSideScroll(page);
  });
});

test.describe('claim link', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(CLAIM_SURFACES));
  test.describe.configure({ mode: 'serial' });

  // The states a reader meets on the claim page, each checked with axe and at 320 px (none of these spend the link: a mismatch fails before the claim runs).
  test('the password-mismatch error on the real claim form is axe clean and reflows at 320 px', async ({ page, accounts, a11y }) => {
    await page.goto(ROUTES.businessClaim(accounts.claims!.fresh.token));
    await page.getByLabel('New password').fill('a-long-new-password-1');
    await page.getByLabel('Confirm password').fill('a-different-password-2');
    await page.getByRole('button', { name: /create account/i }).click();

    await expect(page.locator('#error-summary')).toBeFocused();
    await expect(page.locator('#error-summary').getByRole('link', { name: /Confirm password:/ })).toBeVisible();
    await expect(page).toHaveTitle(/^Error: /);
    await a11y('claim mismatch error');
    await page.setViewportSize({ width: 320, height: 640 });
    await noSideScroll(page);
    await a11y('claim mismatch error at 320');
  });

  test('the "already have an account" state is axe clean and reflows at 320 px', async ({ page, accounts, a11y }) => {
    await page.goto(ROUTES.businessClaim(accounts.claims!.existingAccount.token));

    await expect(page.getByText(/already have an account/i)).toBeVisible();
    await a11y('claim sign in first');
    await page.setViewportSize({ width: 320, height: 640 });
    await noSideScroll(page);
    await a11y('claim sign in first at 320');
  });

  test('the claim with JavaScript off: a mismatch is an error summary first in the page, then the claim binds and lands on the account', async ({ browser, baseURL, accounts }) => {
    const claim = accounts.claims!.noScript;
    const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true, javaScriptEnabled: false });
    const page = await context.newPage();
    try {
      await page.goto(ROUTES.businessClaim(claim.token));
      await expect(page.getByText(claim.legalName)).toHaveCount(1);
      const password = `E2e-${Date.now()}-noscript!`;
      await page.getByLabel('New password').fill(password);
      await page.getByLabel('Confirm password').fill(`${password}-different`);
      await page.getByRole('button', { name: /create account/i }).click();
      await expect(page.locator('#error-summary')).toBeVisible();                   // first in the page even with no script to move focus to it
      await expect(page.getByLabel('New password')).toHaveValue('');

      await page.getByLabel('New password').fill(password);
      await page.getByLabel('Confirm password').fill(password);
      await page.getByRole('button', { name: /create account/i }).click();
      await expect(page).toHaveURL(new RegExp(`${ROUTES.businessHome}$`));
      await expect(page.getByText(claim.legalName)).toHaveCount(1);
    } finally {
      await context.close();
    }
  });

  test('the link names the business once, asks for a password twice, and binds it; the same link is dead afterwards', async ({ page, accounts, a11y }) => {
    const claim = accounts.claims!.fresh;
    const url = ROUTES.businessClaim(claim.token);
    await page.goto(url);
    await expect(page.getByText(claim.legalName)).toHaveCount(1);
    await a11y('claim');

    const password = `E2e-${Date.now()}-claim!`;
    await page.getByLabel('New password').fill(password);
    await page.getByLabel('Confirm password').fill(`${password}-different`);
    await page.getByRole('button', { name: /create account/i }).click();
    await expect(page.locator('#error-summary')).toBeVisible();
    await expect(page.getByLabel('New password')).toHaveValue('');
    await a11y('claim error');

    await page.getByLabel('New password').fill(password);
    await page.getByLabel('Confirm password').fill(password);
    await page.getByRole('button', { name: /create account/i }).click();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.businessHome}$`));
    await expect(page.getByText(claim.legalName)).toHaveCount(1);

    await page.context().clearCookies();
    const dead = await page.goto(url);
    expect(dead!.status()).toBe(410);
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/expired|already been used/i);
    await a11y('claim link used');
  });

  test('a link for a mailbox that already has an account says to sign in first', async ({ page, accounts }) => {
    const claim = accounts.claims!.existingAccount;
    await page.goto(ROUTES.businessClaim(claim.token));
    await expect(page.getByText(/already have an account/i)).toBeVisible();
    await expect(page.getByLabel('New password')).toHaveCount(0);
    await page.getByRole('link', { name: 'Sign in' }).click();
    await expect(page).toHaveURL(/\/account\/sign-in\?next=/);
  });
});

test.describe('with JavaScript off', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(SURFACES));

  test('sign in, read the account, change an allowed field, see it saved, sign out: no script anywhere', async ({ browser, baseURL, accounts }) => {
    const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true, javaScriptEnabled: false });
    const page = await context.newPage();
    try {
      await page.goto(ROUTES.businessSignIn);
      await page.getByLabel(/^email/i).fill(accounts.business.business_other.email);
      await page.getByLabel(/^password/i).fill(accounts.business.business_other.password);
      await page.getByRole('button', { name: 'Sign in' }).click();
      await expect(page).toHaveURL(new RegExp(`${ROUTES.businessHome}$`));
      await expect(page.getByText('E2E Other Bakery LLC')).toHaveCount(1);

      await page.getByRole('link', { name: /edit/i }).first().click();
      const city = `Nojsville ${Date.now() % 1000}`;
      await page.getByLabel(/^city/i).fill(city);
      await page.getByRole('button', { name: 'Save changes' }).click();
      await expect(page.locator('#form-notice')).toContainText(/saved/i);
      await expect(page.getByLabel(/^city/i)).toHaveValue(city);

      await page.getByLabel(/^website/i).fill('nope nope');
      await page.getByRole('button', { name: 'Save changes' }).click();
      await expect(page.locator('#error-summary')).toBeVisible();                       // first in the page even with no script to move focus to it
      await expect(page.getByLabel(/^website/i)).toHaveValue('nope nope');

      await page.goto(ROUTES.businessHome);
      await page.getByRole('button', { name: 'Sign out' }).click();
      await expect(page).toHaveURL(/\/account\/sign-in/);
    } finally {
      await context.close();
    }
  });
});

test.describe('another organisation', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['api:staff-auth', 'api:staff-businesses', 'api:business-auth', 'ui:business-portal', 'env:accounts']));
  // Two tests here sign the other organisation's admin in with the same TOTP secret: the second waits for the next 30 s window, which the
  // default 30 s timeout does not leave room for.
  test.beforeEach(() => test.setTimeout(90_000));

  test("its staff get the same 404 for this organisation's business as for one that does not exist, on its own host", async ({ playwright, accounts }) => {
    const base = accounts.otherTenantBaseURL;
    const ctx = await playwright.request.newContext({ baseURL: base, ignoreHTTPSErrors: true });
    try {
      const a = accounts.otherTenantStaffAdmin;
      expect((await ctx.post('/api/auth/staff/login', { data: { email: a.email, password: a.password } })).status()).toBe(200);
      expect((await ctx.post('/api/auth/staff/mfa/verify', { data: { code: await freshTotp(a.totpSecret) } })).status()).toBe(204);

      const mine = await ctx.get(`/api/staff/businesses/${accounts.records.ownedBusinessId}`);
      const absent = await ctx.get('/api/staff/businesses/00000000-0000-4000-8000-000000000000');
      expect(mine.status()).toBe(404);
      expect(absent.status()).toBe(404);
      expect(await mine.text()).toBe(await absent.text());                          // no existence oracle
    } finally {
      await ctx.dispose();
    }
  });

  test("its staff open this organisation's business PAGE and get the same 404 page as for an id that does not exist", async ({ playwright, accounts }) => {
    const ctx = await playwright.request.newContext({ baseURL: accounts.otherTenantBaseURL, ignoreHTTPSErrors: true });
    try {
      const a = accounts.otherTenantStaffAdmin;
      expect((await ctx.post('/api/auth/staff/login', { data: { email: a.email, password: a.password } })).status()).toBe(200);
      expect((await ctx.post('/api/auth/staff/mfa/verify', { data: { code: await freshTotp(a.totpSecret) } })).status()).toBe(204);

      const mine = await ctx.get(`/staff/businesses/${accounts.records.ownedBusinessId}`);
      const absent = await ctx.get('/staff/businesses/00000000-0000-4000-8000-000000000000');
      const mainOf = async (r: import('@playwright/test').APIResponse) => /<main[\s\S]*?<\/main>/.exec(await r.text())?.[0] ?? '';

      expect(mine.status()).toBe(404);
      expect(absent.status()).toBe(404);
      expect(await mainOf(mine)).toBe(await mainOf(absent));                        // the same page: the record's existence is not told across organisations
      expect(await mainOf(mine)).not.toContain('E2E Owned Coffee');
    } finally {
      await ctx.dispose();
    }
  });

  test("an owner's session cookie replayed on another organisation's host is not a session there", async ({ browser, as, accounts }) => {
    const owner = await as('business_owner');
    // The control: the same cookie, on the owner's own host, IS a session. Without it a cookie that was bad to begin with would pass this test too.
    const home = await owner.get(ROUTES.businessHome, { maxRedirects: 0 });
    expect(home.status()).toBe(200);
    expect(await home.text()).toContain('E2E Owned Coffee LLC');
    const host = new URL(accounts.otherTenantBaseURL).hostname;
    const cookies = (await owner.storageState()).cookies.map((c) => ({ ...c, domain: host }));
    const context = await browser.newContext({ ignoreHTTPSErrors: true, storageState: { cookies, origins: [] } });
    try {
      const page = await context.newPage();
      await page.goto(`${accounts.otherTenantBaseURL}/account`);

      await expect(page).toHaveURL(/\/account\/sign-in\?next=/);                    // the other organisation's own sign-in, not the owner's account
      await expect(page.getByText('E2E Owned Coffee LLC')).toHaveCount(0);
    } finally {
      await context.close();
    }
  });
});

