import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInBusinessUI } from '../helpers.ts';

test.describe(`${FLOWS.F5.id}: ${FLOWS.F5.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F5.surfaces));

  test('an owner sees their business and its submission history', async ({ page, accounts, as, a11y }) => {
    const me = (await (await (await as('business_owner')).get('/api/business/me')).json()) as {
      businesses: { id: string; legal_name: string }[];
    };
    await signInBusinessUI(page, accounts.business.business_owner);
    await expect(page).toHaveURL(new RegExp(ROUTES.businessHome));
    for (const b of me.businesses) await expect(page.getByText(b.legal_name)).toBeVisible();
    await expect(page.getByRole('heading', { name: /submissions|history/i })).toBeVisible();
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
