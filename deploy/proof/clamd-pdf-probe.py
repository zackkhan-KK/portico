"""clamd-pdf-probe.py   what the deployed clamd configuration detects, case by case, through INSTREAM (the way the application's scan worker sends a file).

env: CLAMD_PORT (127.0.0.1, default 55311).  Exit 0 when every case gave the verdict EXPECTED below, 1 otherwise.

The EICAR test string is a signature for a WHOLE FILE (ClamAV matches it as a file of its own, or as one member an archive unpacks), so it is the right probe for "does
clamd unpack and look at this container" and the wrong one for "does clamd catch malicious PDF content": the second needs real malware samples, which this repository does
not carry and a pilot would test with its scanner vendor's own samples. The cases:
  control    the EICAR file itself                              (must be FOUND, or the daemon has no signatures and every other line means nothing)
  pdf-text   the string pasted into a PDF's body                (W2's case: OK, it is not a member ClamAV extracts)
  pdf-stream the string as an uncompressed stream object        (a decoded PDF stream is scanned as a file of its own)
  pdf-flate  the string as a FlateDecode stream object          (clamd inflates it and scans the result)
  pdf-embedded  the string as a PDF embedded file (/EmbeddedFile)
  docx       a docx (zip) with the string as one more part      (zip members are scanned)
  zip-bomb   a small zip that unpacks past MaxScanSize          (flagged by AlertExceedsMax, not OK)
  pdf-encrypted  a PDF that declares /Encrypt                   (AlertEncryptedDoc)
  clean-pdf  a small clean PDF                                  (must be OK, or the others prove nothing)
"""
import os, socket, struct, sys, zlib, zipfile, io

PORT = int(os.environ.get('CLAMD_PORT', '55311'))
EICAR = b'X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*'


def ask(data: bytes) -> str:
    s = socket.create_connection(('127.0.0.1', PORT), 10)
    s.settimeout(60)
    s.sendall(b'zINSTREAM\0')
    for i in range(0, len(data), 1 << 20):
        chunk = data[i:i + (1 << 20)]
        s.sendall(struct.pack('>I', len(chunk)) + chunk)
    s.sendall(struct.pack('>I', 0))
    return s.recv(400).decode(errors='replace').strip('\0\n')


def pdf(objs: str, extra_trailer: str = '') -> bytes:
    return ('%PDF-1.7\n' + objs + 'trailer<</Root 1 0 R' + extra_trailer + '>>\n%%EOF\n').encode('latin1')


def obj_stream(n: int, body: bytes, dict_extra: str = '') -> bytes:
    return b'%d 0 obj<</Length %d%s>>stream\n' % (n, len(body), dict_extra.encode()) + body + b'\nendstream endobj\n'


def raw_pdf(*parts: bytes, trailer: bytes = b'trailer<</Root 1 0 R>>\n') -> bytes:
    return b'%PDF-1.7\n1 0 obj<</Type/Catalog>>endobj\n' + b''.join(parts) + trailer + b'%%EOF\n'


def docx(extra: bytes) -> bytes:
    b = io.BytesIO()
    with zipfile.ZipFile(b, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr('[Content_Types].xml', '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="txt" ContentType="text/plain"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
        z.writestr('word/document.xml', '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>registration</w:t></w:r></w:p></w:body></w:document>')
        z.writestr('docProps/note.txt', extra)
    return b.getvalue()


def zip_bomb() -> bytes:
    b = io.BytesIO()
    with zipfile.ZipFile(b, 'w', zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for i in range(4):   # 4 x 40 MB of zeros: about 40 KB on the wire, 160 MB unpacked, past MaxScanSize (100M)
            z.writestr(f'part{i}.bin', b'\0' * (40 << 20))
    return b.getvalue()


def encrypted_pdf() -> bytes:
    """A well-formed PDF that declares the Standard security handler (ClamAV only recognises an encrypted PDF whose catalog, xref and trailer parse)."""
    hx = lambda b: b'<' + b.hex().encode() + b'>'
    return (b'%PDF-1.4\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n'
            b'3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] >>\nendobj\n'
            b'4 0 obj\n<< /Filter /Standard /V 1 /R 2 /O ' + hx(b'\x01' * 32) + b' /U ' + hx(b'\x02' * 32) + b' /P -4 >>\nendobj\n'
            b'xref\n0 5\n0000000000 65535 f \n0000000009 00000 n \n0000000058 00000 n \n0000000115 00000 n \n0000000185 00000 n \n'
            b'trailer\n<< /Size 5 /Root 1 0 R /Encrypt 4 0 R /ID [' + hx(b'\x03' * 16) + b' ' + hx(b'\x03' * 16) + b'] >>\nstartxref\n300\n%%EOF\n')


CASES = [
    # name, bytes, the verdict we expect (a prefix of the clamd reply)
    ('control', EICAR, 'FOUND'),
    ('clean-pdf', raw_pdf(obj_stream(2, b'q 0 0 m 10 10 l S Q')), 'OK'),
    ('pdf-text', pdf('1 0 obj<</Type/Catalog>>endobj\n' + EICAR.decode() + '\n'), 'OK'),
    ('pdf-stream', raw_pdf(obj_stream(2, EICAR)), 'FOUND'),
    ('pdf-flate', raw_pdf(obj_stream(2, zlib.compress(EICAR), '/Filter/FlateDecode')), 'FOUND'),
    ('pdf-embedded', raw_pdf(obj_stream(2, zlib.compress(EICAR), '/Type/EmbeddedFile/Filter/FlateDecode'),
                             b'3 0 obj<</Type/Filespec/F(note.txt)/EF<</F 2 0 R>>>>endobj\n'), 'FOUND'),
    ('docx', docx(EICAR), 'FOUND'),
    ('zip-bomb', zip_bomb(), 'FOUND'),
    ('pdf-encrypted', encrypted_pdf(), 'FOUND'),
]

bad = 0
for name, data, want in CASES:
    try:
        got = ask(data)
    except OSError as e:
        got = f'ERROR {e}'
    ok = got.rstrip().endswith(want) or (want == 'OK' and got.endswith('OK'))
    bad += 0 if ok else 1
    print(f'{name:14} {len(data):>10} bytes  {got:60} expected {want:5} {"ok" if ok else "MISMATCH"}')
print('every case gave the expected verdict' if not bad else f'{bad} case(s) did not give the expected verdict')
sys.exit(1 if bad else 0)
