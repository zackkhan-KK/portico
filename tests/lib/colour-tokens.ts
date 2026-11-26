import { contrastRatio, minimumRatio, type ContrastUse } from './contrast.ts';

/**
 * Where the Portico design tokens are expected, relative to the repo root.
 * Not created yet; requested from the Design/Web workstream (see tests/OPEN-ISSUES.md).
 */
export const TOKENS_PATH = 'design/portico-tokens.json';

export type ContrastPair = { fg: string; bg: string; use: ContrastUse };
export type TokenFile = { color: Record<string, string>; contrastPairs: ContrastPair[] };
export type ContrastFailure = { pair: string; reason: string };

/**
 * How a tenant's brand colours are used by the shell, and therefore what they
 * must reach. Every hex colour in tenant.branding must be named here, so a new
 * brand key cannot dodge the check. Literal hex values stand for fixed surfaces.
 */
export const BRAND_CONTRAST_POLICY: ContrastPair[] = [
  { fg: 'ink', bg: '#ffffff', use: 'text' }, // body text on the page surface
  { fg: 'primary', bg: '#ffffff', use: 'text' }, // links and headings
  { fg: '#ffffff', bg: 'primary', use: 'text' }, // label on primary buttons
];

const HEX = /^#(?:[0-9a-f]{3}|[0-9a-f]{6})$/i;

/** Extract hex colours from every `insert into tenant (... branding ...)` statement. */
export function readTenantBranding(sql: string): { slug: string; colours: Record<string, string> }[] {
  const out: { slug: string; colours: Record<string, string> }[] = [];
  const stmt = /insert\s+into\s+tenant\s*\(([^)]*)\)\s*values\s*\(([\s\S]*?)\)\s*;/gi;
  for (const m of sql.matchAll(stmt)) {
    const cols = m[1]!.split(',').map((c) => c.trim());
    const bIdx = cols.indexOf('branding');
    if (bIdx < 0) continue;
    const literals = [...m[2]!.matchAll(/'((?:[^']|'')*)'/g)].map((l) => l[1]!.replace(/''/g, "'"));
    const slug = literals[cols.indexOf('slug')];
    const branding = JSON.parse(literals[bIdx] ?? '{}') as Record<string, unknown>;
    const colours = Object.fromEntries(
      Object.entries(branding).filter((e): e is [string, string] => typeof e[1] === 'string' && HEX.test(e[1])),
    );
    if (slug) out.push({ slug, colours });
  }
  return out;
}

function checkPairs(colours: Record<string, string>, pairs: ContrastPair[], literalsAllowed: boolean): ContrastFailure[] {
  const failures: ContrastFailure[] = [];
  const resolve = (name: string) => colours[name] ?? (literalsAllowed && HEX.test(name) ? name : undefined);
  for (const p of pairs) {
    const label = `${p.fg} on ${p.bg}`;
    const fg = resolve(p.fg);
    const bg = resolve(p.bg);
    if (!fg || !bg) {
      failures.push({ pair: label, reason: `pair references unknown token "${!fg ? p.fg : p.bg}"` });
      continue;
    }
    const ratio = contrastRatio(fg, bg);
    const min = minimumRatio(p.use);
    if (ratio < min) {
      failures.push({ pair: label, reason: `${label} (${fg} / ${bg}) is ${ratio.toFixed(2)}:1, needs ${min}:1 for ${p.use}` });
    }
  }
  return failures;
}

export function checkBrandingContrast(colours: Record<string, string>): ContrastFailure[] {
  const covered = new Set(BRAND_CONTRAST_POLICY.flatMap((p) => [p.fg, p.bg]));
  const undeclared = Object.keys(colours)
    .filter((k) => !covered.has(k))
    .map((k) => ({ pair: k, reason: `brand colour "${k}" has no contrast policy` }));
  const applicable = BRAND_CONTRAST_POLICY.filter((p) => [p.fg, p.bg].every((n) => HEX.test(n) || n in colours));
  return [...undeclared, ...checkPairs(colours, applicable, true)];
}

export function checkTokenContrast(file: TokenFile): ContrastFailure[] {
  const used = new Set(file.contrastPairs.flatMap((p) => [p.fg, p.bg]));
  const orphans = Object.keys(file.color)
    .filter((k) => !used.has(k))
    .map((k) => ({ pair: k, reason: `token "${k}" appears in no contrast pair` }));
  return [...checkPairs(file.color, file.contrastPairs, false), ...orphans];
}
