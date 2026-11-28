import { test, expect } from '../../fixtures/test.ts';
import type { Page } from '@playwright/test';
import { FLOWS } from '../flows.ts';
import { ROUTES } from '../routes.ts';
import { signInStaffUI } from '../helpers.ts';
import { queryRows } from '../../lib/db.ts';
import { readFile } from 'node:fs/promises';
import { csvRecords } from '../../lib/csv.ts';
import { unzip } from '../../lib/zip.ts';

/** The What you will get card (W9 surface-export E2, E9, 9b-3): what the download holds, for every role. Script off is pinned in dotnet (StaffBusinessExportPagesTests). */
async function expectContentsCard(page: Page, who: string) {
  const card = page.getByRole('region', { name: 'What you will get' });
  await expect(card, `${who}: the contents card`).toBeVisible();
  for (const words of ['businesses.csv', 'submissions.csv', 'manifest.csv', 'Not included', 'Keep it safe']) await expect(card, who).toContainText(words);
}

test.describe(`${FLOWS.F5.id}: ${FLOWS.F5.title}`, () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(FLOWS.F5.surfaces));

  test('an admin exports every business and application in one ZIP, each file UTF-8 with BOM, and the manifest reconciles to the database', async ({ page, accounts, a11y }) => {
    test.setTimeout(180_000);
    await signInStaffUI(page, accounts.staff.staff_admin);
    // Reached the way a person reaches it: the rail link on the page they land on after signing in, not by typing the address.
    const rail = page.getByRole('navigation', { name: 'Staff' });
    await rail.getByRole('link', { name: 'Data export' }).click();
    await expect(page).toHaveURL(new RegExp(`${ROUTES.staffExports}$`));
    await expect(rail.getByRole('link', { name: 'Data export' }), 'the rail marks where you are').toHaveAttribute('aria-current', 'page');
    // The request is always the one full export, so nobody is asked a question with a single answer (W9 surface-export E2, W3.3a): no dropdowns.
    await expect(page.getByRole('combobox'), 'no dead one-option dropdowns on the request form').toHaveCount(0);
    await expect(page.getByText(/^Format$/)).toHaveCount(0);
    await expectContentsCard(page, 'staff_admin');
    await page.getByRole('button', { name: /request|start|export/i }).click();
    await expect(page.getByRole('status')).toContainText(/queued|requested|preparing/i);
    await a11y('export queued');

    const link = page.getByRole('link', { name: 'Download export (ZIP)' }).first();   // the label says what the download is: one ZIP
    await expect(async () => {
      await page.reload();
      await expect(link).toBeVisible({ timeout: 1_000 });
    }).toPass({ timeout: 150_000, intervals: [2_000, 5_000] });

    const download = await Promise.all([page.waitForEvent('download'), link.click()]).then(([d]) => d);
    expect(download.suggestedFilename(), 'the server names the file, and it is a ZIP').toMatch(/^portico-export-[0-9a-f-]+\.zip$/);

    // ONE ZIP (supervisor decision 8) holding exactly businesses.csv, submissions.csv and manifest.csv (decision 9), each UTF-8 with a BOM.
    const files = unzip(await readFile((await download.path())!));
    expect([...files.keys()].sort(), 'the three files, and nothing else').toEqual(['businesses.csv', 'manifest.csv', 'submissions.csv']);
    const sheet = (name: string) => {
      const bytes = files.get(name)!;
      expect([...bytes.subarray(0, 3)], `${name}: UTF-8 BOM so Excel renders accents`).toEqual([0xef, 0xbb, 0xbf]);
      return csvRecords(bytes.subarray(3).toString('utf8'));
    };
    const businesses = sheet('businesses.csv');
    const submissions = sheet('submissions.csv');
    const manifest = sheet('manifest.csv');
    expect(businesses[0]).toContain('legal_name');
    expect(businesses[0], '"UTC" is in the date column names (decision 10)').toContain('created_at_utc');
    expect(submissions[0]).toContain('answers');
    expect(manifest[0]).toEqual(['file', 'rows', 'made_at_utc', 'note']);

    // Reconcile: no row cap, every record of this tenant and none of another's, and the manifest says the same counts as the files and the database.
    const count = (table: 'business' | 'submission') => queryRows<{ n: number }>(
      `select count(*)::int n from ${table} x join tenant t on t.id = x.tenant_id where t.slug = 'lakeforest'`,
    )[0]!.n;
    const nBusinesses = count('business');
    const nSubmissions = count('submission');
    expect(businesses.length - 1, 'no row cap: every business is exported').toBe(nBusinesses);
    expect(submissions.length - 1, 'every application is exported').toBe(nSubmissions);
    expect(manifest.slice(1).map((r) => [r[0], Number(r[1])]), 'the manifest carries the per-file counts (decision 9)')
      .toEqual([['businesses.csv', nBusinesses], ['submissions.csv', nSubmissions]]);
    // The row's "N records" is row_count, the total of both files (decision 9; 9b-9): a record is a business or an application, never a "row".
    const total = nBusinesses + nSubmissions;
    await expect(page.locator('#exports li').first()).toContainText(`${total} ${total === 1 ? 'record' : 'records'}`);
  });

  test('viewers and reviewers are not offered the export', async ({ page, accounts }) => {
    for (const role of ['staff_viewer', 'staff_reviewer'] as const) {
      await page.context().clearCookies();
      await signInStaffUI(page, accounts.staff[role]);
      await page.goto(ROUTES.staffExports);
      await expect(page.getByRole('button', { name: /request|start|export/i }), role).toHaveCount(0);
      await expectContentsCard(page, role);   // what an export holds is not a secret: everyone who can see the page reads it
    }
  });
});
