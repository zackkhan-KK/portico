import { test, expect } from '@playwright/test';
import { totp, base32Decode, nextUnusedTotp } from '../lib/totp.ts';

// RFC 6238 Appendix B, SHA-1, seed "12345678901234567890".
const SECRET = 'GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ';

test('base32 decodes the RFC seed', () => {
  expect(base32Decode(SECRET).toString('ascii')).toBe('12345678901234567890');
});

for (const [t, code] of [
  [59, '94287082'],
  [1111111109, '07081804'],
  [1111111111, '14050471'],
  [1234567890, '89005924'],
  [2000000000, '69279037'],
] as const) {
  test(`RFC 6238 vector at T=${t}`, () => {
    expect(totp(SECRET, { at: t * 1000, digits: 8 })).toBe(code);
    expect(totp(SECRET, { at: t * 1000 })).toBe(code.slice(2)); // 6-digit default
  });
}

test('base32 tolerates lowercase, spaces and padding; rejects junk', () => {
  expect(base32Decode('gezd gnbv gy3t qojq====').toString('ascii')).toBe('1234567890');
  expect(() => base32Decode('GEZD1!')).toThrow(/base32/);
});

test.describe('replay-safe codes', () => {
  test('first use in a window is immediate', () => {
    expect(nextUnusedTotp(SECRET, 59_000, new Map())).toEqual({ code: totp(SECRET, { at: 59_000 }), waitMs: 0 });
  });

  test('second use in the same 30 s window waits for the next window', () => {
    const used = new Map<string, number>();
    nextUnusedTotp(SECRET, 59_000, used); // step 1 (30..59.999s)
    const second = nextUnusedTotp(SECRET, 59_500, used);
    expect(second.waitMs).toBe(500);
    expect(second.code).toBe(totp(SECRET, { at: 60_000 }));
  });
});
