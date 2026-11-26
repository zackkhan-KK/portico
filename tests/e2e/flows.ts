import type { SurfaceId } from '../fixtures/surfaces.ts';

/**
 * The six demo flows. docs/BUILD-CONTRACT.md was not in the repository when
 * these were written, so they are INFERRED from api/openapi.yaml, the schema
 * and the seeded form definitions. Reconcile against the contract when it
 * lands (OPEN-ISSUES.md, "build contract missing").
 */
export type Flow = { id: string; title: string; surfaces: SurfaceId[] };

export const FLOWS = {
  F1: {
    id: 'F1',
    title: 'Public business registration with attachments',
    surfaces: ['api:public-forms', 'api:public-uploads', 'api:public-submissions', 'ui:public-form'],
  },
  F2: {
    id: 'F2',
    title: 'Home occupancy self-certification through to the registration letter',
    surfaces: ['api:public-forms', 'api:public-submissions', 'ui:public-form', 'api:staff-auth', 'api:staff-review', 'ui:staff-console', 'env:accounts'],
  },
  F3: {
    id: 'F3',
    title: 'Staff review with mandatory MFA and an audited decision',
    surfaces: ['api:staff-auth', 'api:staff-review', 'api:staff-businesses', 'ui:staff-console', 'env:accounts', 'env:database'],
  },
  F4: {
    id: 'F4',
    title: 'A migrated business claims its record',
    surfaces: ['api:staff-claim-invite', 'api:business-claim', 'api:business-records', 'ui:staff-console', 'ui:business-claim', 'env:accounts', 'env:mail-sink'],
  },
  F5: {
    id: 'F5',
    title: 'Business self-service: view and update own record',
    surfaces: ['api:business-auth', 'api:business-records', 'ui:business-portal', 'env:accounts'],
  },
  F6: {
    id: 'F6',
    title: 'Data portability: self-service full export',
    surfaces: ['api:staff-exports', 'ui:staff-exports', 'ui:staff-console', 'env:accounts', 'env:database'],
  },
} as const satisfies Record<string, Flow>;
