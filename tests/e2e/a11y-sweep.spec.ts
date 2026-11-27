import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { readFormDefinitions } from '../lib/forms.ts';
import { REPO_ROOT } from '../lib/paths.ts';
import type { SurfaceId } from '../fixtures/surfaces.ts';

/**
 * Every page reachable without signing in: axe (via the page fixture), plus the
 * two things axe cannot see: keyboard operability (2.1.1) and reflow (1.4.10).
 */
const forms = readFormDefinitions(readFileSync(join(REPO_ROOT, 'db/seed/001_lakeforest.sql'), 'utf8'));
const PAGES: { name: string; path: string; surface: SurfaceId; primary: RegExp; role?: 'button' | 'link' }[] = [
  ...forms.map((f) => ({ name: `form ${f.key}`, path: ROUTES.publicForm(f.key), surface: 'ui:public-form' as const, primary: /submit|register|certify/i })),
  { name: 'business sign-in', path: ROUTES.businessSignIn, surface: 'ui:business-portal', primary: /sign in|log in/i },
  // No token: the page says the link is not valid and offers sign-in, a link (there is nothing to submit).
  { name: 'claim landing', path: ROUTES.businessClaimBase, surface: 'ui:business-claim', primary: /sign in/i, role: 'link' },
  { name: 'staff sign-in', path: ROUTES.staffSignIn, surface: 'ui:staff-console', primary: /sign in|log in|continue/i },
];

for (const p of PAGES) {
  test.describe(`a11y: ${p.name}`, () => {
    test.beforeEach(async ({ surfaces }) => surfaces.require([p.surface]));

    test('no serious or critical axe violations, one h1, a main landmark', async ({ page }) => {
      await page.goto(p.path);
      await expect(page.getByRole('heading', { level: 1 })).toHaveCount(1);
      await expect(page.getByRole('main')).toHaveCount(1);
    });

    test('the primary action is reachable by keyboard alone with a visible focus', async ({ page }) => {
      await page.goto(p.path);
      const target = page.getByRole(p.role ?? 'button', { name: p.primary }).first();
      let reached = false;
      for (let i = 0; i < 80 && !reached; i++) {
        await page.keyboard.press('Tab');
        reached = await target.evaluate((el) => el === document.activeElement).catch(() => false);
      }
      expect(reached, 'Tab order reaches the primary action').toBe(true);
      const outline = await target.evaluate((el) => {
        const s = getComputedStyle(el);
        return s.outlineStyle !== 'none' && parseFloat(s.outlineWidth) > 0 ? 'outline' : s.boxShadow !== 'none' ? 'shadow' : 'none';
      });
      expect(outline, 'focus indicator visible (2.4.7)').not.toBe('none');
    });

    test('reflows at 320 CSS px without horizontal scrolling', async ({ page }) => {
      await page.setViewportSize({ width: 320, height: 640 });
      await page.goto(p.path);
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      expect(overflow).toBeLessThanOrEqual(0);
    });
  });
}
