Red runs for W4.2, before any staff page existed.

- red-detail-fields.{log,trx}: tests/Portico.Api.Tests/StaffSubmissionDetailTests.cs against the W4.1 detail endpoint: 10 of 10 fail
  (no allowed_decisions, no audit). Green afterwards: ../green-detail-fields.{log,trx}, 98 of 98 with StaffSubmissionsTests.
- red-e2e-staff-queue.log: tests/e2e/staff-queue.spec.ts via tests/scripts/e2e-local.sh with PORTICO_STRICT_SURFACES=1:
  13 of 13 fail with "[strict] waiting on Web: ui:staff-console - page /staff/sign-in answers 404".
- red-e2e-staff-queue-own-build.log: the same 13 tests, against a build of the same pre-UI commit served from its own work
  directory: 13 of 13 fail the same way. Kept because red-e2e-staff-queue.log (below) ends with an app abort.
- red-e2e-staff-queue.log: 13 of 13 red (above). Its shell output also contains one line, "Abort trap: 6", for the served app
  process. That is the app aborting (SIGABRT) while the script stopped it, AFTER Playwright had written all 13 results; it is not a
  test result and the cause was not investigated. red-e2e-staff-queue-own-build.log is the clean copy of the same run.
- red-e2e-attachments.log: the three attachment tests before the pane lists documents. 2 fail (the two that look at the pane: the
  attachment list and the download); 1 passes (the API-only test that a file that has not passed the scan cannot be downloaded:
  the W4.1 API and the new download route already refuse it, so it was never red). That one is the only green row in a "red" log,
  and it is green for that reason, not by accident.
- round1-ui-vs-old-ui-6cccf2cb....log: NOT EVIDENCE. A broken attempt to run round 1's UI tests against an archive build of the old
  front end; every request was a 404 from the build, so its failures say nothing about the UI. Kept only so nothing is silently
  deleted. Round 2's real "new tests against the old front end" run is ../round2/red/round2-ui-vs-old-ui.log (38 of 42 red), and
  round 3's is ../round3/red-ui-round3.log.
