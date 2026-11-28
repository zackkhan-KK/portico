import { test, expect } from '../fixtures/test.ts';
import { ROUTES } from './routes.ts';
import { liveForm, syntheticValues } from './helpers.ts';
import { counts, rawRequest, slowBody, writeInPieces, writeOverTheCap } from '../lib/raw-http.ts';

/**
 * The public form's size and speed limits against the SERVED app (W2.2 review round 1, security 1 and 3). TestServer enforces no request
 * limits, and the first real-Kestrel run found a defect no in-process test could: a chunked 57 MB body reached the antiforgery filter,
 * which turned the server's 413 into a bare 400, so a visitor with files saw a blank page. These tests are the regression for that, and for
 * the rest of the limits, and they COUNT what the app stored (files, _staging, database rows) rather than trust a status line.
 * Needs: PORTICO_ATTACH_ROOT, DATABASE_URL and (optional, default 300) PORTICO_BODY_DEADLINE_SECONDS, the same names CI sets; see tests/lib/raw-http.ts and bin/count-probe.sh.
 */
const MB = 1024 * 1024;
const FORM = 'commercial_registration';
const PATH = ROUTES.publicForm(FORM);
const boundary = '----portico-limits';
const filePartHead = (name: string, filename: string) => `--${boundary}\r\nContent-Disposition: form-data; name="${name}"; filename="${filename}"\r\nContent-Type: application/pdf\r\n\r\n`;
const tail = `\r\n--${boundary}--\r\n`;

/** A valid PDF (starts and ends like one) of exactly `size` bytes. */
const pdf = (size: number) => {
  const head = Buffer.from('%PDF-1.4\n'), end = Buffer.from('\n%%EOF\n');
  const body = Buffer.alloc(size, 0x20);
  head.copy(body, 0);
  end.copy(body, size - end.length);
  return body;
};

test.describe('public form: request limits on the served app', () => {
  test.beforeEach(async ({ surfaces }) => surfaces.require(['ui:public-form', 'api:public-forms']));

  const run = async (testInfo: import('@playwright/test').TestInfo, baseURL: string | undefined) => ({
    baseURL: baseURL!,
    insecure: Boolean(testInfo.project.use.ignoreHTTPSErrors),
  });

  async function expectNothingStored(before: ReturnType<typeof counts>) {
    expect(counts(), 'files, _staging entries and database rows are exactly what they were').toEqual(before);
  }

  test('the count probe sees what the app stores: one valid small post is +1 submission, +1 document, +1 file', async ({ baseURL, request }, testInfo) => {
    // Every "nothing was stored" assertion below is only as good as the probe: this shows it can SEE a change.
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const form = await liveForm(request, FORM);
    const page = await rawRequest(base, insecure, 'GET', PATH, {});
    const cookie = (page.headers['set-cookie'] ?? []).map((c) => c.split(';')[0]).join('; ');
    const hidden = (name: string) => new RegExp(`<input[^>]*name="${name}"[^>]*value="([^"]*)"`).exec(page.text)?.[1] ?? '';
    const values = syntheticValues(form.fields.filter((f) => f.type !== 'file_multi'));
    const before = counts();
    const pieces: Buffer[] = [];
    const text = (name: string, value: string) => pieces.push(Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="${name}"\r\n\r\n${value}\r\n`));
    text('__RequestVerificationToken', hidden('__RequestVerificationToken'));
    text('idempotency_key', hidden('idempotency_key'));
    text('form_version', hidden('form_version'));
    for (const [key, value] of Object.entries(values)) if (value !== false) text(`f.${key}`, value === true ? 'on' : String(value));
    pieces.push(Buffer.from(filePartHead('f.documents', 'tiny.pdf')), pdf(1024), Buffer.from(`\r\n--${boundary}--\r\n`));
    const body = Buffer.concat(pieces);

    const res = await rawRequest(base, insecure, 'POST', PATH, { 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Content-Length': body.length, Cookie: cookie }, (req) => writeInPieces(req, [body]));

    expect(res.status).toBe(200);
    const after = counts();
    expect(after.submissions).toBe(before.submissions + 1);
    expect(after.documents).toBe(before.documents + 1);
    expect(after.files).toBe(before.files + 1);
  });

  test('a chunked 300 KB JSON post to the API is a 413 too: ONE limit for the form and for /api', async ({ baseURL }, testInfo) => {
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    // ONE valid JSON document of about 300 KB, sent as three chunks (a body that is not valid JSON would fail in the parser before the cap is reached, and prove nothing)
    const whole = Buffer.from(JSON.stringify({ email: 'nobody@example.test', password: 'x'.repeat(300 * 1024) }));
    const third = Math.ceil(whole.length / 3);
    const pieces = [whole.subarray(0, third), whole.subarray(third, 2 * third), whole.subarray(2 * third)];

    const res = await rawRequest(base, insecure, 'POST', '/api/auth/staff/login', { 'Content-Type': 'application/json', 'Transfer-Encoding': 'chunked' }, (req) => writeInPieces(req, pieces));

    expect(res.status).toBe(413);
    expect(res.headers['content-type']).toContain('json');
    expect(res.text).toContain('payload_too_large');
  });

  test('5 MB urlencoded is a complete 413 page in plain words and stores nothing, with NO Expect: 100-continue (a browser sends none)', async ({ baseURL }, testInfo) => {
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const before = counts();
    const body = 'f.legal_name=' + 'x'.repeat(5 * MB);

    // The whole 5 MB is on the wire when the server answers, as for a browser. The server reads and discards what it will not use (up to a bound) before it closes, so its close finds nothing
    // unread, no reset is sent, and the 413 arrives (W2.10, gap 27: this test used to need Expect: 100-continue to stay green, which hid that a visitor could see "connection reset").
    const res = await rawRequest(base, insecure, 'POST', PATH, { 'Content-Type': 'application/x-www-form-urlencoded', 'Content-Length': Buffer.byteLength(body) }, (req) => writeInPieces(req, [Buffer.from(body)]));

    expect(res.status).toBe(413);
    expect(res.headers['content-type']).toContain('text/html');
    expect(res.text).toContain('Nothing was saved');
    await expectNothingStored(before);
  });

  test('a CHUNKED urlencoded post to the form that goes just over 256 KB is a 413 (the cap for non-multipart bodies holds with no declared length)', async ({ baseURL }, testInfo) => {
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const before = counts();
    // Many ordinary-sized values (50 KB each), not one giant one: the point is the BODY cap, not the per-value limit. Six of them are 300 KB: over the 256 KB cap, and no more than
    // that. The server can only refuse this by reading it, and it answers having read what was sent; megabytes more (the first version sent 5 MB) are never read, stay in its
    // receive buffer, and turn its close into a reset that can overtake the 413 (W2.8.1). The client sends this much and WAITS for the answer (writeOverTheCap).
    const body = Buffer.from(Array.from({ length: 6 }, (_, n) => (n ? '&' : '') + `f.v${n}=` + 'x'.repeat(50_000)).join(''));

    const res = await rawRequest(base, insecure, 'POST', PATH, { 'Content-Type': 'application/x-www-form-urlencoded', 'Transfer-Encoding': 'chunked' }, (req) => writeOverTheCap(req, body));

    expect(res.status).toBe(413);
    expect(res.headers['content-type']).toContain('text/html');
    expect(res.text).toContain('Nothing was saved');
    expect(res.text).toContain('256 KB');
    await expectNothingStored(before);
  });

  for (const [how, headersFor] of [
    ['declared', (n: number) => ({ 'Content-Length': n })],
    ['chunked', () => ({ 'Transfer-Encoding': 'chunked' })],
  ] as const) {
    test(`a 1 MB JSON post (${how}) to staff sign-in is a 413 in the API's JSON, not read to the end`, async ({ baseURL }, testInfo) => {
      const { baseURL: base, insecure } = await run(testInfo, baseURL);
      const body = Buffer.from(JSON.stringify({ email: 'nobody@example.test', password: 'x'.repeat(MB) }));

      const res = await rawRequest(base, insecure, 'POST', '/api/auth/staff/login', { 'Content-Type': 'application/json', ...headersFor(body.length) }, (req) => writeInPieces(req, [body]));

      expect(res.status).toBe(413);
      expect(res.headers['content-type']).toContain('json');
      expect(res.text).toContain('payload_too_large');
    });
  }

  test('a 57 MB multipart post that declares its length is a complete 413 page and stores nothing, with NO Expect: 100-continue', async ({ baseURL }, testInfo) => {
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const before = counts();
    const head = Buffer.from(filePartHead('f.documents', 'huge.pdf')), body = pdf(57 * MB), end = Buffer.from(tail);

    const res = await rawRequest(base, insecure, 'POST', PATH,
      { 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Content-Length': head.length + body.length + end.length },
      (req) => writeInPieces(req, [head, body, end]));

    expect(res.status).toBe(413);
    expect(res.text).toContain('Nothing was saved');
    await expectNothingStored(before);
  });

  test('a 57 MB multipart post with NO declared length (chunked) is the same 413 page, not a blank 400', async ({ baseURL }, testInfo) => {
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const before = counts();
    const head = Buffer.from(filePartHead('f.documents', 'huge.pdf')), end = Buffer.from(tail), chunk = Buffer.alloc(MB, 0x20);

    const res = await rawRequest(base, insecure, 'POST', PATH, { 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Transfer-Encoding': 'chunked' }, (req) => {
      req.write(head);
      let sent = 0;
      const pump = () => {
        while (sent < 57) { sent++; if (!req.write(chunk)) { req.once('drain', pump); return; } }
        req.end(end);
      };
      pump();
    });

    expect(res.status).toBe(413);
    expect(res.headers['content-type']).toContain('text/html');
    expect(res.text).toContain('Nothing was saved');
    expect(res.text).toContain('56 MB');                 // it names the limit the server applied
    await expectNothingStored(before);
  });

  test('100 000 tiny parts are refused and store nothing', async ({ baseURL }, testInfo) => {
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const before = counts();
    const parts: string[] = [];
    for (let i = 0; i < 100_000; i++) parts.push(`--${boundary}\r\nContent-Disposition: form-data; name="f.x${i}"\r\n\r\n1\r\n`);
    const body = Buffer.from(parts.join('') + `--${boundary}--\r\n`);

    const res = await rawRequest(base, insecure, 'POST', PATH, { 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Content-Length': body.length }, (req) => writeInPieces(req, [body]));

    expect([400, 413]).toContain(res.status);
    expect(res.text).not.toContain('Submission received');
    await expectNothingStored(before);
  });

  test('a body sent a byte at a time is cut off by the server', async ({ baseURL }, testInfo) => {
    test.setTimeout(60_000);
    const { baseURL: base, insecure } = await run(testInfo, baseURL);

    const result = await slowBody(base, insecure, PATH);

    expect(result.cutOff, `the server held a one-byte-a-second body open for ${result.closedAfterSeconds} s`).toBe(true);
    expect(result.closedAfterSeconds).toBeLessThan(30);
  });

  test('a body dripped at about 300 bytes a second (above Kestrel\'s own floor) is ended by the body deadline', async ({ baseURL }, testInfo) => {
    // The framework's request timeout did not end this in 360 s on a real Kestrel (round 2, item 6); the pipeline's own deadline does.
    // PORTICO_BODY_DEADLINE_SECONDS is the app's Intake:BodyDeadlineSeconds (default 300), so a CI app may run with a short one.
    const deadline = Number(process.env.PORTICO_BODY_DEADLINE_SECONDS ?? 300);
    test.setTimeout((deadline + 90) * 1000);
    const { baseURL: base, insecure } = await run(testInfo, baseURL);

    const result = await slowBody(base, insecure, PATH, (deadline + 60) * 1000, 300);

    expect(result.cutOff, `the server held a 300 B/s body open for ${result.closedAfterSeconds} s`).toBe(true);
    expect(result.closedAfterSeconds).toBeGreaterThanOrEqual(Math.min(deadline - 5, 240));
    expect(result.closedAfterSeconds).toBeLessThanOrEqual(deadline + 30);
  });

  test('five files of exactly 10 MB each, a valid form, are accepted: 200, five document rows and five files', async ({ baseURL, request }, testInfo) => {
    test.setTimeout(120_000);
    const { baseURL: base, insecure } = await run(testInfo, baseURL);
    const form = await liveForm(request, FORM);
    const page = await rawRequest(base, insecure, 'GET', PATH, {});
    const cookie = (page.headers['set-cookie'] ?? []).map((c) => c.split(';')[0]).join('; ');
    const hidden = (name: string) => new RegExp(`<input[^>]*name="${name}"[^>]*value="([^"]*)"`).exec(page.text)?.[1] ?? '';
    const values = syntheticValues(form.fields.filter((f) => f.type !== 'file_multi'));
    const before = counts();

    const pieces: Buffer[] = [];
    const text = (name: string, value: string) => pieces.push(Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="${name}"\r\n\r\n${value}\r\n`));
    text('__RequestVerificationToken', hidden('__RequestVerificationToken'));
    text('idempotency_key', hidden('idempotency_key'));
    text('form_version', hidden('form_version'));
    for (const [key, value] of Object.entries(values)) if (value !== false) text(`f.${key}`, value === true ? 'on' : String(value));
    const file = pdf(10 * MB);
    for (let i = 1; i <= 5; i++) { pieces.push(Buffer.from(filePartHead('f.documents', `big-${i}.pdf`))); pieces.push(file); pieces.push(Buffer.from('\r\n')); }
    pieces.push(Buffer.from(`--${boundary}--\r\n`));
    const body = Buffer.concat(pieces);

    const res = await rawRequest(base, insecure, 'POST', PATH,
      { 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Content-Length': body.length, Cookie: cookie }, (req) => writeInPieces(req, [body]));

    expect(res.status, res.text.replace(/\s+/g, ' ').slice(0, 300)).toBe(200);
    expect(res.text).toContain('Submission received');
    const after = counts();
    expect(after.submissions).toBe(before.submissions + 1);
    expect(after.documents).toBe(before.documents + 5);
    expect(after.files).toBe(before.files + 5);
    expect(after.staging).toBe(before.staging);
  });
});
