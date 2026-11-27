import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInStaffUI } from '../helpers.ts';
import { queryRows } from '../../lib/db.ts';

test.describe(`${FLOWS.F3.id}: ${FLOWS.F3.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F3.surfaces));

  test('a password alone does not reach the console: the TOTP step is mandatory', async ({ page, accounts, a11y }) => {
    const c = accounts.staff.staff_viewer;
    await page.goto(ROUTES.staffSignIn);
    await page.getByLabel(/^email/i).fill(c.email);
    await page.getByLabel(/^password/i).fill(c.password);
    await page.getByRole('button', { name: /sign in|log in|continue/i }).click();
    await expect(page.getByLabel(/code/i)).toBeVisible();
    await a11y('mfa step');

    await page.goto(ROUTES.staffQueue); // skipping the code must not work
    await expect(page).not.toHaveURL(new RegExp(`${ROUTES.staffQueue}$`));

    await page.goto(ROUTES.staffSignIn);
    await page.getByLabel(/^email/i).fill(c.email);
    await page.getByLabel(/^password/i).fill(c.password);
    await page.getByRole('button', { name: /sign in|log in|continue/i }).click();
    await page.getByLabel(/code/i).fill('000000');
    await page.getByRole('button', { name: /verify|continue|sign in/i }).click();
    await expect(page.getByRole('alert')).toBeVisible();
    await a11y('wrong code');
  });

  test('a reviewer asks for more information and the decision is audited with before and after', async ({ page, accounts, a11y }) => {
    const id = accounts.records.submissionId;
    await signInStaffUI(page, accounts.staff.staff_reviewer);
    await page.goto(ROUTES.staffQueue);
    await expect(page.getByRole('table')).toBeVisible();
    await a11y('review queue');

    const started = new Date();
    await page.goto(ROUTES.staffSubmission(id));
    await page.getByRole('button', { name: /request (more )?information|needs info/i }).click();
    await page.getByLabel(/note|message/i).fill('Please attach a current certificate of insurance.');
    await page.getByRole('button', { name: /send|save|confirm/i }).click();
    // Wait for the OUTCOME, not for a live region that exists from the first paint: the audit row is written when the decision's request is
    // answered, and a status element that is always there said "visible" before that, so the read below raced the write.
    await expect(page.locator('#announce')).toContainText(/Decision recorded/i);

    const rows = queryRows<{ action: string; before: { status?: string }; after: { status?: string } }>(
      `select action, before, after from audit_event where entity_id = '${id}' and created_at >= '${started.toISOString()}' order by id`,
    );
    const change = rows.find((r) => r.after?.status === 'needs_info');
    expect(change, JSON.stringify(rows)).toBeTruthy();
    expect(change!.before?.status).not.toBe('needs_info');
  });

  test('a viewer can read a submission but has no decision controls', async ({ page, accounts }) => {
    await signInStaffUI(page, accounts.staff.staff_viewer);
    await page.goto(ROUTES.staffSubmission(accounts.records.submissionId));
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
    await expect(page.getByRole('button', { name: /accept|decline|request (more )?information/i })).toHaveCount(0);
  });

  test('a staff read of a business record writes a business.read audit row', async ({ as, accounts }) => {
    const id = accounts.records.anyBusinessId;
    const count = () =>
      Number(queryRows<{ n: number }>(`select count(*)::int n from audit_event where action = 'business.read' and entity_id = '${id}'`)[0]!.n);
    const before = count();
    const res = await (await as('staff_viewer')).get(`/api/staff/businesses/${id}`);
    expect(res.status()).toBe(200);
    expect(count()).toBe(before + 1);
  });
});
