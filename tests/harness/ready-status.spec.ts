import { spawnSync } from 'node:child_process';
import { test, expect } from '@playwright/test';
import { REPO_ROOT } from '../lib/paths.ts';
import { join } from 'node:path';

/**
 * The CI app job decides "the app is up" with bin/ready-status.sh (QA F6). Only 2xx, 3xx, 401 and 403 count. The old rule was "anything below 500
 * that is not 000", which called a 404 (wrong route, wrong host, some other server on the port) ready and let the specs start against nothing.
 */
const script = join(REPO_ROOT, 'bin', 'ready-status.sh');
const ready = (code: string) => spawnSync('bash', [script, code]).status === 0;

test.describe('readiness status (bin/ready-status.sh)', () => {
  for (const code of ['200', '201', '204', '299', '301', '302', '307', '308', '401', '403']) {
    test(`${code} is ready`, () => expect(ready(code)).toBe(true));
  }
  for (const code of ['000', '100', '199', '400', '402', '404', '405', '408', '409', '418', '429', '499', '500', '502', '503', '504', '', 'abc', '2000']) {
    test(`${JSON.stringify(code)} is not ready`, () => expect(ready(code)).toBe(false));
  }
});
