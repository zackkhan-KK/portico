"""clamd_ping.py [--wait SECONDS] [--eicar-in-pdf]   exit 0 when clamd at 127.0.0.1:$CLAMD_PORT (default 55310) answers PONG; with --eicar-in-pdf also prints what INSTREAM says about a PDF carrying the EICAR string."""
import os, socket, struct, sys, time
port = int(os.environ.get('CLAMD_PORT', '55310'))
wait = float(sys.argv[sys.argv.index('--wait') + 1]) if '--wait' in sys.argv else 0
deadline = time.time() + wait
while True:
    try:
        s = socket.create_connection(('127.0.0.1', port), 2); s.sendall(b'zPING\0'); ok = s.recv(10).startswith(b'PONG')
    except OSError:
        ok = False
    if ok or time.time() >= deadline: break
    time.sleep(2)
if not ok: print('clamd does not answer'); sys.exit(1)
if '--eicar-in-pdf' in sys.argv:
    eicar = b'X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*'
    data = b'%PDF-1.4\n1 0 obj<</Type/Catalog>>endobj\n' + eicar + b'\ntrailer<</Root 1 0 R>>\n%%EOF\n'
    s = socket.create_connection(('127.0.0.1', port), 5)
    s.sendall(b'zINSTREAM\0' + struct.pack('>I', len(data)) + data + struct.pack('>I', 0))
    print('pdf carrying EICAR ->', s.recv(200).decode().strip('\0\n'))
print('clamd answers PONG')
