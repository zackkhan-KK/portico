#!/usr/bin/env bash
# Deploy check: clamd must refuse a password-protected PDF, because without `AlertEncrypted yes` it answers OK for one and the scanner would RELEASE a file nobody looked inside
# (W2.7; proved against a real clamd 1.5.4 in w2.4-scanner docs/RUN-THE-BUILD.md, "ClamAV and password-protected documents"). Run it after every deploy and after every change of
# deploy/clamd.conf or of the clamd image:
#   deploy/check-scanner.sh
# Exit 0: the configuration says AlertEncrypted yes AND the running clamd answers FOUND for an encrypted PDF (and OK for a clean one, so a silent daemon cannot pass).
# Exit 1: AlertEncrypted is off in the file, or the running clamd lets an encrypted PDF through (it reads the option at start: a clamd not restarted after the file changed fails here).
# Exit 64: the check could not be run (no clamd to ask).
# env: PORTICO_ENV_FILE (default deploy/.env), PORTICO_PROJECT, PORTICO_COMPOSE_EXTRA  as in backup.sh;  PORTICO_CLAMD_CONTAINER  ask this container directly instead of through Compose;
#      PORTICO_CLAMD_CONF  the file to read the option from (default deploy/clamd.conf next to this script)
set -uo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
CONF="${PORTICO_CLAMD_CONF:-$HERE/clamd.conf}"
# A password-protected PDF (the Standard security handler; ClamAV only recognises one whose catalog, xref and trailer parse) and a clean one. Nothing else in them.
ENCRYPTED_PDF_B64='JVBERi0xLjQKMSAwIG9iago8PCAvVHlwZSAvQ2F0YWxvZyAvUGFnZXMgMiAwIFIgPj4KZW5kb2JqCjIgMCBvYmoKPDwgL1R5cGUgL1BhZ2VzIC9LaWRzIFszIDAgUl0gL0NvdW50IDEgPj4KZW5kb2JqCjMgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCAxMCAxMF0gPj4KZW5kb2JqCjQgMCBvYmoKPDwgL0ZpbHRlciAvU3RhbmRhcmQgL1YgMSAvUiAyIC9PIDwwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxMDEwMTAxPiAvVSA8MDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMjAyMDIwMj4gL1AgLTQgPj4KZW5kb2JqCnhyZWYKMCA1CjAwMDAwMDAwMDAgNjU1MzUgZiAKMDAwMDAwMDAwOSAwMDAwMCBuIAowMDAwMDAwMDU4IDAwMDAwIG4gCjAwMDAwMDAxMTUgMDAwMDAgbiAKMDAwMDAwMDE4NSAwMDAwMCBuIAp0cmFpbGVyCjw8IC9TaXplIDUgL1Jvb3QgMSAwIFIgL0VuY3J5cHQgNCAwIFIgL0lEIFs8MDMwMzAzMDMwMzAzMDMwMzAzMDMwMzAzMDMwMzAzMDM+IDwwMzAzMDMwMzAzMDMwMzAzMDMwMzAzMDMwMzAzMDMwMz5dID4+CnN0YXJ0eHJlZgozMDAKJSVFT0YK'
CLEAN_PDF_B64='JVBERi0xLjcKMSAwIG9iajw8L1R5cGUvQ2F0YWxvZz4+ZW5kb2JqCjIgMCBvYmo8PC9MZW5ndGggMTk+PnN0cmVhbQpxIDAgMCBtIDEwIDEwIGwgUyBRCmVuZHN0cmVhbSBlbmRvYmoKdHJhaWxlcjw8L1Jvb3QgMSAwIFI+PgolJUVPRgo='
rc=0

echo "== configuration: $CONF"
# The LAST uncommented AlertEncrypted line wins, as in clamd itself.
effective="$(grep -E '^[[:space:]]*AlertEncrypted[[:space:]]' "$CONF" 2>/dev/null | tail -1 | awk '{print tolower($2)}')"
if [[ "$effective" == yes || "$effective" == true || "$effective" == 1 ]]; then echo "AlertEncrypted $effective: ok"; else echo "FAIL: AlertEncrypted is '${effective:-not set}' in $CONF (clamd would answer OK for a password-protected PDF)"; rc=1; fi

scan() {   # scan <base64 pdf>: print clamd's one-line verdict for those bytes (INSTREAM through clamdscan)
  if [[ -n "${PORTICO_CLAMD_CONTAINER:-}" ]]; then
    base64 -d <<< "$1" 2>/dev/null | docker exec -i "$PORTICO_CLAMD_CONTAINER" clamdscan --stream - 2>&1 | sed -n '1p'
  else
    ENVF="${PORTICO_ENV_FILE:-$HERE/.env}"; PROJECT="${PORTICO_PROJECT:-$(sed -n 's/^COMPOSE_PROJECT_NAME=//p' "$ENVF" 2>/dev/null | head -1)}"; PROJECT="${PROJECT:-portico}"
    # shellcheck disable=SC2086
    base64 -d <<< "$1" 2>/dev/null | docker compose -p "$PROJECT" -f "$HERE/compose.yaml" ${PORTICO_COMPOSE_EXTRA:-} --env-file "$ENVF" exec -T clamd clamdscan --stream - 2>&1 | sed -n '1p'
  fi
}
echo "== the running clamd"
clean="$(scan "$CLEAN_PDF_B64")"; enc="$(scan "$ENCRYPTED_PDF_B64")"
echo "clean PDF:     ${clean:-no answer}"; echo "encrypted PDF: ${enc:-no answer}"
if [[ -z "$clean" || "$clean" != *": OK" ]]; then echo "FAIL: clamd did not answer OK for the clean control (no running clamd, or it cannot be asked): the check proves nothing"; exit 64; fi
if [[ "$enc" == *"FOUND" ]]; then echo "encrypted PDF refused: ok"; else echo "FAIL: clamd let a password-protected PDF through ('$enc'): AlertEncrypted is off in the running daemon"; rc=1; fi
[[ $rc -eq 0 ]] && echo "check-scanner result: PASS" || echo "check-scanner result: FAIL"
exit $rc
