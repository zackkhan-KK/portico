"""encrypted_pdfs.py <out dir>   writes the two real encrypted PDFs the W2.7 evidence uses (pypdf, RC4 128-bit, no third-party crypto needed):
  user-password.pdf    opened only with a password (a user password is set): a reader prompts, ClamAV cannot look inside it.
  owner-only.pdf       an owner password only (the user password is empty): a reader opens it WITHOUT a prompt, but it still carries /Encrypt.
Both are rendered from the same one-page document, so the only difference between them is which password is set."""
import io, os, sys
from pypdf import PdfWriter

out = sys.argv[1]
os.makedirs(out, exist_ok=True)

def build(user, owner):
    w = PdfWriter()
    w.add_blank_page(width=200, height=200)
    w.encrypt(user_password=user, owner_password=owner, algorithm='RC4-128')
    buf = io.BytesIO()
    w.write(buf)
    return buf.getvalue()

open(os.path.join(out, 'user-password.pdf'), 'wb').write(build('open sesame', 'owner-secret'))
open(os.path.join(out, 'owner-only.pdf'), 'wb').write(build('', 'owner-secret'))
print('wrote user-password.pdf and owner-only.pdf in', out)
