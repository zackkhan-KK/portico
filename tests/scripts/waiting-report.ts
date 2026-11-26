/**
 * Which specs are waiting on which workstream.
 *   npm run waiting                      static map from the flow manifest
 *   npm run waiting -- results.json      plus live skip reasons from a run
 * CI appends the output to the job summary.
 */
import { existsSync, readFileSync } from 'node:fs';
import { FLOWS } from '../e2e/flows.ts';
import { SURFACES } from '../fixtures/surfaces.ts';
import { loadOperations } from '../lib/openapi.ts';
import { ROLES } from '../authz/matrix.ts';

const out: string[] = ['## Portico specs waiting on workstreams', '', '| Spec | Waits on |', '|---|---|'];
for (const f of Object.values(FLOWS)) {
  const by = new Map<string, string[]>();
  for (const id of f.surfaces) {
    const ws = SURFACES[id].workstream;
    by.set(ws, [...(by.get(ws) ?? []), id]);
  }
  out.push(`| ${f.id} ${f.title} | ${[...by].map(([ws, ids]) => `**${ws}**: ${ids.join(', ')}`).join('<br>')} |`);
}
out.push(`| a11y sweep (public pages) | **Web**: ui:public-form, ui:business-portal, ui:business-claim, ui:staff-console |`);
out.push(`| authz matrix (${loadOperations().length} operations x ${ROLES.length} roles) | **API**: each operation; **Platform/DevOps**: env:accounts |`);
out.push(`| Portico design tokens contrast | **Design/Web**: design/portico-tokens.json |`);

const resultsPath = process.argv[2];
if (resultsPath && existsSync(resultsPath)) {
  type T = { status: string; annotations: { type: string; description?: string }[] };
  type S = { specs?: { tests: T[] }[]; suites?: S[] };
  const reasons = new Map<string, number>();
  const walk = (s: S) => {
    for (const sp of s.specs ?? []) for (const t of sp.tests) {
      if (t.status !== 'skipped') continue;
      const why = t.annotations.find((a) => a.type === 'skip')?.description ?? 'skipped (no reason)';
      const key = why.replace(/ - .*$/, '').replace(/; .*/, ' (+more)');
      reasons.set(key, (reasons.get(key) ?? 0) + 1);
    }
    for (const c of s.suites ?? []) walk(c);
  };
  const report = JSON.parse(readFileSync(resultsPath, 'utf8')) as { suites: S[]; stats: Record<string, number> };
  report.suites.forEach(walk);
  out.push('', `### This run: ${report.stats.expected ?? 0} passed, ${report.stats.unexpected ?? 0} failed, ${report.stats.skipped ?? 0} skipped`, '', '| Skipped because | Tests |', '|---|---|');
  for (const [why, n] of [...reasons].sort((a, b) => b[1] - a[1])) out.push(`| ${why} | ${n} |`);
}
console.log(out.join('\n'));
