import { expect, type Page } from '@playwright/test';
import { test } from '../fixtures/test.ts';
import { assertNoBlockingViolations, settleAnimations } from '../fixtures/a11y.ts';

/**
 * The axe gate must not sample a colour transition halfway. A button that goes from disabled to primary (staff.js re-enables it
 * after a wrong-code response; portico.css gives .button a 120 ms colour transition) is, for a moment, a blend of two passing
 * states, and the blend can fail color-contrast: trial 9fa0678d saw 2.05:1 on `.actions > button[type=submit]`.
 *
 * These pages make that moment deterministic. Black on white goes to white on black: both ends pass, and every blend from about
 * 28% to 72% of the way fails. The page starts the transition, then moves its clock to 40% with `currentTime` (about 2:1), so the
 * gate arrives with seconds of a failing blend still to run. Not 50%: there foreground and background are identical, and axe calls
 * a 1:1 pair "needs review" (incomplete), not a violation, which would make the red proof pass for the wrong reason.
 */
const DURATION_MS = 5000;
const MID_BLEND_MS = DURATION_MS * 0.4;

const html = (css: string, body: string) =>
  `<!doctype html><html lang="en"><head><title>Settle self-test</title><style>${css}</style></head>` +
  `<body><main><h1>Settle</h1>${body}</main></body></html>`;

const BUTTON_CSS = `
button { font: inherit; padding: .6rem 1.5rem; border: 2px solid #000;
  transition: background-color ${DURATION_MS}ms linear, color ${DURATION_MS}ms linear; }
button.off { color: #000; background: #fff; }
button.on  { color: #fff; background: #000; }`;

const BUTTON = '<button id="b" class="off" type="button">Save</button>';

/** Starts the button's transition and moves it into the failing blend. Returns what is running, so a test cannot pass vacuously. */
async function startInBlend(p: Page): Promise<string[]> {
  const states = await p.evaluate((at) => {
    document.getElementById('b')!.className = 'on';
    const running = document.getAnimations(); // flushes style, so the transitions exist now
    for (const a of running) a.currentTime = at;
    return running.map((a) => a.playState);
  }, MID_BLEND_MS);
  expect(states, 'precondition: a transition is in flight').toContain('running');
  return states;
}

test.describe('the axe gate waits for animations to finish', () => {
  test('a colour transition in flight when the gate runs does not fail it', async ({ page: p }) => {
    await p.setContent(html(BUTTON_CSS, BUTTON));
    await startInBlend(p);
    await assertNoBlockingViolations(p, 'transition in flight');
    // It really waited: the end state is on screen and passes.
    expect(await p.evaluate(() => getComputedStyle(document.getElementById('b')!).backgroundColor)).toBe('rgb(0, 0, 0)');
  });

  test('control: a transition frozen halfway is audited as it stands, and fails', async ({ page: p }) => {
    await p.setContent(html(BUTTON_CSS, BUTTON));
    await startInBlend(p);
    await p.evaluate(() => document.getAnimations().forEach((a) => a.pause()));
    // A paused animation never finishes, so the gate cannot wait for it: it reports what is on screen.
    await expect(assertNoBlockingViolations(p, 'frozen')).rejects.toThrow(/color-contrast.*serious/s);
  });

  test('a transition that a finished transition starts is waited for too', async ({ page: p }) => {
    // border-color is a short step; when it ends, the page starts the failing colour transition from that event's handler.
    const css = BUTTON_CSS.replace('transition:', 'transition: border-color 150ms linear,');
    await p.setContent(html(css + 'button.step { border-color: #333; }', BUTTON));
    await p.evaluate((at) => {
      const b = document.getElementById('b')!;
      // transitionend names the longhands (border-top-color, ...), so listen for the first one and chain once.
      b.addEventListener(
        'transitionend',
        () => {
          b.className = 'on';
          document.getAnimations().forEach((a) => (a.currentTime = at));
        },
        { once: true },
      );
      b.className = 'off step';
    }, MID_BLEND_MS);
    await assertNoBlockingViolations(p, 'chained transition');
    expect(await p.evaluate(() => getComputedStyle(document.getElementById('b')!).backgroundColor)).toBe('rgb(0, 0, 0)');
  });

  test('an animation that does not finish in time fails loudly, naming it', async ({ page: p }) => {
    await p.setContent(
      html('@keyframes slide { from { opacity: .99 } to { opacity: 1 } } .s { animation: slide 10s linear; }', '<p class="s">Working</p>'),
    );
    await expect(settleAnimations(p, 300)).rejects.toThrow(/still running after 300 ms.*slide/s);
  });

  test('an animation that never ends is not waited for', async ({ page: p }) => {
    await p.setContent(
      html('@keyframes spin { to { transform: rotate(360deg) } } .s { display: inline-block; animation: spin 1s linear infinite; }', '<p><span class="s" aria-hidden="true">*</span> Loading</p>'),
    );
    const started = Date.now();
    await assertNoBlockingViolations(p, 'infinite');
    expect(Date.now() - started, 'did not sit out the timeout').toBeLessThan(3000);
  });
});
