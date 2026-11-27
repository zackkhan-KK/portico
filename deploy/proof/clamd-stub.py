"""clamd-stub.py   a stand-in for clamd that answers PING and VERSION with a signature database of a chosen age, so deploy/healthcheck.sh can be shown to go unhealthy on a stale one.
   python3 deploy/proof/clamd-stub.py <port> <hours old | garbage>
It speaks only what the health check asks (zPING, zVERSION), over TCP, and exits when killed. PROOF ONLY."""
import datetime, socketserver, sys

port, age = int(sys.argv[1]), sys.argv[2]
if age == 'garbage':
    version = 'ClamAV 1.5.4'
else:
    built = datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(hours=float(age))
    version = 'ClamAV 1.5.4/28165/' + built.strftime('%a %b %d %H:%M:%S %Y')


class H(socketserver.BaseRequestHandler):
    def handle(self):
        data = self.request.recv(64).strip(b'\0\n')
        if data in (b'zPING', b'PING'):
            self.request.sendall(b'PONG\0')
        elif data in (b'zVERSION', b'VERSION'):
            self.request.sendall(version.encode() + b'\0')


socketserver.ThreadingTCPServer.allow_reuse_address = True
with socketserver.ThreadingTCPServer(('0.0.0.0', port), H) as s:
    s.serve_forever()
