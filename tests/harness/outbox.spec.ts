import { test, expect } from '@playwright/test';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { firstLink, readOutbox, waitForMailTo } from '../lib/outbox.ts';

/** The outbox helper, against files in the format W1.1c's FileOutboxClaimMailer writes (IClaimMailer.cs on branch w1.1c). */
const message = (to: string, queuedAt: Date, link: string) => ({
  to,
  subject: 'Claim your business record: Zanivo LLC',
  text: `Zanivo LLC has a record with the City. Use this link to claim it. It works once and expires 2026-12-01 10:00:00Z.\n\n${link}\n`,
  tenant: 'lakeforest',
  business_id: '00000000-0000-4000-8000-000000000001',
  expires_at: '2026-12-01T10:00:00+00:00',
  queued_at: queuedAt.toISOString(),
});

test.describe('mail outbox helper', () => {
  test('finds the newest message to an address queued after `since`, case-insensitively, and ignores the rest', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'portico-outbox-'));
    process.env.PORTICO_OUTBOX_PATH = dir;
    const t0 = new Date('2026-11-27T10:00:00Z');
    writeFileSync(join(dir, '20261127T100000000-a.json'), JSON.stringify(message('owner@example.test', t0, 'https://lakeforest.localhost/account/claim?token=OLD')));
    writeFileSync(join(dir, '20261127T100500000-b.json'), JSON.stringify(message('someone-else@example.test', new Date(t0.getTime() + 300_000), 'https://lakeforest.localhost/account/claim?token=OTHER')));
    writeFileSync(join(dir, '20261127T101000000-c.json'), JSON.stringify(message('Owner@Example.test', new Date(t0.getTime() + 600_000), 'https://lakeforest.localhost/account/claim?token=NEW')));
    writeFileSync(join(dir, 'not-a-message.txt'), 'ignored');

    expect(readOutbox().map((m) => m.to)).toHaveLength(3);
    const got = await waitForMailTo('owner@example.test', new Date(t0.getTime() + 60_000), 1_000);
    expect(firstLink(got.text, '/account/claim')).toBe('https://lakeforest.localhost/account/claim?token=NEW');
    expect(got.message.tenant).toBe('lakeforest');
  });

  test('waits, then fails with a clear message when nothing arrives', async () => {
    process.env.PORTICO_OUTBOX_PATH = mkdtempSync(join(tmpdir(), 'portico-outbox-'));
    await expect(waitForMailTo('nobody@example.test', new Date(), 400)).rejects.toThrow(/no outbox message to nobody@example\.test/);
  });

  test('without PORTICO_OUTBOX_PATH it says so', async () => {
    delete process.env.PORTICO_OUTBOX_PATH;
    await expect(waitForMailTo('a@example.test', new Date(), 100)).rejects.toThrow(/PORTICO_OUTBOX_PATH not set/);
  });

  test('firstLink fails when the message has no such link', () => {
    expect(() => firstLink('no link here', '/account/claim')).toThrow(/no link containing/);
  });
});
