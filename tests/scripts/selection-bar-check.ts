// Cross-engine check of the queue's selected-row bar (W4.2 round 1, item 17): the bar is a left border on the
// row's first cell, and it must paint the same in Chromium, Firefox and WebKit (the engine Safari uses).
//
// Not a spec: the e2e project runs on Chromium only, so this is a script run against the served app by the rig:
//   E2E_COMMAND='node scripts/selection-bar-check.ts' tests/scripts/e2e-local.sh
// It signs in as the reviewer with the real API, opens the queue in each engine, selects the first row, and records
// the computed border of the selected cell and of an unselected one, the left-edge position (so the bar reserves its
// width and the text does not move when selection changes), and a screenshot per engine.
// Exit code 1 if any engine differs from what is required.
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { chromium, firefox, request, webkit } from '@playwright/test';
import { freshTotp } from '../lib/totp.ts';

const accounts = JSON.parse(readFileSync(process.env.PORTICO_TEST_ACCOUNTS!, 'utf8'));
const base = process.env.PORTICO_BASE_URL!;
const out = process.env.SELECTION_BAR_OUT ?? 'selection-bar-out';
mkdirSync(out, { recursive: true });

const creds = accounts.staff.staff_reviewer;
const api = await request.newContext({ baseURL: base, ignoreHTTPSErrors: true });
await api.post('/api/auth/staff/login', { data: { email: creds.email, password: creds.password } });
await api.post('/api/auth/staff/mfa/verify', { data: { code: await freshTotp(creds.totpSecret) } });
const { cookies } = await api.storageState();

const results: Record<string, unknown> = {};
let failed = false;

for (const [name, engine] of [['chromium', chromium], ['firefox', firefox], ['webkit', webkit]] as const) {
  try {
    // Playwright wants specific Firefox and WebKit builds; where the machine has older ones, point at them:
    //   FIREFOX_EXECUTABLE=/path/to/firefox WEBKIT_EXECUTABLE=/path/to/pw_run.sh
    const executablePath = { chromium: undefined, firefox: process.env.FIREFOX_EXECUTABLE, webkit: process.env.WEBKIT_EXECUTABLE }[name];
    const browser = await engine.launch({ executablePath });
    const context = await browser.newContext({ baseURL: base, ignoreHTTPSErrors: true, viewport: { width: 1280, height: 800 }, acceptDownloads: false });
    await context.addCookies(cookies);
    const page = await context.newPage();
    await page.goto('/staff/submissions');
    const links = page.locator('a.row-link');
    await links.nth(1).waitFor({ timeout: 15_000 });
    const before = await page.evaluate(() => {
      const unselected = document.querySelectorAll('tbody tr')[1]!.querySelector('th')!;
      return { left: unselected.getBoundingClientRect().left, text: unselected.querySelector('a')!.getBoundingClientRect().left };
    });
    await links.first().click();
    await page.locator('tr.is-selected').waitFor();
    const m = await page.evaluate(() => {
      const row = document.querySelector('tr.is-selected')!;
      const cell = row.querySelector('th')!;
      const other = document.querySelectorAll('tbody tr:not(.is-selected)')[0]!.querySelector('th')!;
      const s = getComputedStyle(cell);
      const o = getComputedStyle(other);
      return {
        selected: { width: s.borderLeftWidth, style: s.borderLeftStyle, color: s.borderLeftColor, ariaCurrent: row.querySelector('a')!.getAttribute('aria-current'), underline: getComputedStyle(row.querySelector('a')!).textDecorationLine },
        unselected: { width: o.borderLeftWidth, style: o.borderLeftStyle, color: o.borderLeftColor },
        textLeft: row.querySelector('a')!.getBoundingClientRect().left,
      };
    });
    await page.screenshot({ path: `${out}/selection-bar-${name}.png`, clip: { x: 0, y: 0, width: 760, height: 520 } });
    const ok =
      m.selected.width === '4px' && m.selected.style === 'solid' && m.selected.color !== m.unselected.color &&
      m.selected.ariaCurrent === 'true' && m.selected.underline.includes('underline') &&
      m.unselected.width === '4px' &&                                  // the width is reserved on every row
      Math.abs(m.textLeft - before.text) < 0.5;                        // so selecting a row moves no text
    results[name] = { ok, version: browser.version(), ...m, textLeftBefore: before.text };
    if (!ok) failed = true;
    await browser.close();
  } catch (error) {
    failed = true;
    results[name] = { ok: false, error: String(error).split('\n')[0] };
  }
}

writeFileSync(`${out}/selection-bar.json`, JSON.stringify(results, null, 2));
console.log(JSON.stringify(results, null, 2));
process.exit(failed ? 1 : 0);
