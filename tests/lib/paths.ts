import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

/** portico-build/ — the tests package lives in portico-build/tests. */
export const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '../..');

/** Release gate: when set, a missing surface fails instead of skipping. */
export const strictSurfaces = (): boolean => process.env.PORTICO_STRICT_SURFACES === '1';

/** Hosts that are this machine: localhost, *.localhost (a tenant host such as lakeforest.localhost), 127.0.0.1, ::1. */
export const isLoopbackHost = (host: string): boolean =>
  host === 'localhost' || host.endsWith('.localhost') || host === '127.0.0.1' || host === '::1' || host === '[::1]';

/**
 * Accept the self-signed certificate of a locally served app (PORTICO_IGNORE_HTTPS_ERRORS=1). Skipping certificate checks
 * against a real host would turn the run into a man-in-the-middle exercise, so the switch only works against this machine:
 * it THROWS when the base URL (PORTICO_BASE_URL, default http://localhost:8080) is not a loopback host, in CI or not.
 * Never set it against a deployment.
 */
export function ignoreTls(env: Record<string, string | undefined> = process.env): boolean {
  if (env.PORTICO_IGNORE_HTTPS_ERRORS !== '1') return false;
  const base = env.PORTICO_BASE_URL ?? 'http://localhost:8080';
  let host: string;
  try {
    host = new URL(base).hostname.toLowerCase();
  } catch {
    throw new Error(`PORTICO_IGNORE_HTTPS_ERRORS=1 refused: PORTICO_BASE_URL "${base}" is not a URL`);
  }
  if (!isLoopbackHost(host)) {
    throw new Error(
      `PORTICO_IGNORE_HTTPS_ERRORS=1 refused: ${host} is not a loopback host (localhost, *.localhost, 127.0.0.1, ::1)` +
        (env.CI ? ' and CI is set' : '') + '. Certificate errors are only ignored against an app served on this machine.',
    );
  }
  return true;
}
