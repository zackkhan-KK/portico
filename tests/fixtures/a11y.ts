import { AxeBuilder } from '@axe-core/playwright';
import { test, type Page } from '@playwright/test';

/** WCAG 2.0, 2.1 and 2.2 at levels A and AA. */
export const WCAG_TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'] as const;

/** Any violation at these impacts fails the build. This is not advisory. */
export const BLOCKING_IMPACTS: ReadonlySet<string> = new Set(['serious', 'critical']);

/**
 * Run axe on the current page state. Serious/critical violations throw;
 * minor/moderate ones are attached as advisory annotations. Full results are
 * attached to the report for every call.
 *
 * This is the ONLY place axe is configured. Specs must not disable rules or
 * exclude regions; harness/a11y-gate.spec.ts enforces that.
 */
export const SETTLE_TIMEOUT_MS = 5000;

/** STUB (red proof): does nothing yet. The real wait lands in the next commit. */
export async function settleAnimations(_page: Page, _timeoutMs: number = SETTLE_TIMEOUT_MS): Promise<void> {}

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
