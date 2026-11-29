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
/** 40% of a transition: inside the failing band for every duration. */
const blendAt = (durationMs: number) => durationMs * 0.4;

const html = (css: string, body: string) =>
  `<!doctype html><html lang="en"><head><title>Settle self-test</title><style>${css}</style></head>` +
  `<body><main><h1>Settle</h1>${body}</main></body></html>`;

const buttonCss = (durationMs: number) => `
button { font: inherit; padding: .6rem 1.5rem; border: 2px solid #000;
  transition: background-color ${durationMs}ms linear, color ${durationMs}ms linear; }
button.off { color: #000; background: #fff; }
button.on  { color: #fff; background: #000; }
button.bad { color: #777; background: #888; }`;
const BUTTON_CSS = buttonCss(DURATION_MS);

const BUTTON = '<button id="b" class="off" type="button">Save</button>';

/**
 * Starts the button's transition to `end` and moves it into the failing blend. Returns what is running, so a test cannot pass vacuously.
 * Whatever the end state, the blend is not what the gate may judge: for `bad` the blend passes (it starts black on white), so only an
 * end state that is really audited can fail it.
 */
async function startInBlend(p: Page, end: 'on' | 'bad' = 'on'): Promise<string[]> {
  const states = await p.evaluate(([cls, at]) => {
    document.getElementById('b')!.className = cls as string;
    const running = document.getAnimations(); // flushes style, so the transitions exist now
    for (const a of running) a.currentTime = at as number;
    return running.map((a) => a.playState);
  }, [end, blendAt(DURATION_MS)] as const);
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

  test('settling into a bad end state still fails: the end is audited, not skipped', async ({ page: p }) => {
    // Black on white to #777 on #888 (about 1.3:1). The start passes and so does the blend 40% of the way, so the only thing
    // that can fail this is the gate waiting for the end and then auditing it.
    await p.setContent(html(BUTTON_CSS, BUTTON));
    await startInBlend(p, 'bad');
    await expect(assertNoBlockingViolations(p, 'bad end state')).rejects.toThrow(/color-contrast.*serious.*#777777.*#888888/s);
  });

  test('control: a transition frozen halfway is audited as it stands, and fails', async ({ page: p }) => {
    await p.setContent(html(BUTTON_CSS, BUTTON));
    await startInBlend(p);
    await p.evaluate(() => document.getAnimations().forEach((a) => a.pause()));
    // A paused animation never finishes, so the gate cannot wait for it: it reports what is on screen.
    await expect(assertNoBlockingViolations(p, 'frozen')).rejects.toThrow(/color-contrast.*serious/s);
  });

  test('a transition that a finished transition starts is waited for too', async ({ page: p }) => {
    // A 1 s border step, then the failing colour transition from that event's handler. The step is long so that a slow runner cannot
    // reach the gate after the handler has already fired (then the gate would see a running transition at once and this would prove
    // nothing): that is asserted below, so a late start fails loudly instead of passing. The blend is 3 s, so the whole test (about
    // 1 s + 1.8 s) stays well inside the gate's 5 s.
    const CHAIN_MS = 3000;
    const css = buttonCss(CHAIN_MS).replace('transition:', 'transition: border-color 1000ms linear,');
    await p.setContent(html(css + 'button.step { border-color: #333; }', BUTTON));
    await p.evaluate((at) => {
      const w = window as unknown as { chained: boolean };
      const b = document.getElementById('b')!;
      w.chained = false;
      // transitionend names the longhands (border-top-color, ...), so listen for the first one and chain once.
      b.addEventListener(
        'transitionend',
        () => {
          w.chained = true;
          b.className = 'on';
          document.getAnimations().forEach((a) => (a.currentTime = at));
        },
        { once: true },
      );
      b.className = 'off step';
    }, blendAt(CHAIN_MS));
    const fired = () => p.evaluate(() => (window as unknown as { chained: boolean }).chained);
    expect(await fired(), 'precondition: the step has not ended, so the gate starts before the chain').toBe(false);
    await assertNoBlockingViolations(p, 'chained transition');
    expect(await fired(), 'the chain really happened while the gate waited').toBe(true);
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
    const live = await p.evaluate(() => {
      const running = document.getAnimations().filter((a) => a.playState === 'running');
      return { running: running.length, infinite: running.filter((a) => a.effect?.getComputedTiming().endTime === Infinity).length };
    });
    expect(live, 'precondition: an infinite animation is running').toEqual({ running: 1, infinite: 1 });
    const started = Date.now();
    await assertNoBlockingViolations(p, 'infinite');
    expect(Date.now() - started, 'did not sit out the timeout').toBeLessThan(3000);
  });
});
