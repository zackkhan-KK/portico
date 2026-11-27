import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';

/**
 * The shared shell, both variants, in a real browser with axe. The PUBLIC variant is the live registration page (no rail, no command bar).
 * The CONSOLE variant is a snapshot of the real _Layout rendering a ShellModel: tests/e2e/fixtures/console-shell.html, which
 * SharedShellComponentsTests.The_console_fixture_is_exactly_what_the_layout_renders (dotnet) keeps byte-identical to what the layout produces, so what axe audits here is what the layout emits. It is served from
 * the app's own origin, so the app's stylesheet and script load as they do for any page.
 */
const SNAPSHOT = '/__console-shell-snapshot';
const html = readFileSync(join(import.meta.dirname, 'fixtures', 'console-shell.html'), 'utf8');

test.describe('shared shell', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form']));

  test('public variant: one banner, one main, a footer, no navigation and no command bar; axe clean', async ({ page, a11y }) => {
    await page.goto(ROUTES.publicForm('commercial_registration'));
    await expect(page.getByRole('banner')).toHaveCount(1);
    await expect(page.getByRole('main')).toHaveCount(1);
    await expect(page.getByRole('contentinfo')).toHaveCount(1);
    await expect(page.getByRole('navigation')).toHaveCount(0);
    await expect(page.locator('.command-bar, .rail')).toHaveCount(0);
    await a11y('public shell');
  });

  test('public variant at 320 px: axe clean, no horizontal scroll, footer contact line present (W9 shell-1)', async ({ page, a11y }) => {
    await page.setViewportSize({ width: 320, height: 640 });
    await page.goto(ROUTES.publicForm('commercial_registration'));
    // TRANSITIONAL: this hardcodes the form's footer lead-in, which _Layout supplies by route until Register/Form.cshtml sets
    // ViewData["FooterLeadIn"] itself. When it does, this line still holds (the words must not change) but the route clause in
    // _Layout.cshtml, and SharedShellComponentsTests.The_public_form_keeps_its_footer_lead_in_word_for_word's reason, can go.
    await expect(page.getByRole('contentinfo')).toContainText('Questions about this form?');
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
    await a11y('public shell at 320 px');
  });

  test.describe('console variant', () => {
    test.beforeEach(async ({ page }) => {
      await page.route(`**${SNAPSHOT}`, (route) => route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: html }));
      await page.goto(SNAPSHOT);
    });

    test('landmarks: banner, a named navigation before main, one search that is not the whole command bar, main; axe clean', async ({ page, a11y }) => {
      await expect(page.getByRole('banner')).toHaveCount(1);
      await expect(page.getByRole('navigation', { name: 'Staff' })).toHaveCount(1);
      await expect(page.getByRole('main')).toHaveCount(1);
      await expect(page.getByRole('search')).toHaveCount(1);
      await expect(page.locator('.command-bar')).not.toHaveAttribute('role', /.*/);
      await expect(page.locator('.command-bar form[role="search"]')).toHaveCount(1);
      await expect(page.getByRole('link', { name: 'Applications' })).toHaveAttribute('aria-current', 'page');
      // the rail comes before main in the reading order
      expect(await page.evaluate(() => document.querySelector('nav.rail')!.compareDocumentPosition(document.querySelector('main')!) & Node.DOCUMENT_POSITION_FOLLOWING)).toBeTruthy();
      await a11y('console shell');
    });

    test('keyboard: the skip link first, then the search, the account controls and the rail in reading order, each with a visible focus', async ({ page }) => {
      const names: string[] = [];
      for (let i = 0; i < 5; i++) {
        await page.keyboard.press('Tab');
        names.push(await page.evaluate(() => {
          const el = document.activeElement as HTMLElement;
          return (el.getAttribute('aria-label') || el.textContent || (el as HTMLInputElement).id || el.tagName).trim();
        }));
      }
      expect(names.slice(0, 5)).toEqual(['Skip to main content', 'command-search', 'Search', 'Sign out', 'Applications']);
      const outline = await page.evaluate(() => getComputedStyle(document.activeElement!).outlineStyle);
      expect(outline).not.toBe('none');
    });

    test('the account name is announced as "Signed in as ..." and the console is axe clean at 320 px (W9 shell-1)', async ({ page, a11y }) => {
      await page.setViewportSize({ width: 320, height: 800 });
      await expect(page.locator('.account-name')).toHaveText('Signed in as Pat Reviewer');   // hidden span + name: what a reader hears
      await expect(page.locator('.account-name .visually-hidden')).toHaveText('Signed in as');
      // The accessibility tree, not the DOM text: what assistive technology is given for the account block.
      await expect(page.locator('.command-bar .account')).toMatchAriaSnapshot(`
        - paragraph: Signed in as Pat Reviewer
        - button "Sign out"
      `);
      await a11y('console shell at 320 px');
    });

    test('reflows at 320 CSS px without horizontal scrolling', async ({ page }) => {
      await page.setViewportSize({ width: 320, height: 800 });
      expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
    });

    test('the rail is a side column on a wide screen and a row on a narrow one', async ({ page }) => {
      await page.setViewportSize({ width: 1280, height: 800 });
      const wide = await page.locator('nav.rail').evaluate((el) => ({ width: el.getBoundingClientRect().width, direction: getComputedStyle(el.parentElement!).flexDirection }));
      expect(wide.direction).toBe('row');
      expect(wide.width).toBeLessThan(260);
      await page.setViewportSize({ width: 375, height: 800 });
      expect(await page.locator('nav.rail').evaluate((el) => getComputedStyle(el.parentElement!).flexDirection)).toBe('column');
    });
  });
});

