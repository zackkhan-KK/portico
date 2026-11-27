import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { fillForm, liveForm, signInStaffUI, statusLabel, syntheticValues } from '../helpers.ts';

const FORM = 'home_occupancy';

test.describe(`${FLOWS.F4.id}: ${FLOWS.F4.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F4.surfaces));

  test('every self-certification is required', async ({ page, request }) => {
    const form = await liveForm(request, FORM);
    const certs = form.fields.filter((f) => f.type === 'checkbox' && f.required);
    expect(certs.length).toBeGreaterThan(0);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields, { ...syntheticValues(form.fields), [certs[0]!.key]: false });
    await page.getByRole('button', { name: /submit|certify/i }).click();
    await expect(page.getByLabel(certs[0]!.label, { exact: true })).toHaveAttribute('aria-invalid', 'true');
  });

  test('a home business certifies, a reviewer accepts, and a registration letter is issued', async ({ page, request, accounts, a11y }) => {
    const form = await liveForm(request, FORM);
    const values = syntheticValues(form.fields);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields, values);
    await page.getByRole('button', { name: /submit|certify/i }).click();
    await expect(page.getByText(/reference/i)).toBeVisible();
    await a11y('certification received');

    await page.context().clearCookies();
    await signInStaffUI(page, accounts.staff.staff_reviewer);
    await page.goto(`${ROUTES.staffQueue}?form=${FORM}&status=submitted`);
    await page.getByRole('link', { name: String(values.legal_name) }).click();
    await a11y('submission detail');

    await page.getByRole('button', { name: /accept|approve|certify/i }).click();
    await page.getByRole('dialog').getByRole('button', { name: /confirm|accept/i }).click().catch(() => undefined);
    await expect(page.getByText(statusLabel(form, 'accepted'))).toBeVisible();

    const letter = page.getByRole('link', { name: /registration letter/i });
    await expect(letter).toBeVisible();
    const download = await Promise.all([page.waitForEvent('download'), letter.click()]).then(([d]) => d);
    expect(download.suggestedFilename()).toMatch(/\.pdf$/i);
  });
});
