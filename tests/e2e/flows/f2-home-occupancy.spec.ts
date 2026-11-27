import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { fillForm, liveForm, signInStaffUI, statusLabel, syntheticValues } from '../helpers.ts';

const FORM = 'home_occupancy';

// The public half of F2 (render and submit, no form-specific code) needs only these. The review
// half needs the staff console, which W4 builds.
const PUBLIC_HALF = ['api:public-forms', 'ui:public-form'] as const;

test.describe(`${FLOWS.F2.id}: ${FLOWS.F2.title}`, () => {
  test('every self-certification is required', async ({ page, request, surfaces }) => {
    await surfaces.require(PUBLIC_HALF);
    const form = await liveForm(request, FORM);
    const certs = form.fields.filter((f) => f.type === 'checkbox' && f.required);
    expect(certs.length).toBeGreaterThan(0);
    await page.goto(ROUTES.publicForm(FORM));
    await fillForm(page, form.fields, { ...syntheticValues(form.fields), [certs[0]!.key]: false });
    await page.getByRole('button', { name: /submit|certify/i }).click();
    await expect(page.getByLabel(certs[0]!.label, { exact: true })).toHaveAttribute('aria-invalid', 'true');
  });

  test('the second form type renders and submits with no form-specific code', async ({ page, request, a11y, surfaces }) => {
    await surfaces.require(PUBLIC_HALF);
    const form = await liveForm(request, FORM);
    await page.goto(ROUTES.publicForm(FORM));
    await expect(page.getByRole('heading', { level: 1 })).toContainText(form.title);
    for (const f of form.fields) await expect(page.getByLabel(f.label, { exact: true }), f.key).toBeVisible();
    await a11y('home occupancy form');

    await fillForm(page, form.fields, syntheticValues(form.fields));
    await page.getByRole('button', { name: /submit|certify/i }).click();
    await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
    await expect(page.getByText(/reference/i)).toContainText(/[A-Z0-9][A-Z0-9-]{5,}/);
    await a11y('certification received');
  });

  // PENDING W4: the staff console, the decision, and the registration letter.
  // The staff half uses the `accounts` fixture, which throws unless env:accounts was probed first. A fixture
  // requested by a test is built BEFORE the test body, so the probe must run in beforeEach (hooks run first):
  // when it is missing the test then SKIPS (or fails under strict) instead of erroring about the fixture.
  test.describe('staff half', () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F2.surfaces));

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
});
