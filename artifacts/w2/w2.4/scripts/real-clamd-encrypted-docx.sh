#!/bin/bash
# W2.8 item 3: does the REAL clamd, with AlertEncrypted on and AlertEncryptedArchive NOT set, call a Word document with an encrypted part FOUND?
# Needs the clamd container of docs/RUN-THE-BUILD.md ("ClamAV and password-protected documents"):
#   docker run --rm -d --name portico-w24-clamd -p 127.0.0.1:55310:3310 -e CLAMD_CONF_AlertEncrypted=yes clamav/clamav-debian:stable
# env: CLAMD_PORT (55310), CLAMD_CONTAINER (portico-w24-clamd).
# Exit 0 only when the three answers are: plain.docx OK (control), encrypted-extra.docx FOUND, encrypted-body.docx FOUND, AND the container's clamd.conf has no active
# AlertEncryptedArchive line (so the answer is AlertEncrypted's alone). Exit 1 otherwise (then AlertEncryptedArchive yes must be set in the rig and the docs).
SCRIPTS="$(cd "$(dirname "$0")" && pwd)"
CONTAINER="${CLAMD_CONTAINER:-portico-w24-clamd}"
D="$(mktemp -d "${TMPDIR:-/tmp}/w28-docx.XXXXXX")"
python3 "$SCRIPTS/encrypted_docx.py" "$D" || exit 2
python3 "$SCRIPTS/clamd_ping.py" --wait 120 || exit 2
echo "clamd: $(docker exec "$CONTAINER" clamd --version)"
echo "active encryption options in the container's clamd.conf:"
active="$(docker exec "$CONTAINER" grep -n "^AlertEncrypted\|^ScanArchive\|^ScanPDF" /etc/clamav/clamd.conf)"
echo "${active:-  (none)}"
if grep -q "^[0-9]*:AlertEncryptedArchive" <<<"$active"; then echo "NOT A VALID PROOF: AlertEncryptedArchive is set in this clamd"; exit 2; fi
replies="$(python3 "$SCRIPTS/clamd_instream.py" "$D/plain.docx" "$D/encrypted-extra.docx" "$D/encrypted-body.docx")"
echo "$replies"
if grep -q "^plain.docx -> stream: OK$" <<<"$replies" \
   && grep -q "^encrypted-extra.docx -> stream: Heuristics.Encrypted.Zip FOUND$" <<<"$replies" \
   && grep -q "^encrypted-body.docx -> stream: Heuristics.Encrypted.Zip FOUND$" <<<"$replies"; then
  echo "OK: with AlertEncrypted alone a Word document holding an encrypted part is FOUND (the plain one is OK), so AlertEncryptedArchive is not needed"
else
  echo "RED: an encrypted-part Word document was not FOUND with AlertEncrypted alone: set AlertEncryptedArchive yes in the rig and the docs"
  exit 1
fi
