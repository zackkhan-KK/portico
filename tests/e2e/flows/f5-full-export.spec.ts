import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInStaffUI } from '../helpers.ts';
import { queryRows } from '../../lib/db.ts';
import { readFile } from 'node:fs/promises';
import { csvRecords } from '../../lib/csv.ts';

test.describe(`${FLOWS.F5.id}: ${FLOWS.F5.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F5.surfaces));

  test('an admin exports every business as CSV, UTF-8 with BOM, and the rows reconcile to the database', async ({ page, accounts, a11y }) => {
    test.setTimeout(180_000);
    await signInStaffUI(page, accounts.staff.staff_admin);
    // Reached the way a person reaches it: the rail link on the page they land on after signing in, not by typing the address.
    const rail = page.getByRole('navigation', { name: 'Staff' });
    await rail.getByRole('link', { name: 'Data export' }).click();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffExports}$`));
    await expect(rail.getByRole('link', { name: 'Data export' }), 'the rail marks where you are').toHaveAttribute('aria-current', 'page');
    // The request is always the one full export, so nobody is asked a question with a single answer (W9 surface-export E2, W3.3a): no dropdowns.
    await expect(page.getByRole('combobox'), 'no dead one-option dropdowns on the request form').toHaveCount(0);
    await page.getByRole('button', { name: /request|start|export/i }).click();
    await expect(page.getByRole('status')).toContainText(/queued|requested|preparing/i);
    await a11y('export queued');

    const link = page.getByRole('link', { name: 'Download export (ZIP)' }).first();   // the label says what the download is: one ZIP
    await expect(async () => {
      await page.reload();
      await expect(link).toBeVisible({ timeout: 1_000 });
    }).toPass({ timeout: 150_000, intervals: [2_000, 5_000] });

    const download = await Promise.all([page.waitForEvent('download'), link.click()]).then(([d]) => d);
    const bytes = await readFile((await download.path())!);
    expect([...bytes.subarray(0, 3)], 'UTF-8 BOM so Excel renders accents').toEqual([0xef, 0xbb, 0xbf]);
    const records = csvRecords(bytes.toString('utf8'));
    expect(records[0]).toContain('legal_name');

    const tenantCount = queryRows<{ n: number }>(
      `select count(*)::int n from business b join tenant t on t.id = b.tenant_id where t.slug = 'lakeforest'`,
    )[0]!.n;
    expect(records.length - 1, 'no row cap: every business is exported').toBe(tenantCount);
  });

  test('viewers and reviewers are not offered the export', async ({ page, accounts }) => {
    for (const role of ['staff_viewer', 'staff_reviewer'] as const) {
      await page.context().clearCookies();
      await signInStaffUI(page, accounts.staff[role]);
      await page.goto(ROUTES.staffExports);
      await expect(page.getByRole('button', { name: /request|start|export/i }), role).toHaveCount(0);
    }
  });
});
