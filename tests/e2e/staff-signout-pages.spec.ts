import { test, expect } from '../fixtures/test.ts';
import { signIn } from '../fixtures/sessions.ts';
import type { Role } from '../authz/matrix.ts';
import type { SurfaceId } from '../fixtures/surfaces.ts';
import { ROUTES } from './routes.ts';

/**
 * W3.2 round 1, item 6: Sign out works on EVERY staff page. It lived in the queue's script, so on a business record or the data export page the
 * button was drawn and did nothing. Each test signs in on its own session (a logout revokes the session for good, so it must not borrow the one
 * the other specs share) and uses a different role, so no two share a TOTP secret inside one window.
 */
const PAGES: { name: string; role: Role; path: (a: { records: { anyBusinessId: string } }) => string; also?: SurfaceId[] }[] = [
  { name: 'the review queue', role: 'staff_viewer', path: () => ROUTES.staffQueue },
  { name: 'a business record', role: 'staff_reviewer', path: (a) => ROUTES.staffBusiness(a.records.anyBusinessId) },
  { name: 'the data export page', role: 'staff_admin', path: () => ROUTES.staffExports, also: ['ui:staff-exports'] },
];

test.describe('sign out from every staff page', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:staff-console', 'api:staff-businesses', 'env:accounts']));

  for (const p of PAGES) {
    test(`${p.name}: Sign out ends the session on the server and returns to sign-in`, async ({ page, context, request, baseURL, accounts, surfaces }) => {
      test.setTimeout(90_000);                                  // its own sign-in may wait for the next TOTP window
      if (p.also) await surfaces.require(p.also);
      const own = await signIn(p.role, baseURL!, accounts);
      const cookies = (await own.storageState()).cookies;
      await own.dispose();
      await context.addCookies(cookies);
      const header = cookies.map((c) => `${c.name}=${c.value}`).join('; ');

      await page.goto(p.path(accounts));
      await page.getByRole('button', { name: 'Sign out' }).click();

      await expect(page).toHaveURL(/\/staff\/sign-in/);
      expect((await request.get('/api/staff/submissions', { headers: { cookie: header } })).status()).toBe(401);   // the old cookie is dead, not just forgotten
    });
  }

  test('a sign-out that fails on a business record says so beside the button, takes focus, and leaves the reader signed in', async ({ page, context, baseURL, accounts }) => {
    test.setTimeout(90_000);
    const own = await signIn('staff_viewer', baseURL!, accounts);
    await context.addCookies((await own.storageState()).cookies);
    await own.dispose();
    await page.route('**/api/auth/staff/logout', (route) => route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":{"code":"server_error"}}' }));
    await page.goto(ROUTES.staffBusiness(accounts.records.anyBusinessId));

    await page.getByRole('button', { name: 'Sign out' }).click();

    const alert = page.locator('#signout-alert').getByRole('alert');
    await expect(alert).toContainText("We couldn't sign you out. You are still signed in.");
    await expect(alert).toBeFocused();
    await expect(page.getByRole('button', { name: 'Sign out' })).not.toHaveAttribute('aria-disabled', 'true');
    await expect(page).toHaveURL(new RegExp(ROUTES.staffBusiness(accounts.records.anyBusinessId)));
  });
});
