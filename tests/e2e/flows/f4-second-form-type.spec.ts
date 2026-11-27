import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { fillForm, liveForm, signInStaffUI, statusLabel, syntheticValues } from '../helpers.ts';

const FORM = 'home_occupancy';

// The public half of F4 (render and submit, no form-specific code) needs only these. The review
// half needs the staff console, which W4 builds.
const PUBLIC_HALF = ['api:public-forms', 'ui:public-form'] as const;

test.describe(`${FLOWS.F4.id}: ${FLOWS.F4.title}`, () => {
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

  // The staff half: the console and the decision (W4). Its own block, so the surfaces are required BEFORE the
  // `accounts` fixture is built (that fixture throws when no accounts file is configured, which would fail the test instead of skipping it).
  test.describe('review half (waits on W4)', () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F4.surfaces));
    test('a home business certifies, a reviewer accepts, and the application shows the certified status of its form', async ({ page, request, accounts, a11y }) => {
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
  
      // The action: the decision button, then the confirm button inside the decision dialog. No swallowed errors: a click that
      // cannot happen is a failure. (The status word also sits in the Status filter's <option> and in the dialog's own hint
      // "The application will be marked ...", so the page-wide getByText matched three elements.)
      await page.getByRole('button', { name: /^(accept|approve|certify)/i }).click();
      await page.getByRole('dialog').getByRole('button', { name: /confirm/i }).click();
      // The result: the status badge in the detail pane, nowhere else on the page.
      const detail = page.getByRole('region', { name: /application details/i });
      await expect(detail.getByText(statusLabel(form, 'accepted'), { exact: true })).toBeVisible();

      // The registration letter is NOT asserted. The charter's six flows say "the second form type with no form-specific code", and no branch has a letter
      // endpoint or link (tests/OPEN-ISSUES.md item 11: home_occupancy.on_accepted.generate_document exists as data only). Out of the six flows: not built, not tested.
    });
  });
});
