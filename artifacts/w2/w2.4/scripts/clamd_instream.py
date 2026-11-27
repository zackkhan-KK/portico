"""clamd_instream.py <file> [<file> ...]   sends each file to clamd at 127.0.0.1:$CLAMD_PORT (default 55310) with INSTREAM and prints what clamd answers.
Exit 0 always (it reports; it does not judge), so a wrapper can stamp the exact reply."""
import os, socket, struct, sys
port = int(os.environ.get('CLAMD_PORT', '55310'))
for path in sys.argv[1:]:
    data = open(path, 'rb').read()
    s = socket.create_connection(('127.0.0.1', port), 5)
    s.sendall(b'zINSTREAM\0' + struct.pack('>I', len(data)) + data + struct.pack('>I', 0))
    print(os.path.basename(path), '->', s.recv(200).decode().strip('\0\n'))
