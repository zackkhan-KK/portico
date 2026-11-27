// Security 1 and 3 of docs/reviews/W2.2-round1.md, on a REAL Kestrel (TestServer enforces no request limits, so the .NET tests
// cannot show these). Each case prints what a visitor gets. Run: node post-evidence.mjs <case|all>
import https from 'node:https';
import tls from 'node:tls';

const HOST = '127.0.0.1', PORT = 7443, TENANT_HOST = 'lakeforest.localhost:7443', PATH = '/register/commercial_registration';
const MB = 1024 * 1024;

function summarize(res, text) {
  return `status ${res.statusCode}  content-type ${res.headers['content-type'] ?? '-'}  body: ${text.replace(/\s+/g, ' ').replace(/<style.*?<\/style>/g, '').slice(0, 260)}`;
}

function post(headers, writeBody) {
  return new Promise((resolve) => {
    const started = Date.now();
    const req = https.request({ host: HOST, port: PORT, path: PATH, method: 'POST', rejectUnauthorized: false, servername: 'lakeforest.localhost', headers: { Host: TENANT_HOST, ...headers } }, (res) => {
      let text = '';
      res.on('data', (c) => (text += c));
      res.on('end', () => resolve(`${summarize(res, text)}  (${Date.now() - started} ms)`));
    });
    req.on('error', (e) => resolve(`connection ended before an answer: ${e.code ?? e.message}  (${Date.now() - started} ms)`));
    writeBody(req);
  });
}

const boundary = '----w22evidence';
const filePartHead = (name, filename) => `--${boundary}\r\nContent-Disposition: form-data; name="${name}"; filename="${filename}"\r\nContent-Type: application/pdf\r\n\r\n`;
const tail = `\r\n--${boundary}--\r\n`;

const cases = {
  async 'urlencoded-5MB'() {
    const body = 'f.legal_name=' + 'x'.repeat(5 * MB);
    return post({ 'Content-Type': 'application/x-www-form-urlencoded', 'Content-Length': Buffer.byteLength(body) }, (req) => req.end(body));
  },
  async 'multipart-57MB-declared'() {
    const head = Buffer.from(filePartHead('f.documents', 'huge.pdf')), body = Buffer.alloc(57 * MB, 0x20), end = Buffer.from(tail);
    const length = head.length + body.length + end.length;
    return post({ 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Content-Length': length }, (req) => { req.write(head); req.write(body); req.end(end); });
  },
  async 'multipart-57MB-chunked'() {
    // No Content-Length: the declared-size guard cannot see it, the server's own limit has to stop it while the body is read.
    const head = Buffer.from(filePartHead('f.documents', 'huge.pdf')), end = Buffer.from(tail);
    return post({ 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Transfer-Encoding': 'chunked' }, (req) => {
      req.write(head);
      let sent = 0;
      const chunk = Buffer.alloc(1 * MB, 0x20);
      const pump = () => {
        while (sent < 57) { sent++; if (!req.write(chunk)) return req.once('drain', pump); }
        req.end(end);
      };
      pump();
    });
  },
  async 'multipart-100k-tiny-parts'() {
    const parts = [];
    for (let i = 0; i < 100_000; i++) parts.push(`--${boundary}\r\nContent-Disposition: form-data; name="f.x${i}"\r\n\r\n1\r\n`);
    const body = Buffer.from(parts.join('') + `--${boundary}--\r\n`);
    return post({ 'Content-Type': `multipart/form-data; boundary=${boundary}`, 'Content-Length': body.length }, (req) => req.end(body));
  },
  async 'slow-body-1-byte-per-second'() {
    // Declares 200 KB, sends one byte a second. Kestrel's minimum data rate (240 bytes/s after a 5 s grace) must cut it off.
    return new Promise((resolve) => {
      const started = Date.now();
      const socket = tls.connect({ host: HOST, port: PORT, rejectUnauthorized: false, servername: 'lakeforest.localhost' }, () => {
        socket.write(`POST ${PATH} HTTP/1.1\r\nHost: ${TENANT_HOST}\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: 204800\r\n\r\n`);
        const timer = setInterval(() => { if (!socket.destroyed) socket.write('a'); }, 1000);
        socket.on('close', () => clearInterval(timer));
      });
      let answer = '';
      socket.on('data', (d) => (answer += d.toString('latin1')));
      socket.on('close', () => resolve(`connection closed by the server after ${Math.round((Date.now() - started) / 1000)} s; ${answer ? 'it said: ' + answer.split('\r\n')[0] : 'with no response'}`));
      socket.on('error', (e) => resolve(`connection error after ${Math.round((Date.now() - started) / 1000)} s: ${e.code ?? e.message}`));
      setTimeout(() => { if (!socket.destroyed) { socket.destroy(); resolve('NOT CUT OFF within 60 s (client gave up)'); } }, 60_000);
    });
  },
};

const which = process.argv[2] ?? 'all';
for (const name of Object.keys(cases)) {
  if (which !== 'all' && which !== name) continue;
  console.log(`## ${name}\n${await cases[name]()}\n`);
}
