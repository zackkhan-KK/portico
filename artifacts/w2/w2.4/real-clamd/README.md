# The scan worker against the REAL clamd (ClamAV container), through the public form

Served app: `git archive w2.4-scanner` at b64132f (src, tests and db are those of fd6bcf0); harness: `git archive main` at f946417 with `../serve-app-scanner.patch`;
worker loop 3 s, clamd timeout 5 s. Driver `../scripts/real-clamd-paths.sh`, spec `../scripts/real-clamd-paths.spec.ts` (copied into main's `tests/e2e` for the run),
helpers `clamd_ping.py` and `eicar_docx.py`. Result: **2 passed** (`run.txt`).

1. **Infected.** The public form accepts PDF, JPEG, PNG and docx by content, and ClamAV does not flag the EICAR string inside a PDF (`clamd-before.txt`: `pdf carrying EICAR -> stream: OK`),
   only as a standalone file or an archive member. So the upload is a docx the application accepts, carrying EICAR as one more part (`stream: Eicar-Test-Signature FOUND`).
   Uploaded through the real form: the worker marks it `infected` (audit `document.scan_status_set`, detail `stream: Eicar-Test-Signature FOUND`), the staff download (reviewer and
   viewer) is 403 `document_not_released`, `POST /api/staff/documents/{id}/scan` is 409 `scan_already_decided`, and the status stays `infected`.
2. **clamd down, then back.** `docker stop` the daemon, upload a clean PDF through the form: it stays `pending` through the worker's passes, the download is 403 `document_not_released`,
   the audit has `document.scan_failed` (`unreachable: SocketException: Connection refused`) and no verdict. The container is started again; after the document's one-minute pause the worker
   scans it: `document.scan_status_set` `stream: OK`, status `clean`, and the download is 200 with the PDF's bytes (`audit-trail.txt`, `worker-log-lines.txt`).
