// The scan paths against the REAL clamd (a ClamAV container), end to end through the public form and the staff API. Not part of main's suite: the driver
// (real-clamd-paths.sh) copies this file into main's tests/e2e and runs it there, with the app served from w2.4-scanner and the worker on.
//
//   infected    an upload that ClamAV calls infected becomes `infected`, is refused to staff (403 document_not_released), and a second scan request is a 409.
//   clamd down  with the daemon stopped the file stays `pending` (audited as scan_failed, never clean) and cannot be downloaded; when the daemon is back it becomes
//               `clean` and is served.
//
// The EICAR string is detected by ClamAV in a standalone file or as an archive member, not inside a PDF, JPEG or PNG, and the form only takes those and docx: so the
// infected file is a docx (a zip the application accepts) carrying EICAR as one more part (artifacts/w2/w2.4/scripts/eicar_docx.py).
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { queryRows } from '../lib/db.ts';
import { fillForm, liveForm, syntheticValues, tinyPdf } from './helpers.ts';

const FORM = 'commercial_registration';
const CONTAINER = process.env.CLAMD_CONTAINER ?? 'portico-w24-clamd';
const CLAMD_PORT = process.env.CLAMD_PORT ?? '55310';
const HERE = process.env.CLAMD_SCRIPTS ?? '.';

const sh = (cmd: string, args: string[]) => execFileSync(cmd, args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
const ping = (wait: number) => { try { sh('python3', [`${HERE}/clamd_ping.py`, '--wait', String(wait)]); return true; } catch { return false; } };

function documentFor(legalName: string) {
  const lit = legalName.replace(/'/g, "''");
  return queryRows<{ id: string; scan_status: string }>(
    `select d.id, d.scan_status from submission_document d join submission s on s.id = d.submission_id where s.data->>'legal_name' = '${lit}'`)[0];
}
const auditFor = (id: string) => queryRows<{ action: string; detail: string }>(`select action, coalesce(after->>'detail', '') as detail from audit_event where entity_id = '${id}' order by id`);

async function waitForStatus(id: string, wanted: (s: string) => boolean, seconds: number) {
  const until = Date.now() + seconds * 1000;
  let status = '';
  do {
    status = queryRows<{ scan_status: string }>(`select scan_status from submission_document where id = '${id}'`)[0]!.scan_status;
    if (wanted(status)) return status;
    await new Promise((r) => setTimeout(r, 1000));
  } while (Date.now() < until);
  return status;
}

async function register(page: import('@playwright/test').Page, request: import('@playwright/test').APIRequestContext, file: { name: string; mimeType: string; buffer: Buffer }) {
  const form = await liveForm(request, FORM);
  const values = syntheticValues(form.fields);
  await page.goto(ROUTES.publicForm(FORM));
  await fillForm(page, form.fields, values);
  const files = form.fields.find((f) => f.type === 'file_multi')!;
  await page.getByLabel(files.label, { exact: true }).setInputFiles([file]);
  await page.getByRole('button', { name: /submit|register/i }).click();
  await expect(page.getByRole('heading', { level: 1 })).toContainText(/received|thank you|submitted/i);
  const doc = documentFor(String(values.legal_name));
  expect(doc, 'the uploaded file is a document row').toBeDefined();
  return doc!.id;
}

test.describe('the scan worker against the real clamd', () => {
  test.setTimeout(300_000);

  test('an upload ClamAV calls infected becomes infected, is never served, and asking again is a 409', async ({ page, request, as }) => {
    test.skip(!ping(5), 'clamd is not running');
    const eicar = { name: 'registration.docx', mimeType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document', buffer: readFileSync(process.env.EICAR_DOCX!) };
    const id = await register(page, request, eicar);

    const status = await waitForStatus(id, (s) => s !== 'pending', 90);
    expect(status).toBe('infected');
    const audit = auditFor(id);
    expect(audit.find((a) => a.action === 'document.scan_status_set')?.detail).toContain('Eicar-Test-Signature');

    const reviewer = await as('staff_reviewer');
    const download = await reviewer.get(`/api/staff/documents/${id}/download`);
    expect(download.status()).toBe(403);
    expect(await download.text()).toContain('document_not_released');
    const viewer = await as('staff_viewer');
    expect((await viewer.get(`/api/staff/documents/${id}/download`)).status()).toBe(403);
    const again = await reviewer.post(`/api/staff/documents/${id}/scan`);
    expect(again.status()).toBe(409);
    expect(await again.text()).toContain('scan_already_decided');
    expect(queryRows<{ scan_status: string }>(`select scan_status from submission_document where id = '${id}'`)[0]!.scan_status).toBe('infected');
  });

  test('with clamd down the file stays pending and is not served; with clamd back it becomes clean and is', async ({ page, request, as }) => {
    test.skip(!ping(5), 'clamd is not running');
    const pdf = tinyPdf('proof.pdf', 7);
    sh('docker', ['stop', CONTAINER]);                                           // the daemon goes away (the container is --rm: it is gone)
    let id = '';
    try {
      id = await register(page, request, pdf);

      // Several worker passes while the daemon is down: it is tried (audited once per pause), and never cleared.
      const status = await waitForStatus(id, (s) => s !== 'pending', 20);
      expect(status, 'with clamd down nothing may decide the file').toBe('pending');
      const reviewer = await as('staff_reviewer');
      const refused = await reviewer.get(`/api/staff/documents/${id}/download`);
      expect(refused.status()).toBe(403);
      expect(await refused.text()).toContain('document_not_released');
      expect(auditFor(id).some((a) => a.action === 'document.scan_failed' && /^(unreachable|timeout)/.test(a.detail)), 'the failed attempt is audited with its reason').toBe(true);
      expect(auditFor(id).some((a) => a.action === 'document.scan_status_set')).toBe(false);
    } finally {
      sh('docker', ['run', '--rm', '-d', '--name', CONTAINER, '-p', `127.0.0.1:${CLAMD_PORT}:3310`, 'clamav/clamav-debian:stable']);
    }
    expect(ping(120), 'the daemon is back').toBe(true);

    // The failed attempt paused this document for a minute: the worker comes back for it after that, and the daemon being up is enough.
    expect(await waitForStatus(id, (s) => s !== 'pending', 180)).toBe('clean');
    const served = await (await as('staff_reviewer')).get(`/api/staff/documents/${id}/download`);
    expect(served.status()).toBe(200);
    expect((await served.body()).subarray(0, 5).toString()).toBe('%PDF-');
  });
});
