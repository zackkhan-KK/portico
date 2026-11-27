import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Read mail from the app's file outbox (W1.1c's FileOutboxClaimMailer; docs/reviews/W3-contract.md, "Mail in tests"). There is no
 * mail container: the app writes each message as one JSON file under Mail:OutboxPath, and $PORTICO_OUTBOX_PATH names the same directory
 * for the tests. Format, from src/Portico.Api/Infrastructure/Mail/IClaimMailer.cs on branch w1.1c, one file per message:
 *   { to, subject, text, tenant, business_id, expires_at, queued_at }       file name: yyyyMMddTHHmmssfff-<guid>.json
 * `text` carries the claim link. The directory holds live claim tokens: it is read, never copied into an artifact.
 */
export type OutboxMessage = { to: string; subject: string; text: string; tenant: string; business_id: string; expires_at: string; queued_at: string; file: string };

export const outboxPath = (): string | undefined => process.env.PORTICO_OUTBOX_PATH;

export function readOutbox(dir = outboxPath()): OutboxMessage[] {
  if (!dir || !existsSync(dir)) return [];
  return readdirSync(dir)
    .filter((f) => f.endsWith('.json'))
    .map((f) => ({ f, mtime: statSync(join(dir, f)).mtimeMs }))
    .sort((a, b) => a.mtime - b.mtime)
    .map(({ f }) => ({ ...(JSON.parse(readFileSync(join(dir, f), 'utf8')) as Omit<OutboxMessage, 'file'>), file: f }));
}

/** The newest message to `to` queued at or after `since`; waits for it. Same contract as the Mailpit helper this replaced. */
export async function waitForMailTo(to: string, since: Date, timeoutMs = 30_000): Promise<{ text: string; html: string; message: OutboxMessage }> {
  const dir = outboxPath();
  if (!dir) throw new Error('PORTICO_OUTBOX_PATH not set');
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const fresh = readOutbox(dir)
      .filter((m) => m.to.toLowerCase() === to.toLowerCase() && new Date(m.queued_at) >= since)
      .at(-1);
    if (fresh) return { text: fresh.text, html: '', message: fresh };
    await new Promise((r) => setTimeout(r, 250));
  }
  throw new Error(`no outbox message to ${to} within ${timeoutMs} ms in ${dir}`);
}

export function firstLink(text: string, pathFragment: string): string {
  const m = new RegExp(`https?://[^\\s"'<>]*${pathFragment.replace(/[/?]/g, '\\$&')}[^\\s"'<>]*`).exec(text);
  if (!m) throw new Error(`no link containing ${pathFragment} in message`);
  return m[0];
}
