import { test, expect } from '@playwright/test';
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { contrastRatio, minimumRatio } from '../lib/contrast.ts';
import {
  readTenantBranding,
  checkBrandingContrast,
  checkTokenContrast,
  BRAND_CONTRAST_POLICY,
  TOKENS_PATH,
  type TokenFile,
} from '../lib/colour-tokens.ts';
import { REPO_ROOT, strictSurfaces } from '../lib/paths.ts';

test.describe('tenant branding parser', () => {
  test('reads slug and branding colours from a tenant insert', () => {
    const sql = `insert into tenant (slug, name, config, branding) values (
      'somewhere', 'City of Somewhere', '{"locale":"en-US"}'::jsonb,
      '{"primary":"#123456","ink":"#000000","portal_title":"x"}'::jsonb );`;
    expect(readTenantBranding(sql)).toEqual([
      { slug: 'somewhere', colours: { primary: '#123456', ink: '#000000' } },
    ]);
  });

  test('tenant inserts without branding yield nothing', () => {
    expect(readTenantBranding(`insert into tenant (slug, name) values ('a','A'), ('b','B');`)).toEqual([]);
  });
});

test.describe('contrast checks report failures precisely', () => {
  test('a branding primary too light for white text is a failure', () => {
    const failures = checkBrandingContrast({ primary: '#7fbfa9', ink: '#0b1f3a' });
    expect(failures.map((f) => f.pair)).toContain('#ffffff on primary');
  });

  test('a brand colour with no declared policy is a failure, not a pass', () => {
    const failures = checkBrandingContrast({ primary: '#115c47', ink: '#0b1f3a', accent: '#ff00ff' });
    expect(failures.map((f) => f.reason)).toContain('brand colour "accent" has no contrast policy');
  });

  test('token pairs: below minimum, unknown token, and unpaired token all fail', () => {
    const file: TokenFile = {
      color: { ink: '#0b1f3a', surface: '#ffffff', muted: '#9a9a9a', orphan: '#123123' },
      contrastPairs: [
        { fg: 'ink', bg: 'surface', use: 'text' },
        { fg: 'muted', bg: 'surface', use: 'text' },
        { fg: 'ghost', bg: 'surface', use: 'non-text' },
      ],
    };
    const reasons = checkTokenContrast(file).map((f) => f.reason);
    expect(reasons.some((r) => r.startsWith('muted on surface'))).toBe(true);
    expect(reasons).toContain('pair references unknown token "ghost"');
    expect(reasons).toContain('token "orphan" appears in no contrast pair');
    expect(reasons.some((r) => r.startsWith('ink on surface'))).toBe(false);
  });
});

test.describe('Portico colours meet WCAG 2.2 AA', () => {
  const seedDir = join(REPO_ROOT, 'db/seed');
  const tenants = readdirSync(seedDir)
    .filter((f) => f.endsWith('.sql'))
    .flatMap((f) => readTenantBranding(readFileSync(join(seedDir, f), 'utf8')));

  test('at least one tenant brand is under test', () => {
    expect(tenants.length).toBeGreaterThan(0);
  });

  for (const t of tenants) {
    test(`tenant "${t.slug}" branding`, () => {
      const failures = checkBrandingContrast(t.colours);
      expect(failures, failures.map((f) => f.reason).join('\n')).toEqual([]);
      for (const p of BRAND_CONTRAST_POLICY) {
        const fg = t.colours[p.fg] ?? p.fg;
        const bg = t.colours[p.bg] ?? p.bg;
        test.info().annotations.push({
          type: 'contrast',
          description: `${p.fg} on ${p.bg}: ${contrastRatio(fg, bg).toFixed(2)}:1 (min ${minimumRatio(p.use)})`,
        });
      }
    });
  }

  test('Portico design tokens', () => {
    const path = join(REPO_ROOT, TOKENS_PATH);
    if (!existsSync(path)) {
      const msg = `waiting on Design/Web: ${TOKENS_PATH} does not exist yet`;
      if (strictSurfaces()) throw new Error(msg);
      test.skip(true, msg);
    }
    const failures = checkTokenContrast(JSON.parse(readFileSync(path, 'utf8')) as TokenFile);
    expect(failures, failures.map((f) => f.reason).join('\n')).toEqual([]);
  });
});
