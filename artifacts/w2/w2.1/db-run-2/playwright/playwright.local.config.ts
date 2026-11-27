// Local-run wrapper around tests/playwright.config.ts. It changes exactly two things and nothing else:
//   - ignoreHTTPSErrors, because the app is served with a throwaway self-signed certificate (the __Host-
//     cookies and the Secure antiforgery cookie need HTTPS, so plain HTTP is not an option);
//   - testDir paths made absolute, because this file lives outside tests/.
// The harness config, the fixtures and the specs are untouched.
import { defineConfig } from '../../../../../tests/node_modules/@playwright/test/index.mjs';
import path from 'node:path';
import base from '../../../../../tests/playwright.config.ts';

const TESTS = path.resolve(import.meta.dirname, '../../../../../tests');

export default defineConfig({
  ...base,
  testDir: TESTS,
  use: { ...base.use, ignoreHTTPSErrors: true },
  projects: (base.projects ?? []).map((p) => ({ ...p, testDir: path.resolve(TESTS, String(p.testDir)) })),
  outputDir: path.resolve(import.meta.dirname, 'playwright-output'),
  reporter: [['list'], ['json', { outputFile: path.resolve(import.meta.dirname, 'playwright-report.json') }]],
});
