import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '@playwright/test';
import { parse } from 'yaml';
import { REPO_ROOT } from '../lib/paths.ts';

/**
 * Owner directive, 27 Nov: zero GitHub Actions spend on the private repository, permanently (docs/SELF-HOSTED-RUNNER.md). Two rules keep it, and both are read from the
 * real workflow here, so a job added the old way fails in the harness rather than in a bill:
 *   1. every job's runs-on names BOTH `self-hosted` and `portico-mac`. A bare custom label is not enough on its own to rule out a hosted runner, and `ubuntu-latest` is billed;
 *   2. no actions/setup-node step sets `cache:`. On the runner it caches `npm config get cache`, which is the Mac user's whole ~/.npm (every project's packages): the first run
 *      uploaded 9.9 GB of it to the repository's Actions cache.
 * WORKFLOW_FILE points the spec at another copy of the workflow (used to record the red run against main's workflow as it was).
 */
type Step = { uses?: string; with?: Record<string, unknown> };
type Job = { 'runs-on'?: string | string[]; steps?: Step[] };
const wf = parse(readFileSync(process.env.WORKFLOW_FILE ?? join(REPO_ROOT, '.github', 'workflows', 'portico-tests.yml'), 'utf8')) as { jobs: Record<string, Job> };
const jobs = Object.entries(wf.jobs ?? {});

test.describe('the workflow runs only on the self-hosted runner', () => {
  test('there are jobs to judge', () => {
    expect(jobs.length).toBeGreaterThanOrEqual(6);
  });

  test('every job runs on [self-hosted, portico-mac], never a hosted runner', () => {
    const wrong = jobs
      .filter(([, j]) => {
        const labels = ([] as string[]).concat(j['runs-on'] ?? []);
        return !(labels.includes('self-hosted') && labels.includes('portico-mac'));
      })
      .map(([name, j]) => `${name}: ${JSON.stringify(j['runs-on'] ?? null)}`);
    expect(wrong, 'jobs that could run on a billed hosted runner').toEqual([]);
  });

  test('no setup-node step caches (it would upload the Mac user\'s whole ~/.npm)', () => {
    const caching = jobs.flatMap(([name, j]) =>
      (j.steps ?? []).filter((s) => (s.uses ?? '').startsWith('actions/setup-node@') && s.with && 'cache' in s.with).map(() => name));
    expect(caching, 'jobs whose setup-node step sets cache:').toEqual([]);
  });
});
