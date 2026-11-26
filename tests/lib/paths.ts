import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

/** portico-build/ — the tests package lives in portico-build/tests. */
export const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '../..');

/** Release gate: when set, a missing surface fails instead of skipping. */
export const strictSurfaces = (): boolean => process.env.PORTICO_STRICT_SURFACES === '1';
