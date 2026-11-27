import { test, expect } from '../../fixtures/test.ts';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInStaffUI } from '../helpers.ts';
import { queryRows } from '../../lib/db.ts';
import { readFile } from 'node:fs/promises';
import { csvRecords } from '../../lib/csv.ts';
import { unzip } from '../../lib/zip.ts';

test.describe(`${FLOWS.F6.id}: ${FLOWS.F6.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F6.surfaces));

  test('an admin exports every business and application as one ZIP of CSV files, UTF-8 with BOM, and the rows reconcile to the database', async ({ page, accounts, a11y }) => {
    test.setTimeout(180_000);
    await signInStaffUI(page, accounts.staff.staff_admin);
    await page.goto(ROUTES.staffExports);
    await page.getByLabel(/scope|what to export/i).selectOption({ label: 'Businesses' });
    await page.getByLabel(/format/i).selectOption({ label: 'CSV' });
    await page.getByRole('button', { name: /request|start|export/i }).click();
    await expect(page.getByRole('status')).toContainText(/queued|requested|preparing/i);
    await a11y('export queued');

    const link = page.getByRole('link', { name: /download/i }).first();
    await expect(async () => {
      await page.reload();
      await expect(link).toBeVisible({ timeout: 1_000 });
    }).toPass({ timeout: 150_000, intervals: [2_000, 5_000] });

    const download = await Promise.all([page.waitForEvent('download'), link.click()]).then(([d]) => d);
    // ONE ZIP (supervisor decision 8): businesses.csv, submissions.csv and manifest.csv, each UTF-8 with a BOM.
    const files = unzip(await readFile((await download.path())!));
    expect([...files.keys()].sort()).toEqual(['businesses.csv', 'manifest.csv', 'submissions.csv']);
    const rows = (name: string) => {
      const bytes = files.get(name)!;
      expect([...bytes.subarray(0, 3)], `${name}: UTF-8 BOM so Excel renders accents`).toEqual([0xef, 0xbb, 0xbf]);
      return csvRecords(bytes.subarray(3).toString('utf8'));
    };
    const businesses = rows('businesses.csv');
    const submissions = rows('submissions.csv');
    const manifest = rows('manifest.csv');
    expect(businesses[0]).toContain('legal_name');
    expect(businesses[0]).toContain('created_at_utc');                       // "UTC" is in the header names (decision 10)

    const count = (table: string) => queryRows<{ n: number }>(
      `select count(*)::int n from ${table} x join tenant t on t.id = x.tenant_id where t.slug = 'lakeforest'`,
    )[0]!.n;
    expect(businesses.length - 1, 'no row cap: every business is exported').toBe(count('business'));
    expect(submissions.length - 1, 'every application is exported').toBe(count('submission'));
    expect(manifest.slice(1).map((r) => [r[0], Number(r[1])]), 'the manifest carries the per-file counts (decision 9)')
      .toEqual([['businesses.csv', count('business')], ['submissions.csv', count('submission')]]);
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
