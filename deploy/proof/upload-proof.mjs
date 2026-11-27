// PROOF HELPER for the clamd-down proof (deploy/proof/prove.sh). Two commands against a SERVED app:
//   node deploy/proof/upload-proof.mjs upload   <base url>                         register a business with ONE PDF through the public form; prints JSON
//   node deploy/proof/upload-proof.mjs download <base url> <accounts.json> <document id> [--sha <sha256 of the uploaded bytes>]
//                                                signs a reviewer in (password + TOTP) and GETs /api/staff/documents/{id}/download; prints JSON
// Neither command talks to the database: prove.sh reads scan_status itself. TLS verification is off (the proof's certificate is self-signed; loopback only).
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { freshTotp } from '../../tests/lib/totp.ts';
import { syntheticValues } from '../../tests/lib/forms.ts';

const { request } = createRequire(new URL('../../tests/package.json', import.meta.url))('@playwright/test');
const [cmd, base, ...rest] = process.argv.slice(2);
if (!cmd || !base) { console.error('usage: upload-proof.mjs upload <base> | download <base> <accounts.json> <document id> [--sha <hex>]'); process.exit(64); }
if (!/^https:\/\/[a-z0-9-]+(\.[a-z0-9-]+)*\.localhost(:\d+)?$/.test(base)) { console.error('refusing: the base URL must be https://<tenant>[.<base>].localhost[:port] (a loopback proof host)'); process.exit(64); }
const ctx = await request.newContext({ baseURL: base, ignoreHTTPSErrors: true });

if (cmd === 'upload') {
  const formRes = await ctx.get('/api/public/forms/commercial_registration');
  if (formRes.status() !== 200) throw new Error(`form: ${formRes.status()}`);
  const form = await formRes.json();
  const fields = (form.schema ?? form).sections.flatMap((s) => s.fields);
  const file = fields.find((f) => f.type === 'file_multi');
  if (!file) throw new Error('the form has no file field: this build has no attachments');
  const values = syntheticValues(fields);
  const page = await ctx.get('/register/commercial_registration');
  const html = await page.text();
  const hidden = (name) => {
    const tag = [...html.matchAll(/<input\b[^>]*>/gi)].map((m) => m[0]).find((t) => new RegExp(`name="${name}"`).test(t));
    const v = tag?.match(/\bvalue="([^"]*)"/)?.[1];
    if (v === undefined) throw new Error(`the page has no hidden input ${name}`);
    return v;
  };
  // a valid small PDF: starts with %PDF-, ends with %%EOF, padded so it is not trivially tiny
  const bytes = Buffer.concat([Buffer.from('%PDF-1.4\n% portico deploy proof\n'), Buffer.alloc(2048, 0x20), Buffer.from('\n%%EOF\n')]);
  const multipart = { form_version: hidden('form_version'), idempotency_key: hidden('idempotency_key'), __RequestVerificationToken: hidden('__RequestVerificationToken') };
  for (const [k, v] of Object.entries(values)) if (v !== false) multipart[`f.${k}`] = v === true ? 'on' : String(v);
  multipart['f.' + file.key] = { name: 'lease.pdf', mimeType: 'application/pdf', buffer: bytes };
  const res = await ctx.post('/register/commercial_registration', { multipart, maxRedirects: 0, failOnStatusCode: false });
  const text = await res.text();
  const reference = text.match(/class="reference">([^<]+)</)?.[1] ?? null;
  console.log(JSON.stringify({ status: res.status(), reference, legal_name: values.legal_name, bytes: bytes.length, sha256: createHash('sha256').update(bytes).digest('hex') }));
  process.exit(res.status() === 200 && reference ? 0 : 1);
}

if (cmd === 'download') {
  const [accountsFile, id, ...flags] = rest;
  const accounts = JSON.parse(readFileSync(accountsFile, 'utf8'));
  const staff = accounts.staff.staff_reviewer;
  const login = await ctx.post('/api/auth/staff/login', { data: { email: staff.email, password: staff.password } });
  if (login.status() !== 200) throw new Error(`staff login ${login.status()}: ${(await login.text()).slice(0, 200)}`);
  const mfa = await ctx.post('/api/auth/staff/mfa/verify', { data: { code: await freshTotp(staff.totpSecret) } });
  if (mfa.status() !== 204) throw new Error(`staff MFA ${mfa.status()}: ${(await mfa.text()).slice(0, 200)}`);
  const res = await ctx.get(`/api/staff/documents/${id}/download`, { timeout: 60_000 });
  const body = await res.body();
  const ct = res.headers()['content-type'] ?? '';
  const out = { status: res.status(), content_type: ct, bytes: body.length, sha256: createHash('sha256').update(body).digest('hex') };
  if (ct.includes('json')) out.error = JSON.parse(body.toString('utf8') || '{}').error ?? null;
  const want = flags[0] === '--sha' ? flags[1] : null;
  out.is_the_uploaded_file = want ? out.sha256 === want : null;
  console.log(JSON.stringify(out));
  process.exit(0);
}
console.error(`unknown command ${cmd}`); process.exit(64);
