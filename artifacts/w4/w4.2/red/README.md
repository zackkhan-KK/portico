Red runs for W4.2, before any staff page existed.

- red-detail-fields.{log,trx}: tests/Portico.Api.Tests/StaffSubmissionDetailTests.cs against the W4.1 detail endpoint: 10 of 10 fail
  (no allowed_decisions, no audit). Green afterwards: ../green-detail-fields.{log,trx}, 98 of 98 with StaffSubmissionsTests.
- red-e2e-staff-queue.log: tests/e2e/staff-queue.spec.ts via tests/scripts/e2e-local.sh with PORTICO_STRICT_SURFACES=1:
  13 of 13 fail with "[strict] waiting on Web: ui:staff-console - page /staff/sign-in answers 404".
