import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { parse } from 'yaml';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * The workflow runs most steps with `defaults.run.working-directory: tests`. A step that calls a repository script by its repository-relative
 * path (bin/..., db/..., artifacts/..., .github/...) from there finds nothing: exit 127, the job goes red and so does `gate` (QA, followup-1
 * round 1, blocker 1: the count-probe step). Every such step must say `working-directory: .` (or use ../bin/...).
 * This reads the real workflow and the real step list, so the next step added the same way fails here, not in CI.
 */
type Step = { name?: string; run?: string; 'working-directory'?: string };
type Job = { defaults?: { run?: { 'working-directory'?: string } }; steps?: Step[] };
const wf = parse(readFileSync(join(REPO_ROOT, '.github', 'workflows', 'portico-tests.yml'), 'utf8')) as {
  defaults?: { run?: { 'working-directory'?: string } };
  jobs: Record<string, Job>;
};

/** Repository-relative script paths in a shell script: not preceded by `../`, `/`, a word character or a dot, and not in a comment. */
export function repoRelativeCalls(script: string): string[] {
  const hits: string[] = [];
  for (const line of script.split('\n')) {
    const code = line.replace(/(^|\s)#.*$/, '');
    for (const m of code.matchAll(/(?<![\w./-])((?:bin|db|artifacts|\.github|deploy)\/[\w./-]+)/g)) hits.push(m[1]!);
  }
  return hits;
}

test.describe('workflow steps and the working directory', () => {
  test('the finder sees a bin/ call and ignores ../bin/, comments and absolute paths', () => {
    expect(repoRelativeCalls('run: bin/count-probe.sh "$A"')).toEqual(['bin/count-probe.sh']);
    expect(repoRelativeCalls('../bin/check-registration.sh')).toEqual([]);
    expect(repoRelativeCalls('# bin/serve-app.sh does this\nnpm ci')).toEqual([]);
    expect(repoRelativeCalls('nohup bin/serve-app.sh x > /tmp/bin/app.log &')).toEqual(['bin/serve-app.sh']);
  });

  test('at least one job runs steps from a non-root directory (the rule has something to judge)', () => {
    expect(wf.defaults?.run?.['working-directory'], 'the workflow default').toBeTruthy();
  });

  const offenders: string[] = [];
  for (const [jobName, job] of Object.entries(wf.jobs)) {
    for (const [i, step] of (job.steps ?? []).entries()) {
      if (!step.run) continue;
      const wd = step['working-directory'] ?? job.defaults?.run?.['working-directory'] ?? wf.defaults?.run?.['working-directory'] ?? '.';
      if (wd === '.' || wd === './') continue;
      const calls = repoRelativeCalls(step.run);
      if (calls.length) offenders.push(`${jobName} step ${i + 1} (${step.name ?? step.run.split('\n')[0]}) runs ${calls.join(', ')} from working-directory '${wd}'`);
    }
  }

  test('no step calls a repository script by its root-relative path from the tests directory', () => {
    expect(offenders, 'add `working-directory: .` to each of these steps').toEqual([]);
  });
});
