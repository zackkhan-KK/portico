import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { parse } from 'yaml';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * The workflow runs most steps with `defaults.run.working-directory: tests`. A step that calls a repository script by its repository-relative path (bin/..., db/...,
 * and ./bin/..., which is the same mistake) from there finds nothing: exit 127, the job goes red and so does `gate` (QA, followup-1 round 1, blocker 1: the count-probe step).
 * Every such step must say `working-directory: .` (or use ../bin/...). The prefixes are the repository's OWN top-level directories (git ls-files), not a list somebody
 * has to remember to extend. This reads the real workflow and the real step list, so the next step added the same way fails here, not in CI.
 * FINDER_MODULE points the spec at another copy of tests/lib/workflow-calls.ts (used to record the red run against the finder as it was).
 */
const finder = await import(process.env.FINDER_MODULE ?? '../lib/workflow-calls.ts');
const repoRelativeCalls = finder.repoRelativeCalls as (script: string, prefixes: string[]) => string[];
const topLevelEntries = finder.topLevelEntries as (root: string) => string[];

type Step = { name?: string; run?: string; 'working-directory'?: string };
type Job = { defaults?: { run?: { 'working-directory'?: string } }; steps?: Step[] };
// WORKFLOW_FILE points the spec at another copy of the workflow (used to record the red run against the workflow as it was before the count-probe fix).
const wf = parse(readFileSync(process.env.WORKFLOW_FILE ?? join(REPO_ROOT, '.github', 'workflows', 'portico-tests.yml'), 'utf8')) as {
  defaults?: { run?: { 'working-directory'?: string } };
  jobs: Record<string, Job>;
};
const prefixes = topLevelEntries(REPO_ROOT);

test.describe('workflow steps and the working directory', () => {
  test('the prefixes are the repository\'s own top-level directories', () => {
    for (const p of ['bin', 'db', 'artifacts', '.github', 'docs', 'src', 'tests']) expect(prefixes, p).toContain(p);
  });

  test('the finder sees bin/, ./bin/ and other top-level paths, and ignores ../bin/, comments and absolute paths', () => {
    expect(repoRelativeCalls('run: bin/count-probe.sh "$A"', prefixes)).toEqual(['bin/count-probe.sh']);
    expect(repoRelativeCalls('./bin/count-probe.sh "$A"', prefixes)).toEqual(['./bin/count-probe.sh']);
    expect(repoRelativeCalls('nohup ./bin/serve-app.sh x &', prefixes)).toEqual(['./bin/serve-app.sh']);
    expect(repoRelativeCalls('docs/x.sh && design/y.sh && ./db/tests/z.sh', prefixes)).toEqual(['docs/x.sh', 'design/y.sh', './db/tests/z.sh']);
    expect(repoRelativeCalls('../bin/check-registration.sh', prefixes)).toEqual([]);
    expect(repoRelativeCalls('# bin/serve-app.sh does this\nnpm ci', prefixes)).toEqual([]);
    expect(repoRelativeCalls('echo hi > /tmp/bin/app.log', prefixes)).toEqual([]);
    expect(repoRelativeCalls('nohup bin/serve-app.sh x > /tmp/bin/app.log &', prefixes)).toEqual(['bin/serve-app.sh']);
  });

  test('the finder refuses to judge against no prefixes', () => {
    expect(() => repoRelativeCalls('bin/x', [])).toThrow();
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
      const calls = repoRelativeCalls(step.run, prefixes);
      if (calls.length) offenders.push(`${jobName} step ${i + 1} (${step.name ?? step.run.split('\n')[0]}) runs ${calls.join(', ')} from working-directory '${wd}'`);
    }
  }

  test('no step calls a repository script by its root-relative path from the tests directory', () => {
    expect(offenders, 'add `working-directory: .` to each of these steps').toEqual([]);
  });
});
