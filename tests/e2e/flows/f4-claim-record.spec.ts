import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInStaffUI } from '../helpers.ts';
import { firstLink, waitForMailTo } from '../../lib/mailpit.ts';

/**
 * Consumes accounts.records.unclaimedBusinessId. The environment must reset that
 * record to unclaimed before each run (OPEN-ISSUES.md, "fixture reset").
 */
test.describe(`${FLOWS.F4.id}: ${FLOWS.F4.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F4.surfaces));
  test.describe.configure({ mode: 'serial' });

  let claimUrl = '';

  test('staff invites, the owner confirms the business, sets a password, and sees the record', async ({ page, accounts, as, a11y }) => {
    const id = accounts.records.unclaimedBusinessId;
    const record = (await (await (await as('staff_admin')).get(`/api/staff/businesses/${id}`)).json()) as {
      legal_name: string;
      contact_email: string;
    };

    const sent = new Date();
    await signInStaffUI(page, accounts.staff.staff_admin);
    await page.goto(ROUTES.staffBusiness(id));
    await page.getByRole('button', { name: /invite|send claim/i }).click();
    await expect(page.getByRole('status')).toContainText(/sent/i);
    await a11y('invite sent');

    const mail = await waitForMailTo(record.contact_email, sent);
    claimUrl = firstLink(mail.text, ROUTES.businessClaimBase);
    expect(mail.text).toContain(record.legal_name);

    await page.context().clearCookies();
    await page.goto(claimUrl);
    await expect(page.getByText(record.legal_name)).toBeVisible(); // confirm before binding
    await a11y('claim confirmation');
    const password = `E2e-${Date.now()}-claim!`;
    await page.getByLabel(/^(new )?password$/i).fill(password);
    await page.getByLabel(/confirm/i).fill(password);
    await page.getByRole('button', { name: /claim|create account|continue/i }).click();

    await expect(page).toHaveURL(new RegExp(ROUTES.businessHome));
    await expect(page.getByText(record.legal_name)).toBeVisible();
  });

  test('the claim link is single-use', async ({ page, request }) => {
    test.skip(!claimUrl, 'depends on the previous test producing a claim link');
    await page.goto(claimUrl);
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/expired|already used|no longer valid/i);
    const token = new URL(claimUrl).searchParams.get('token');
    expect((await request.post('/api/auth/business/claim/verify', { data: { token } })).status()).toBe(410);
  });
});
