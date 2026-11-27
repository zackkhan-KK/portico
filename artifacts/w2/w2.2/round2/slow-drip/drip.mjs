// Round 2 item 6: a body that arrives just FAST ENOUGH to stay above Kestrel's minimum data rate (240 bytes/s after a 5 s grace), so only the
// request timeout (5 minutes) can end it. Sends ~300 bytes a second against a declared 10 MB multipart body and reports how and when the server ends it.
//   node drip.mjs <host> <port> <hostHeader> <maxSeconds>
import tls from 'node:tls';
import { execFileSync } from 'node:child_process';

const [host, port, hostHeader, maxSeconds = '360'] = process.argv.slice(2);
const sha = execFileSync('git', ['rev-parse', 'HEAD'], { encoding: 'utf8' }).trim();
console.log(sha);
console.log(`command: node drip.mjs ${host} ${port} ${hostHeader} ${maxSeconds}`);
const started = Date.now();
const boundary = '----drip';
let answer = '';
let sent = 0;
let ended = false;
const finish = (how) => {
  if (ended) return;
  ended = true;
  clearInterval(timer);
  console.log(`result: ${how} after ${((Date.now() - started) / 1000).toFixed(1)} s, ${sent} body bytes sent (${(sent / ((Date.now() - started) / 1000)).toFixed(0)} B/s on average)`);
  console.log(`server said: ${answer.split('\r\n')[0] || '(nothing before it closed the connection)'}`);
  socket.destroy();
};
const socket = tls.connect({ host, port: Number(port), rejectUnauthorized: false, servername: hostHeader.split(':')[0] }, () => {
  socket.write(`POST /register/commercial_registration HTTP/1.1\r\nHost: ${hostHeader}\r\nContent-Type: multipart/form-data; boundary=${boundary}\r\nContent-Length: 10485760\r\n\r\n`);
  socket.write(`--${boundary}\r\nContent-Disposition: form-data; name="f.documents"; filename="slow.pdf"\r\nContent-Type: application/pdf\r\n\r\n`);
});
const chunk = Buffer.alloc(30, 0x20);
const timer = setInterval(() => { if (!socket.destroyed && !ended) { sent += chunk.length; socket.write(chunk); } }, 100);   // 30 bytes every 100 ms = 300 B/s
socket.on('data', (d) => { answer += d.toString('latin1'); });
socket.on('close', () => finish('closed by the server'));
socket.on('error', (e) => finish(`connection error ${e.code ?? e.message}`));
setTimeout(() => finish(`NOT CUT OFF within ${maxSeconds} s (the client gave up)`), Number(maxSeconds) * 1000);
