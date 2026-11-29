import { AxeBuilder } from '@axe-core/playwright';
import { test, type Page } from '@playwright/test';

/** WCAG 2.0, 2.1 and 2.2 at levels A and AA. */
export const WCAG_TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'] as const;

/** Any violation at these impacts fails the build. This is not advisory. */
export const BLOCKING_IMPACTS: ReadonlySet<string> = new Set(['serious', 'critical']);

/** How long the gate waits for the page's animations to finish before it fails. The longest one in the product is 120 ms. */
export const SETTLE_TIMEOUT_MS = 5000;

/**
 * Wait until every finite animation and transition on the page has finished, then run axe on the END state.
 *
 * Why: axe reads computed colours. A button that is re-enabled (disabled to primary) has a 120 ms colour transition, and for that
 * moment it is a blend of two passing states that can fail color-contrast (2.05:1 in trial 9fa0678d). The gate must audit where the
 * motion ends, not a frame of it. Motion is NOT turned off (no reducedMotion): the end states of the motion path are still audited.
 *
 * Rules:
 * - It re-checks after every wave, and after two frames of quiet, because a finished transition's own handler can start the next.
 * - It does not wait for an animation that cannot finish: infinite ones (a spinner) and paused ones. Those are audited as they stand.
 * - It is bounded. If something finite is still running at `timeoutMs`, it throws, naming what, so a slow animation is a visible
 *   failure and never a silent pass on a half-drawn frame.
 *
 * Not covered (known limits, not oversights):
 * - Iframes. `document.getAnimations()` sees only this document, while axe also analyses frames, so a transition inside a frame can
 *   still be sampled halfway. The product has no frames today; add a per-frame wait before one is introduced.
 * - An infinite animation that changes colour (a pulsing badge). It never ends, so it is not waited for, and axe samples whichever
 *   frame it lands on. A colour pulse that crosses the contrast line is flaky by construction: fix it in the product, not here.
 */
export async function settleAnimations(page: Page, timeoutMs: number = SETTLE_TIMEOUT_MS): Promise<void> {
  const stuck = await page.evaluate(async (budget) => {
    const deadline = performance.now() + budget;
    const left = () => deadline - performance.now();
    const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, Math.max(0, ms)));
    const frames = () => new Promise<void>((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
    const finite = (a: Animation) => Number.isFinite(Number(a.effect?.getComputedTiming().endTime));
    // document.getAnimations() flushes pending style changes, so a transition that has only just been triggered is in it.
    const running = () => document.getAnimations().filter((a) => a.playState === 'running' && finite(a));
    const name = (a: Animation) => {
      const target = a.effect instanceof KeyframeEffect ? a.effect.target : null;
      const where = target ? target.tagName.toLowerCase() + (target.id ? '#' + target.id : '') : 'unknown element';
      if (a instanceof CSSAnimation) return `animation "${a.animationName}" on ${where}`;
      if (a instanceof CSSTransition) return `transition of ${a.transitionProperty} on ${where}`;
      return `animation on ${where}`;
    };

    for (;;) {
      const now = running();
      if (now.length === 0) {
        await Promise.race([frames(), sleep(left())]);
        if (running().length === 0) return [] as string[];
        continue;
      }
      if (left() <= 0) return now.map(name);
      // A cancelled animation rejects `finished`: allSettled, so a cancel is a wave ending, not an error.
      await Promise.race([Promise.allSettled(now.map((a) => a.finished)), sleep(left())]);
    }
  }, timeoutMs);
  if (stuck.length) {
    throw new Error(
      `Accessibility gate could not settle: ${stuck.length} animation(s) still running after ${timeoutMs} ms (${page.url()}):\n` +
        stuck.map((s) => `  - ${s}`).join('\n'),
    );
  }
}

/**
 * Run axe on the current page state, once its animations have finished. Serious/critical violations throw;
 * minor/moderate ones are attached as advisory annotations. Full results are
 * attached to the report for every call.
 *
 * This is the ONLY place axe is configured. Specs must not disable rules or
 * exclude regions; harness/a11y-gate.spec.ts enforces that.
 */
export async function assertNoBlockingViolations(page: Page, label: string): Promise<void> {
  await settleAnimations(page);
  // Rules run under the WCAG tags plus best-practice ones (heading-order, region, ...)
  // so advisory findings are visible. Only impact decides what blocks.
  const results = await new AxeBuilder({ page }).withTags([...WCAG_TAGS, 'best-practice']).analyze();
  const info = test.info();
  await info.attach(`axe: ${label}`, { body: JSON.stringify(results, null, 2), contentType: 'application/json' });

  const blocking = results.violations.filter((v) => v.impact && BLOCKING_IMPACTS.has(v.impact));
  const advisory = results.violations.filter((v) => !v.impact || !BLOCKING_IMPACTS.has(v.impact));
  for (const v of advisory) {
    info.annotations.push({ type: 'a11y-advisory', description: `${label}: ${v.id} [${v.impact}] ${v.help}` });
  }
  if (blocking.length) {
    const lines = blocking.map(
      (v) =>
        `  ${v.id} [${v.impact}] ${v.help}\n    ${v.helpUrl}\n` +
        v.nodes.map((n) => `    - ${n.target.join(' ')}: ${n.failureSummary?.split('\n').join(' ')}`).join('\n'),
    );
    throw new Error(`Accessibility gate failed at "${label}" (${page.url()}):\n${lines.join('\n')}`);
  }
}
