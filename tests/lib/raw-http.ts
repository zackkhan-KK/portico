import http from 'node:http';
import https from 'node:https';
import tls from 'node:tls';
import net from 'node:net';
import { execFileSync } from 'node:child_process';
import { readdirSync, statSync, existsSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Raw requests to the SERVED app, for what a browser cannot be made to send and the in-process test host cannot enforce: bodies with no
 * declared length, bodies past the server's limits, bodies sent too slowly. (ASP.NET's TestServer applies no request limits, so these can only
 * be shown against a real Kestrel.) Everything here talks to PORTICO_BASE_URL, the same origin the Playwright specs use.
 */
export type RawAnswer = { status: number; headers: http.IncomingHttpHeaders; text: string; ms: number };

function target(baseURL: string, ignoreHTTPSErrors: boolean) {
  const url = new URL(baseURL);
  const secure = url.protocol === 'https:';
  const port = Number(url.port || (secure ? 443 : 80));
  // *.localhost is resolved by browsers, not reliably by node: connect to loopback and keep the name for Host and SNI.
  const host = url.hostname.endsWith('.localhost') ? '127.0.0.1' : url.hostname;
  return { url, secure, port, host, rejectUnauthorized: !ignoreHTTPSErrors, hostHeader: url.host, servername: url.hostname };
}

/**
 * Writes buffers in 1 MB pieces, waiting for the socket to drain, and stops quietly when the server has already answered and closed
 * (an early 413 does exactly that). Writing 57 MB in one go races the server's close and can turn a good 413 into a reset.
 */
export function writeInPieces(req: http.ClientRequest, buffers: Buffer[]): void {
  const queue = buffers.flatMap((b) => { const out: Buffer[] = []; for (let i = 0; i < b.length; i += 1 << 20) out.push(b.subarray(i, i + (1 << 20))); return out; });
  let i = 0;
  const started = { value: false };
  const pump = () => {
    started.value = true;
    while (i < queue.length) {
      if (req.destroyed || req.writableEnded) return;
      const ok = req.write(queue[i++]!);
      if (!ok) { req.once('drain', pump); return; }
    }
    if (!req.destroyed && !req.writableEnded) req.end();
  };
  // With "Expect: 100-continue" the body is sent only once the server says go; a server that refuses on the headers alone (a declared length
  // over the limit) answers 413 without a single body byte on the wire, so there is nothing to race the close.
  if (String(req.getHeader('expect') ?? '').toLowerCase() === '100-continue') {
    req.once('continue', pump);
    req.flushHeaders();
    setTimeout(() => { if (!started.value && !req.destroyed) pump(); }, 5000).unref();
    return;
  }
  pump();
}

/**
 * One request, ONE attempt. There is deliberately no retry (it used to retry a reset three times, which turned a lost answer into a pass most of the time and a failure some of the time).
 *
 * What a reset means here, and why this function does not hide it: a server that answers 413 on a body it will not read and then closes, while bytes the client has already sent
 * sit unread in its receive buffer, makes the kernel send RST, and the RST can overtake the 413 on its way to the client (measured: ECONNRESET/EPIPE with ZERO response bytes read,
 * so no handler order can recover the answer). The handler is attached with the request, before any write, and an error on the WRITE side after the answer has been received is
 * ignored (the server closing on an unread body), but a reset BEFORE any answer is a failure, and so is an answer that breaks off. The tests avoid the race by construction instead:
 * a body the server refuses on its headers is sent only after `100 Continue` (writeInPieces), and a body the server can only refuse by reading (no declared length) is sent as the
 * smallest amount that is over the cap, then the client waits for the answer (writeOverTheCap).
 */
export function rawRequest(
  baseURL: string,
  ignoreHTTPSErrors: boolean,
  method: string,
  path: string,
  headers: Record<string, string | number>,
  writeBody?: (req: http.ClientRequest) => void,
): Promise<RawAnswer> {
  const t = target(baseURL, ignoreHTTPSErrors);
  return new Promise((resolve, reject) => {
    const started = Date.now();
    const options = { host: t.host, port: t.port, path, method, headers: { Host: t.hostHeader, ...headers }, rejectUnauthorized: t.rejectUnauthorized, servername: t.servername };
    let answered = false;
    const req = (t.secure ? https : http).request(options, (res) => {
      answered = true;
      const chunks: Buffer[] = [];
      res.on('data', (c: Buffer) => chunks.push(c));
      res.on('error', reject);                                                       // an answer that breaks off is a failure
      res.on('end', () => {
        resolve({ status: res.statusCode ?? 0, headers: res.headers, text: Buffer.concat(chunks).toString('utf8'), ms: Date.now() - started });
        req.destroy();                                                               // a request the client left open (see writeOverTheCap) is over now
      });
    });
    req.on('error', (e) => { if (!answered) reject(e); });   // after the answer, a reset on the write side is only the server closing on an unread body
    writeBody ? writeBody(req) : req.end();
  });
}

/**
 * For a body the server can refuse only by READING it (no declared length: a chunked post over a cap): sends `bytes` of body in ONE chunk, which must be just over the cap, and does
 * NOT end the request. The server counts, refuses and answers having consumed what was sent, so nothing of ours is left unread to turn its close into a reset; rawRequest ends the
 * request once the answer is in. (Sending megabytes the server will never read is what raced the close.)
 */
export function writeOverTheCap(req: http.ClientRequest, body: Buffer): void {
  req.write(body);
}

/** Sends a declared-length body one byte per second and reports how the server ended it. Resolves with the seconds it took. */
export function slowBody(baseURL: string, ignoreHTTPSErrors: boolean, path: string, giveUpAfterMs = 40_000, bytesPerSecond = 1): Promise<{ closedAfterSeconds: number; firstLine: string; cutOff: boolean }> {
  const t = target(baseURL, ignoreHTTPSErrors);
  return new Promise((resolve) => {
    const started = Date.now();
    let answer = '';
    let settled = false;
    const done = (cutOff: boolean) => {
      if (settled) return;
      settled = true;
      clearInterval(timer);
      clearTimeout(giveUp);
      socket.destroy();
      resolve({ closedAfterSeconds: Math.round((Date.now() - started) / 1000), firstLine: answer.split('\r\n')[0] ?? '', cutOff });
    };
    // A multipart body that has begun a file part, so the bytes that follow are file content the server keeps reading for (not a malformed body it can refuse at once).
    const onConnect = () => {
      socket.write(`POST ${path} HTTP/1.1\r\nHost: ${t.hostHeader}\r\nContent-Type: multipart/form-data; boundary=drip\r\nContent-Length: 10485760\r\n\r\n`);
      socket.write('--drip\r\nContent-Disposition: form-data; name="f.documents"; filename="slow.pdf"\r\nContent-Type: application/pdf\r\n\r\n');
    };
    const socket: net.Socket = t.secure
      ? tls.connect({ host: t.host, port: t.port, rejectUnauthorized: t.rejectUnauthorized, servername: t.servername }, onConnect)
      : net.connect({ host: t.host, port: t.port }, onConnect);
    // bytesPerSecond in ten bursts a second, so a rate above Kestrel's 240 B/s floor really is above it at every moment
    const burst = Buffer.alloc(Math.max(1, Math.round(bytesPerSecond / (bytesPerSecond >= 10 ? 10 : 1))), 0x61);
    const timer = setInterval(() => { if (!socket.destroyed) socket.write(burst); }, bytesPerSecond >= 10 ? 100 : 1000);
    const giveUp = setTimeout(() => done(false), giveUpAfterMs);
    socket.on('data', (d) => (answer += d.toString('latin1')));
    socket.on('close', () => done(true));
    socket.on('error', () => done(true));
  });
}

/** What the app has stored: files under its attachment root, entries in _staging, and database rows. */
export type Counts = { files: number; staging: number; submissions: number; documents: number; intents: number };

function walk(dir: string): number {
  let n = 0;
  for (const name of readdirSync(dir)) {
    const p = join(dir, name);
    n += statSync(p).isDirectory() ? walk(p) : 1;
  }
  return n;
}

/**
 * The counts, or an error that says what to set. The test runner must be able to see the served app's storage and database: set
 * PORTICO_ATTACH_ROOT to the app's Attachments:RootPath, and DATABASE_URL (read with psql) to the app's database. These two names (and
 * PORTICO_BODY_DEADLINE_SECONDS) are the ones CI sets and bin/count-probe.sh checks. A test that cannot count FAILS: it never silently
 * skips the part that proves "nothing was stored".
 */
export function counts(): Counts {
  const root = process.env.PORTICO_ATTACH_ROOT;
  if (!root || !existsSync(root)) throw new Error('PORTICO_ATTACH_ROOT must name the served app\'s Attachments:RootPath (a directory this runner can read).');
  const staging = existsSync(join(root, '_staging')) ? readdirSync(join(root, '_staging')).length : 0;
  const files = walk(root) - staging;
  const sql = 'select (select count(*) from submission) || \'|\' || (select count(*) from submission_document) || \'|\' || (select count(*) from upload_intent)';
  if (!process.env.DATABASE_URL) throw new Error('DATABASE_URL must name the served app\'s database (read with psql) so the test can count rows.');
  const out = execFileSync('psql', [process.env.DATABASE_URL, '-Atc', sql], { encoding: 'utf8' });
  const [submissions, documents, intents] = out.trim().split('|').map(Number);
  return { files, staging, submissions: submissions!, documents: documents!, intents: intents! };
}
