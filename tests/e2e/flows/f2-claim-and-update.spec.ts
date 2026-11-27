import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInBusinessUI, signInStaffUI } from '../helpers.ts';
import { firstLink, waitForMailTo } from '../../lib/outbox.ts';

/**
 * F2: claim a record, then update it. Merges the earlier F4 (claim) and F5 (self-service) specs.
 * The claim consumes accounts.records.unclaimedBusinessId. The environment must reset that
 * record to unclaimed before each run (OPEN-ISSUES.md, "fixture reset").
 */
test.describe(`${FLOWS.F2.id}: ${FLOWS.F2.title}`, () => {
  // Each block requires only what it uses, so the self-service tests do not skip for a missing mail sink.
  const CLAIM = ['api:staff-claim-invite', 'api:business-claim', 'api:business-records', 'ui:staff-console', 'ui:business-claim', 'env:accounts', 'env:outbox'] as const;
  const SELF_SERVICE = ['api:business-auth', 'api:business-records', 'ui:business-portal', 'env:accounts'] as const;

  test.describe('claim', () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require(CLAIM));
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

  test.describe('update', () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require(SELF_SERVICE));
    test('an owner sees their business and its submission history', async ({ page, accounts, as, a11y }) => {
      const me = (await (await (await as('business_owner')).get('/api/business/me')).json()) as {
        businesses: { id: string; legal_name: string }[];
      };
      await signInBusinessUI(page, accounts.business.business_owner);
      await expect(page).toHaveURL(new RegExp(ROUTES.businessHome));
      for (const b of me.businesses) await expect(page.getByText(b.legal_name)).toBeVisible();
      await expect(page.getByRole('heading', { name: /applications|submissions|history/i })).toBeVisible();
      await a11y('business home');
    });

    test('an owner updates contact details and the change persists', async ({ page, accounts, a11y }) => {
      const phone = `(949) 555-01${String(Date.now() % 100).padStart(2, '0')}`;
      await signInBusinessUI(page, accounts.business.business_owner);
      await page.getByRole('link', { name: /edit|update|manage/i }).first().click();
      await page.getByLabel(/^phone/i).fill(phone);
      await page.getByRole('button', { name: /save/i }).click();
      await expect(page.getByRole('status')).toContainText(/saved|updated/i);
      await a11y('saved');
      await page.reload();
      await expect(page.getByLabel(/^phone/i)).toHaveValue(phone);
    });

    test('sending a protected field is a visible 400, and nothing changes', async ({ as, accounts }) => {
      const owner = await as('business_owner');
      const id = accounts.records.ownedBusinessId;
      const before = await (await owner.get(`/api/business/records/${id}`)).json();
      for (const field of ['status', 'source', 'account_id', 'tenant_id']) {
        const res = await owner.patch(`/api/business/records/${id}`, { data: { [field]: 'x' } });
        expect(res.status(), field).toBe(400);
      }
      expect(await (await owner.get(`/api/business/records/${id}`)).json()).toEqual(before);
    });

    test('sign-in failure reads the same for an unknown account and a wrong password', async ({ page, accounts }) => {
      const attempt = async (email: string) => {
        await signInBusinessUI(page, { email, password: 'definitely-wrong-1' });
        return (await page.getByRole('alert').textContent())?.trim();
      };
      const unknown = await attempt(`nobody-${Date.now()}@portico-e2e.example`);
      const wrong = await attempt(accounts.business.business_other.email);
      expect(unknown).toBeTruthy();
      expect(wrong).toBe(unknown);
    });
  });
});
