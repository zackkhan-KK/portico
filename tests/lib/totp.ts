import { createHmac } from 'node:crypto';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';

export function base32Decode(input: string): Buffer {
  const clean = input.replace(/[\s=]/g, '').toUpperCase();
  let bits = 0;
  let value = 0;
  const out: number[] = [];
  for (const ch of clean) {
    const idx = ALPHABET.indexOf(ch);
    if (idx < 0) throw new Error(`invalid base32 character "${ch}"`);
    value = (value << 5) | idx;
    bits += 5;
    if (bits >= 8) {
      out.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(out);
}

/** RFC 6238 TOTP, HMAC-SHA1, 30 s step. Used to complete staff MFA in tests. */
export function totp(secretBase32: string, opts: { at?: number; digits?: number; step?: number } = {}): string {
  const { at = Date.now(), digits = 6, step = 30 } = opts;
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 1000 / step)));
  const mac = createHmac('sha1', base32Decode(secretBase32)).update(counter).digest();
  const offset = mac[mac.length - 1]! & 0x0f;
  const bin = mac.readUInt32BE(offset) & 0x7fffffff;
  return String(bin % 10 ** digits).padStart(digits, '0');
}

/**
 * A correct server rejects a TOTP code reused inside its window. When the same
 * secret was already used in the current step, return the next step's code and
 * how long to wait for it. `used` maps secret -> last step used (per process).
 */
export function nextUnusedTotp(
  secretBase32: string,
  now: number,
  used: Map<string, number>,
  step = 30,
): { code: string; waitMs: number } {
  const current = Math.floor(now / 1000 / step);
  const target = (used.get(secretBase32) ?? -1) >= current ? current + 1 : current;
  used.set(secretBase32, target);
  const at = Math.max(now, target * step * 1000);
  return { code: totp(secretBase32, { at, step }), waitMs: at - now };
}

/**
 * Used steps persist in a file so a fresh worker process (Playwright restarts
 * workers after a failure) does not replay a code the previous one spent.
 */
const STATE = process.env.PORTICO_TOTP_STATE ?? join(tmpdir(), 'portico-tests-totp-state.json');
export async function freshTotp(secretBase32: string): Promise<string> {
  const usedSteps = new Map<string, number>(existsSync(STATE) ? Object.entries(JSON.parse(readFileSync(STATE, 'utf8'))) : []);
  const { code, waitMs } = nextUnusedTotp(secretBase32, Date.now(), usedSteps);
  writeFileSync(STATE, JSON.stringify(Object.fromEntries(usedSteps)));
  if (waitMs > 0) await new Promise((r) => setTimeout(r, waitMs + 50));
  return code;
}
