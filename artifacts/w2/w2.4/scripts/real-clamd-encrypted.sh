#!/bin/bash
# W2.7: what the REAL clamd says about a password-protected PDF. Needs a clamd container the caller started (see docs/RUN-THE-BUILD.md, "ClamAV and encrypted documents"):
#   docker run --rm -d --name portico-w24-clamd -p 127.0.0.1:55310:3310 -e CLAMD_CONF_AlertEncrypted=yes clamav/clamav-debian:stable
# env: CLAMD_PORT (55310), CLAMD_CONTAINER (portico-w24-clamd). Exit 0 only when a PDF that needs a password to open is answered with "Heuristics.Encrypted.PDF FOUND" (never "stream: OK").
# The second file, an owner-password-only PDF (it opens without a prompt), is only REPORTED: it is the known false positive of the sniffer, README: docs/RUN-THE-BUILD.md.
SCRIPTS="$(cd "$(dirname "$0")" && pwd)"
CONTAINER="${CLAMD_CONTAINER:-portico-w24-clamd}"
D="$(mktemp -d "${TMPDIR:-/tmp}/w27-clamd.XXXXXX")"
python3 "$SCRIPTS/encrypted_pdfs.py" "$D" || exit 2
python3 "$SCRIPTS/clamd_ping.py" --wait 120 || exit 2
echo "clamd: $(docker exec "$CONTAINER" clamd --version)"
echo "AlertEncrypted in the container's clamd.conf:"
docker exec "$CONTAINER" grep -n "AlertEncrypted " /etc/clamav/clamd.conf | grep -v "^[0-9]*:#" || echo "  (no active AlertEncrypted line: the option is OFF)"
replies="$(python3 "$SCRIPTS/clamd_instream.py" "$D/user-password.pdf" "$D/owner-only.pdf")"
echo "$replies"
if grep -q "^user-password.pdf -> stream: Heuristics.Encrypted.PDF FOUND$" <<<"$replies"; then
  echo "OK: a PDF that needs a password is FOUND, not clean"
else
  echo "RED: clamd answered a PDF that needs a password to open with something other than Heuristics.Encrypted.PDF FOUND (AlertEncrypted is off)"
  exit 1
fi
