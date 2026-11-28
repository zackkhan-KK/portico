# Run the build

Single entry point. Everything needed to take Portico from here to the
December 8 demo without further input from outside this repo.

## Where things stand, 26 Nov (after Gate A)

Every number below has committed evidence under `artifacts/`.

| | |
| --- | --- |
| Gate A | **PASS**, run 6 (`artifacts/gate-a/run-6/MANIFEST.md`) |
| Database layer | 70/70 across five suites (10/20/12/7/21). Seven migrations, idempotent on a second run |
| W0 app skeleton | Merged to `main`. `dotnet test` 52/52 |
| W6 harness | 88 pass, 1 skip (colour tokens, waiting on the design file) |
| W1 | Started. Slice W1.1a, migration 008: `portico_definer` owner role, `search_path` retrofit on 002-007 |
| W2 to W5 | Not started. Wait on W1 |

## Definition of done (from 26 Nov, user directive)

No slice goes to SME review until all three of these hold:

1. `db/tests/mutation_gate.sh` exits 0 for every policy and security-definer function the slice
   touches (`--only-policy` / `--only-function`), with its artifacts committed under
   `artifacts/mutation/<run>/`. A survivor is an untested control, and zero survivors is the only
   acceptable count.
2. Every new check has been shown red first, with the red log committed.
3. The slice's own suite is wired into `setup.sh`, CI and `bin/status.sh`. The registration guard
   enforces this.

The SMEs then review what the gate cannot see: semantics, the API contract, error taxonomy and
accessibility. They do not spend a round asking whether a wall is load-bearing. The gate decides that.

## Read these, in order

1. `docs/SUPERVISOR-DIRECTIVE.md` - decisions, sequence, fan-out, standing orders
2. `docs/GATE-A-REVIEW.md` - the current failures with file and line
3. `.claude/agents/supervisor.md` - how to supervise
4. `.claude/agents/supervisor-loop.md` - the cycle to run on a cadence

## Do this now

**1. Commit.** `.claude/` and `bin/` were silently gitignored and are now
tracked. Commit them, plus 006, the step-3 test changes, and the harness.
Nothing dispatches until the orchestration layer is in git.

**2. Close Gate A.** Three bounded tasks. Dispatch each to a fresh agent in
its own worktree rather than resuming a stale session.

- *W0 fix.* Wire `StaffAuthEndpoints.cs` to `resolve_staff_login` (lines 78,
  143, 181) and to `record_auth_event` from 006 for the auth.* events. Three
  call sites and one function. Target 39/39.
- *W6 fix.* `tests/lib/schema-constraints.ts` parses DDL with a regex and
  broke when 001 gained `if not exists`. Query `information_schema.tables`
  against a migrated database instead, so it tests the schema rather than the
  text of the file producing it. Add the missing matrix row for
  `GET /api/staff/businesses`.
- *Hardening suite.* It only passes on a seeded database. Make it seed its own
  fixture, and add it plus the security suite to `setup.sh` and CI, which
  still run only the isolation suite.

**3. Then W1 alone.** Not in parallel. W3 cannot be tested without a real
business login. 006 gives W1 everything it was missing: `app_session`,
`auth_token`, `login_attempt`, `claim_business()`, and the three resolvers.

**4. Then W2, then W4, then W3, then W5 export only.** Three at a time, never
six. Segments, outreach, dashboard, branding and form publish are cut.

## The one rule that keeps biting

**Session context always enters from outside the application role.** Anything
the app looks up about itself under row-level security is a bootstrap
deadlock. It has caught us five times: `resolve_tenant`, the security test,
the isolation test, staff login, and pre-auth audit. Each time the fix was a
narrow security-definer resolver, never a wider policy. W1 will hit it again
on session establishment.

## The scanner is its own service

The scan worker runs as a process of its own from the same binary (`--role scanner`, or
`PORTICO_ROLE=scanner`), because `portico_scanner` is the only login that can mark a file
`clean`. The web process holds no scanner credential (it refuses to start with one) and
asks for a scan by `NOTIFY portico_scan_wake`; the scanner `LISTEN`s and also polls on an
interval.

**The two must not share a PID namespace or an OS user.** If they do, a compromise of the
web process reads `/proc/<scanner pid>/environ` and logs in as `portico_scanner`. So:

- run them as **separate containers** (the scanner gets `ConnectionStrings__Scanner`,
  `Scanner__Clamd__Endpoint`, and the shared `Attachments__RootPath` volume; the web service gets
  none of the first two), or, on one host, as **distinct uids with `hidepid=2`** on `/proc`;
- mount the attachments volume **read-write into the scanner too**. The scanner is not a read-only reader: its hourly sweep deletes the files of expired upload intents, the leftovers
  in `_staging` and the files nothing in the database names, and its start-up check creates (and removes) a small probe file to prove who owns what it writes. On a read-only mount it
  refuses to start, saying so (`Attachments:RootPath '...' must be writable by this process`). (A read-only scanner would be possible only if the sweep moved elsewhere; it has not.)
- deliver the scanner credential to the scanner service only (never to the web service's
  environment, its compose file, or its secrets);
- the scanner takes no argument but `--role scanner`: a credential on argv is readable by
  every process on the machine;
- the scanner serves no HTTP, so supervise it: restart it when it exits, and alert when its
  `Scan pass N finished` line stops appearing (one a pass, every `Scanner:Worker:IntervalSeconds`).

The local rig (`artifacts/w2/w2.2/round3/scripts/run.sh`, the flows rigs) runs both as the
same OS user, so it is EXEMPT from the separation and says so; the web process there still has
no scanner connection string or password in its environment. W6's deploy-1 runs the scanner as
its own service and proves the separation.

## ClamAV and password-protected documents

A password-protected PDF can never be released: nothing can look inside it. Two walls refuse it, and deploy must configure the second.

1. **The application** refuses an `/Encrypt` entry on upload (message on the file field: "This PDF is password-protected. Upload a copy without a password."), whatever
   spelling of the name the file uses (`#xx` escapes included). Nothing of the file is stored.
2. **clamd** must run with **`AlertEncrypted yes`** in `clamd.conf` (it covers PDFs and zip-based documents, Word files included: see below).
   With it, clamd answers a PDF it cannot open `stream: Heuristics.Encrypted.PDF FOUND`, which the scanner records as a verdict that is never clean (the document is blocked
   and the audit row carries clamd's words). Without it clamd answers `stream: OK`, and the scanner would release a file it never read. In the `clamav/clamav-debian` image set
   `CLAMD_CONF_AlertEncrypted=yes` in the scanner's clamd service environment; the local rig starts its container with `-e CLAMD_CONF_AlertEncrypted=yes`
   (`artifacts/w2/w2.4/scripts/real-clamd-encrypted.sh` checks the answer from the real daemon and exits non-zero if the option is off).

   Keep **`ScanPDF yes`** (clamd's default) beside it: the encrypted-document verdict is reached by clamd's PDF parser, so with `ScanPDF no` clamd never looks at the file and answers
   `OK`. `ScanArchive yes` (also the default) likewise has to stay on for Word documents (they are zip files).

   **The scanner checks this itself, at start and for as long as it runs.** Two small generated files are streamed to clamd (`ScanCanary`): a password-protected PDF, which clamd must
   answer exactly `stream: Heuristics.Encrypted.PDF FOUND`, and a ZipCrypto zip (a Word document is a zip), which it must answer exactly `stream: Heuristics.Encrypted.Zip FOUND`. Any
   other answer (an `OK`, another FOUND, a name that only contains "Encrypted", an error, silence) fails the check. The ZIP canary is what catches `ScanArchive no` and an explicit
   `AlertEncryptedArchive no`, which a PDF alone would not.
   - **At start**, before the scanner touches the database: it refuses to start (exit 1, the reason on stderr naming `AlertEncrypted`, `ScanPDF` or `ScanArchive`, and clamd's own words
     after `it said:`). Outside Development and Testing the check always runs, and a setting that turns it off is ignored. In Development and Testing it runs only with
     `Scanner__Clamd__EncryptedCanary=true`. clamd must be up first: the check does not wait for it (an unreachable clamd refuses too), so start clamd healthy before the scanner
     (compose `depends_on` with a healthcheck) and let the supervisor restart the scanner until it is.
   - **While it runs**, because clamd can be restarted without the option (a deploy, an upgrade, a crash and a new container): the canaries are asked again at the start of every pass
     that has a document to scan, before any document when the last answer is older than `Scanner__Clamd__CanaryIntervalSeconds` (default 3600), and before the next document after any
     clamd connection failure (a restart shows as one, and so does a recovery). Until they pass again scanning is **paused**: documents are not sent to clamd, they stay pending, the audit
     row is `scan_failed` with `scan_paused: <why>` (one a minute per document), and the scanner logs `Scanning is PAUSED ... <why>` at Warning. When clamd answers correctly again
     scanning resumes by itself. Alert on that log line, and on the absence of `Scan pass N finished`.
   - **A clean answer waits for a canary after its batch (W2.9.1).** The canaries passing at the start of a pass says the daemon THAT answered them is configured right, not that the
     daemon that answers the batch is the same one. So a tenant's batch of clean answers is held, not recorded, until the canaries pass again after the batch; if they do not, none of the
     batch is clean, the documents stay pending (`scan_failed`, `scan_paused: ... that answer is not trusted`) and scanning is paused as above. (An infected answer is recorded at once.)
     This is a second line, not a licence: **`Scanner__Clamd__Endpoint` must name a single clamd instance**, never a load balancer or a name that resolves to several daemons, and never
     a deployment that restarts clamd one replica at a time behind one address. Two daemons configured differently behind one address can answer the canary and the file differently
     from call to call; the check after the batch narrows that window, it does not close it.
   - **An outage strands nothing, however long.** What is the document's own fault (a checksum that does not match its file, a size clamd refuses, a missing file, a file that times
     out while others scan fine) spends attempts, waits longer each time and can end in `skipped`. What is the infrastructure's fault (clamd unreachable, reset or silent, a timeout when
     nothing else got through, the canaries failing) spends NOTHING: the document stays `pending`, is looked at again after a flat minute, and at once when clamd passes the canaries again
     (proved against a real clamd stopped for ten scans: `artifacts/w2/w2.4/final/real-clamd-restart.txt`). So `skipped` and every other terminal state come only from the file itself.
   - The hosted services start in a fixed order, pinned by a test: this check, then the database role guard, then the worker, then the wake listener.

   **Encrypted parts of a Word document need no further setting.** `AlertEncrypted` is the umbrella for `AlertEncryptedArchive` (zip, 7zip, rar) and `AlertEncryptedDoc` (pdf); proved
   against the real daemon with only `AlertEncrypted` set: a `.docx` with one encrypted part and a `.docx` whose body part is encrypted both answer
   `stream: Heuristics.Encrypted.Zip FOUND`, and the same document with nothing encrypted answers `stream: OK`
   (`artifacts/w2/w2.4/final/real-clamd-encrypted-docx.txt`, from `scripts/real-clamd-encrypted-docx.sh`). `AlertEncryptedArchive yes` is therefore not set. Scope of that claim: ZipCrypto
   parts, ClamAV 1.5.4. The application does not rely on it: it also refuses any zip entry with general-purpose flag bit 0 set (an encrypted entry) at upload, read from the zip's
   central directory, with "This file is password-protected. Upload a copy without a password.", and stores nothing. A file the form could not read to check is refused too, with "We could
   not read this file. Try attaching it again." (and a warning in the log with no file name), never as password-protected.

**Accepted limit: an owner-password-only PDF is refused too.** A PDF with an owner password and an EMPTY user password opens in any reader without a prompt, but it carries
`/Encrypt` like every protected PDF, so the application refuses it with the same message (the applicant is told to upload a copy without a password, which they can do by printing
it to a new PDF). The application does not tell the two apart: that needs the PDF security handler's key derivation (several revisions, RC4 and AES) to test the empty password,
which is neither small nor safe to hand-roll on the upload path. clamd, with `AlertEncrypted`, does not flag such a file (it can open it), so the scanner is not what refuses it.

## Large uploads: the pre-check, the 413 and the drain (gap 27)

A registrant who chooses files that are too large should never send them, and one who does should still get a page, not "connection reset".
- **Pre-check** (`portico.js`, to `docs/design/surface-upload-precheck.md`): on choosing files the script lists them and says, in the server's own sentences, which are too large, empty,
  too many, or too big all together (the form carries `data-max-total`, the 56 MB post cap, and `data-total-headroom`, 256 KB, both written from the guard's constants). On Submit the
  files are rechecked from the file inputs; a problem posts NOTHING, shows the error summary and moves focus to it. The server still checks everything.
- **The 413 page** says only what is true for every form (the cap, never "10 MB each, 5 files"), puts the browser's Back button first, then a link to a blank form.
- **The drain** (`BodyDrain`): after the 413 is sent the server reads and throws away the rest of the body, so the close finds nothing unread (an unread body makes the operating system
  reset the connection, and the reset can overtake the 413). Bounded: at most twice the post cap (112 MB), never past `Intake:BodyDeadlineSeconds`, nothing read for a body that
  declares more, none for `Expect: 100-continue`. A reverse proxy in front of the app should not buffer-and-reset a refused body either; check its own limits (nginx
  `client_max_body_size` at least the post cap, `proxy_request_buffering` as the proxy's owner decides).
- **Not measured** (needs a person; spec checks 15 to 18): the keyboard-only pass, NVDA and VoiceOver on the input, the blocked submit and the 413 page, and forced colours.

## Never merged on trust

Tenant isolation. Authorization enforcement. Server-side validation. Audit
completeness. Accessibility.

When the date is at risk, cut from the cut list and announce it. Never
silently drop scope, never quietly move a date.

## What counts on Dec 8

Six flows, nothing else. Submit a registration with an attachment; claim a
record and update it; staff review with MFA and an audit row; the second form
type with no form-specific code; a full export; the public form under a
screen reader.
