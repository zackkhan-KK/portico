// Local-run wrapper around tests/playwright.config.ts (used by e2e-local.sh). It changes exactly one
// thing: the app is served with a throwaway self-signed certificate, so the browser must accept it.
// The harness config, fixtures and specs are untouched.
import { defineConfig } from '@playwright/test';
import base from '../playwright.config.ts';

export default defineConfig({
  ...base,
  testDir: '..',
  use: { ...base.use, ignoreHTTPSErrors: true },
  projects: (base.projects ?? []).map((p) => ({ ...p, testDir: `../${String(p.testDir).replace(/^\.\//, '')}` })),
  reporter: [['list'], ['json', { outputFile: 'test-results/results.json' }]],
});
