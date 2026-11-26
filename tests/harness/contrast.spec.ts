import { test, expect } from '@playwright/test';
import { contrastRatio, parseHex, minimumRatio } from '../lib/contrast.ts';

test.describe('WCAG contrast math', () => {
  test('black on white is the maximum 21:1', () => {
    expect(contrastRatio('#000000', '#ffffff')).toBeCloseTo(21, 5);
  });

  test('identical colours are 1:1', () => {
    expect(contrastRatio('#115c47', '#115c47')).toBeCloseTo(1, 5);
  });

  test('ratio is symmetric in argument order', () => {
    expect(contrastRatio('#ffffff', '#767676')).toBeCloseTo(contrastRatio('#767676', '#ffffff'), 10);
  });

  // #767676 is the well-known lightest grey that passes 4.5:1 on white; #777777 fails.
  test('#767676 on white passes AA body text, #777777 does not', () => {
    expect(contrastRatio('#767676', '#ffffff')).toBeGreaterThanOrEqual(4.5);
    expect(contrastRatio('#777777', '#ffffff')).toBeLessThan(4.5);
  });

  test('three-digit hex expands', () => {
    expect(parseHex('#fff')).toEqual({ r: 255, g: 255, b: 255 });
    expect(parseHex('#0B1F3A')).toEqual({ r: 11, g: 31, b: 58 });
  });

  test('malformed colours are rejected, not treated as black', () => {
    expect(() => parseHex('115c47')).toThrow(/not a hex colour/);
    expect(() => parseHex('#11g')).toThrow(/not a hex colour/);
    expect(() => parseHex('rgb(0,0,0)')).toThrow(/not a hex colour/);
  });

  test('minimum ratio per WCAG 2.2 use', () => {
    expect(minimumRatio('text')).toBe(4.5); // 1.4.3
    expect(minimumRatio('large-text')).toBe(3); // 1.4.3
    expect(minimumRatio('non-text')).toBe(3); // 1.4.11
  });
});
