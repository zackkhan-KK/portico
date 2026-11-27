import type { SurfaceId } from '../fixtures/surfaces.ts';

/**
 * The six demo flows, numbered and ordered as docs/SUPERVISOR-CHARTER.md section 2 states them:
 *   F1 submit a registration with an attachment
 *   F2 claim a record and update it
 *   F3 staff review with MFA and an audit row
 *   F4 the second form type with no form-specific code
 *   F5 a full export
 *   F6 the public form under a screen reader
 * (Earlier numbering: F2 home occupancy is now F4; F4 claim and F5 self-service are now F2; F6 export is now F5.)
 *
 * Contract: a public upload is a multipart part of the registration form POST (/register/{key}). There is no
 * presigned /api/public/uploads endpoint, so no flow waits on one.
 */
export type Flow = { id: string; title: string; surfaces: SurfaceId[] };

export const FLOWS = {
  F1: {
    id: 'F1',
    title: 'Public business registration with an attachment',
    surfaces: ['api:public-forms', 'api:public-submissions', 'ui:public-form'],
  },
  F2: {
    id: 'F2',
    title: 'A migrated business claims its record and updates it',
    surfaces: [
      'api:staff-claim-invite', 'api:business-claim', 'api:business-auth', 'api:business-records',
      'ui:staff-console', 'ui:business-claim', 'ui:business-portal', 'env:accounts', 'env:mail-sink',
    ],
  },
  F3: {
    id: 'F3',
    title: 'Staff review with mandatory MFA and an audited decision',
    surfaces: ['api:staff-auth', 'api:staff-review', 'api:staff-businesses', 'ui:staff-console', 'env:accounts', 'env:database'],
  },
  F4: {
    id: 'F4',
    title: 'The second form type, home occupancy, through to the registration letter, with no form-specific code',
    surfaces: ['api:public-forms', 'api:public-submissions', 'ui:public-form', 'api:staff-auth', 'api:staff-review', 'ui:staff-console', 'env:accounts'],
  },
  F5: {
    id: 'F5',
    title: 'Data portability: self-service full export',
    surfaces: ['api:staff-exports', 'ui:staff-exports', 'ui:staff-console', 'env:accounts', 'env:database'],
  },
  F6: {
    id: 'F6',
    title: 'The public form under a screen reader',
    surfaces: ['api:public-forms', 'ui:public-form'],
  },
} as const satisfies Record<string, Flow>;
