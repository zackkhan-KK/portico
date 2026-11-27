/**
 * Every role against every operation in api/openapi.yaml, with the status the
 * API must return. harness/authz-matrix.spec.ts fails if a contract operation
 * has no row here, so the matrix cannot drift from the contract.
 *
 * Expectation
 *   number   exact status
 *   'allow'  passed authentication and authorisation: not 401/403/404, not 5xx.
 *            Used only where the contract has no request schema to build a
 *            guaranteed-valid body (see OPEN-ISSUES.md, "request schemas").
 *
 * Probe bodies are chosen so allowed calls are side-effect free where possible
 * (empty submission -> 400) and denials are proven before any validation runs.
 */
export const ROLES = [
  'anonymous', //           no session
  'business_owner', //      business account that owns records.ownedBusinessId
  'business_other', //      a different business account in the same tenant
  'staff_mfa_pending', //   staff who passed the password step but not TOTP
  'staff_viewer',
  'staff_reviewer',
  'staff_admin',
  'staff_other_tenant', //  fully signed-in staff_admin of ANOTHER tenant, replayed on this host
] as const;
export type Role = (typeof ROLES)[number];
export type Expectation = number | 'allow';

/** Named fixture records, provisioned per fixtures/accounts.ts. */
export type FixtureRef = 'ownedBusinessId' | 'anyBusinessId' | 'unclaimedBusinessId' | 'submissionId';

export type MatrixRow = {
  params?: Record<string, FixtureRef | { literal: string }>;
  body?: unknown;
  expect: Record<Role, Expectation>;
  why?: string;
  /** Send the body as multipart/form-data (a server-rendered page's form POST) instead of JSON. */
  multipart?: Record<string, string>;
  /** The error body is an HTML page, not the JSON error envelope. Internals must still not leak. */
  html?: boolean;
  /** Further probes on the same route: label, body, expected status for the anonymous caller (same envelope rules). */
  also?: { label: string; multipart: Record<string, string>; expect: number }[];
  /** Roles whose cells are unproven in CI until W4.2's account provisioner lands (they need PORTICO_TEST_ACCOUNTS). */
  unproven?: Role[];
};

const all = (e: Expectation) => Object.fromEntries(ROLES.map((r) => [r, e])) as Record<Role, Expectation>;
const business = (owner: Expectation, other: Expectation) => ({ ...all(401), business_owner: owner, business_other: other });
const staff = (viewer: Expectation, reviewer: Expectation, admin: Expectation) => ({
  ...all(401),
  staff_viewer: viewer,
  staff_reviewer: reviewer,
  staff_admin: admin,
});

export const MATRIX: Record<string, MatrixRow> = {
  // ---- public: open to every audience ----
  'GET /api/public/forms/{key}': { params: { key: { literal: 'commercial_registration' } }, expect: all(200) },
  // Replaces the presigned `POST /api/public/uploads` (dropped by supervisor ruling): attachments are multipart parts of
  // the form POST itself. This row sends a bare multipart POST with no antiforgery token. EVERY audience gets 400: the
  // route is open (no session is needed), but a POST without the token the page issued is refused before any form
  // logic runs, whoever you are, and creates nothing. Real submissions are covered by the e2e specs (F1, F4).
  // The refusal is an HTML page, not the JSON envelope. Unverified against the proposal (owner ruling 7).
  'POST /register/{key}': {
    params: { key: { literal: 'commercial_registration' } },
    multipart: { 'f.legal_name': 'authz probe, not a registration' },
    html: true,
    expect: all(400),
    why: 'route exists and refuses a bare POST: no antiforgery token, so every caller is refused and nothing is created',
    // A COMPLETE, otherwise valid body still gets 400 without the token: the refusal is the token check, not the field validation.
    also: [{
      label: 'a complete valid body with no token',
      multipart: {
        'f.legal_name': 'authz probe complete body', 'f.business_type': 'Retail', 'f.address_line1': '1 Probe Way', 'f.city': 'Lake Forest',
        'f.state': 'CA', 'f.postal_code': '92630', 'f.contact_name': 'Authz Probe', 'f.contact_email': 'authz-probe@portico-e2e.example',
        form_version: '1', idempotency_key: 'authz-probe-complete-body-0001',
      },
      expect: 400,
    }],
    // Only the anonymous cell is proven. The other seven are UNPROVEN IN CI until W4.2's account provisioner lands (they need a signed-in session).
    unproven: ROLES.filter((r) => r !== 'anonymous'),
  },
  'POST /api/public/submissions': { body: {}, expect: all(400), why: 'empty body: open route, validation rejects, nothing created' },

  // ---- business auth: open routes, invalid credentials/tokens ----
  'POST /api/auth/business/claim/verify': {
    body: { token: 'authz-matrix-not-a-token' },
    expect: all(410),
    why: 'an unknown token must be indistinguishable from an expired one',
  },
  'POST /api/auth/business/claim/complete': {
    body: { token: 'authz-matrix-not-a-token', password: 'Matrix-probe-0000' },
    expect: all(410),
  },
  'POST /api/auth/business/login': { body: { email: 'nobody@authz.example', password: 'wrong' }, expect: all(401) },

  // ---- business: own records only; staff sessions are a different audience ----
  'GET /api/business/me': { expect: business(200, 200) },
  'GET /api/business/records/{id}': { params: { id: 'ownedBusinessId' }, expect: business(200, 404), why: 'not owned reads as not found' },
  'PATCH /api/business/records/{id}': {
    params: { id: 'ownedBusinessId' },
    body: { website: 'https://authz-probe.example' },
    expect: business(428, 404),
    why: 'the record is looked up before If-Match is checked, so a record that is not yours is 404 and the owner, who sends no If-Match here, hears 428. The change itself is proven with an If-Match in BusinessRecordsTests and the F5 flow',
  },
  'GET /api/business/submissions': { expect: business(200, 200) },

  // ---- staff auth ----
  'POST /api/auth/staff/login': { body: { email: 'nobody@authz.example', password: 'wrong' }, expect: all(401) },
  'POST /api/auth/staff/mfa/verify': { body: { code: '000000' }, expect: all(401) },

  // Logout is idempotent: 204 with a session of any audience, or none. (The matrix mints a fresh
  // session per test, so revoking it here cannot starve another row.)
  'POST /api/auth/business/logout': { expect: all(204), why: 'idempotent; revokes the caller\'s own session only' },
  'POST /api/auth/staff/logout': { expect: all(204), why: 'idempotent; revokes the caller\'s own session only' },
  'GET /api/staff/me': { expect: staff(200, 200, 200), why: 'a business session is a different audience: 401' },

  // ---- staff: min role per contract ----
  'GET /api/staff/submissions': { expect: staff(200, 200, 200) },
  'GET /api/staff/submissions/{id}': { params: { id: 'submissionId' }, expect: staff(200, 200, 200) },
  'PATCH /api/staff/submissions/{id}': {
    params: { id: 'submissionId' },
    body: { status: 'in_review' },
    expect: staff(403, 'allow', 'allow'),
    why: 'role gate runs before If-Match: viewer is 403; reviewer and admin pass authorisation. The harness sends no If-Match, so the handler answers 428, and a second decision on one fixture would be 409 anyway, so an exact 200 cannot hold for both roles',
  },
  'GET /api/staff/submissions/{id}/documents/{documentId}/download': {
    params: { id: 'submissionId', documentId: { literal: '00000000-0000-4000-8000-000000000000' } },
    expect: staff(404, 404, 404),
    why: 'a document id that does not exist is 404 for every staff role; the scan gate and the audit row are proven in the .NET tests',
  },
  'GET /api/staff/forms': { expect: staff(200, 200, 200) },
  'GET /api/staff/businesses': { expect: staff(200, 200, 200) },
  'GET /api/staff/businesses/{id}': { params: { id: 'anyBusinessId' }, expect: staff(200, 200, 200) },
  'POST /api/staff/exports': { body: { scope: 'businesses', format: 'csv' }, expect: staff(403, 403, 202) },
  'POST /api/staff/businesses/{id}/claim-invitations': { params: { id: 'unclaimedBusinessId' }, body: {}, expect: staff(403, 202, 202), why: 'reviewer and admin; a viewer is 403' },
};
