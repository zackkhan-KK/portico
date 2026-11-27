"""eicar_docx.py <out.docx> [--ask-clamd]   writes a .docx the application accepts as a Word document (its [Content_Types].xml declares word/document.xml as the main part,
no embeddings, no macro, no external relationship) that carries the EICAR test string as one more part, so ClamAV, which unpacks archives, calls it infected.
(The public form only takes PDF, JPEG, PNG and docx by content, and ClamAV does not flag the EICAR string inside a PDF, JPEG or PNG: only a standalone file or an archive member.)
With --ask-clamd it also sends the file to the clamd at 127.0.0.1:$CLAMD_PORT (default 55310) and prints the reply."""
import os, socket, struct, sys, zipfile
EICAR = b'X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*'
out = sys.argv[1]
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    z.writestr('[Content_Types].xml', '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="txt" ContentType="text/plain"/>'
               '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
    z.writestr('word/document.xml', '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>registration</w:t></w:r></w:p></w:body></w:document>')
    z.writestr('docProps/note.txt', EICAR)
if '--ask-clamd' in sys.argv:
    data = open(out, 'rb').read()
    s = socket.create_connection(('127.0.0.1', int(os.environ.get('CLAMD_PORT', '55310'))), 5)
    s.sendall(b'zINSTREAM\0' + struct.pack('>I', len(data)) + data + struct.pack('>I', 0))
    print('docx carrying EICAR ->', s.recv(200).decode().strip('\0\n'))
