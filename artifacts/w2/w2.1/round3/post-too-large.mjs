// Posts a body larger than the limit to a REAL Kestrel instance (TestServer does not enforce the request-size
// limit, so this cannot be a WebApplicationFactory test) and prints what the visitor gets.
//   node post-too-large.mjs <base url> <path> <bytes> [form|json]
import https from 'node:https';

const [base, path, bytesArg, kind = 'form'] = process.argv.slice(2);
const bytes = Number(bytesArg);
const body = kind === 'json'
  ? JSON.stringify({ form: 'commercial_registration', version: 1, data: { legal_name: 'x'.repeat(bytes) } })
  : 'f.legal_name=' + 'x'.repeat(bytes);
const url = new URL(path, base);

const req = https.request(url, {
  method: 'POST',
  rejectUnauthorized: false,
  headers: { 'Content-Type': kind === 'json' ? 'application/json' : 'application/x-www-form-urlencoded', 'Content-Length': Buffer.byteLength(body) },
}, (res) => {
  let text = '';
  res.on('data', (c) => (text += c));
  res.on('end', () => {
    console.log(`status ${res.statusCode}  content-type ${res.headers['content-type']}`);
    console.log(text.replace(/\s+/g, ' ').slice(0, 400));
  });
});
req.on('error', (e) => console.log('request error:', e.code ?? e.message));
req.end(body);
