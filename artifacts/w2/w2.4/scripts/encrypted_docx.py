"""encrypted_docx.py <out dir>   writes three Word documents the application's sniffer ACCEPTS by their structure (a zip with [Content_Types].xml declaring word/document.xml as the main
part of a plain document, and word/document.xml), differing only in encryption:
  plain.docx            nothing encrypted (the control: clamd must say OK).
  encrypted-extra.docx  an extra part, word/secret.txt, is stored encrypted (ZipCrypto, password 'open sesame'); the rest is readable.
  encrypted-body.docx   word/document.xml itself is encrypted, so no reader can open the document body without the password.
Needs the `zip` command (it writes the encrypted entries; Python's zipfile can only read them)."""
import os, shutil, subprocess, sys, zipfile

out = sys.argv[1]
os.makedirs(out, exist_ok=True)
CT = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
      '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
      '<Default Extension="xml" ContentType="application/xml"/>'
      '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
DOC = ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'
       '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>hello</w:t></w:r></w:p></w:body></w:document>')

def plain(path, with_body=True):
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr('[Content_Types].xml', CT)
        if with_body: z.writestr('word/document.xml', DOC)

def add_encrypted(path, name, text):
    work = os.path.join(out, '_work'); os.makedirs(os.path.join(work, os.path.dirname(name)), exist_ok=True)
    open(os.path.join(work, name), 'w').write(text)
    subprocess.run(['zip', '-q', '-P', 'open sesame', os.path.abspath(path), name], cwd=work, check=True)
    shutil.rmtree(work)

plain(os.path.join(out, 'plain.docx'))
plain(os.path.join(out, 'encrypted-extra.docx')); add_encrypted(os.path.join(out, 'encrypted-extra.docx'), 'word/secret.txt', 'a secret part')
plain(os.path.join(out, 'encrypted-body.docx'), with_body=False); add_encrypted(os.path.join(out, 'encrypted-body.docx'), 'word/document.xml', DOC)
print('wrote plain.docx, encrypted-extra.docx and encrypted-body.docx in', out)
