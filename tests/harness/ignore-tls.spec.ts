import { test, expect } from '@playwright/test';
import { ignoreTls } from '../lib/paths.ts';

/**
 * PORTICO_IGNORE_HTTPS_ERRORS=1 turns off certificate checking for every browser and API context in the suite. That is
 * only safe against an app served on this machine, so the switch refuses anything else, in CI or not.
 */
const on = { PORTICO_IGNORE_HTTPS_ERRORS: '1' };

test.describe('ignoreTls guard', () => {
  test('off unless explicitly switched on', () => {
    expect(ignoreTls({})).toBe(false);
    expect(ignoreTls({ PORTICO_BASE_URL: 'https://example.com' })).toBe(false);
    expect(ignoreTls({ PORTICO_IGNORE_HTTPS_ERRORS: '0' })).toBe(false);
    expect(ignoreTls({ PORTICO_IGNORE_HTTPS_ERRORS: 'true' })).toBe(false);
  });

  for (const base of [
    undefined, // the default base URL is http://localhost:8080
    'https://localhost:7443',
    'https://lakeforest.localhost:7443',
    'https://127.0.0.1:7443',
    'https://[::1]:7443',
  ]) {
    test(`allowed against ${base ?? 'the default base URL'}`, () => {
      expect(ignoreTls({ ...on, PORTICO_BASE_URL: base })).toBe(true);
      expect(ignoreTls({ ...on, PORTICO_BASE_URL: base, CI: 'true' })).toBe(true);
    });
  }

  for (const base of [
    'https://portico.example.com',
    'https://lakeforest.portico.app',
    'https://localhost.evil.example',
    'https://evil.example/lakeforest.localhost',
    'https://notlocalhost',
    'https://10.0.0.5',
    'not a url',
  ]) {
    test(`refused against ${base}, with or without CI set`, () => {
      expect(() => ignoreTls({ ...on, PORTICO_BASE_URL: base })).toThrow(/refused/);
      expect(() => ignoreTls({ ...on, PORTICO_BASE_URL: base, CI: 'true' })).toThrow(/refused/);
    });
  }

  test('the message says why, and names CI when it is set', () => {
    expect(() => ignoreTls({ ...on, PORTICO_BASE_URL: 'https://portico.example.com', CI: 'true' })).toThrow(/not a loopback host.*CI is set/);
  });
});
