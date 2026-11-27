import { readFileSync } from 'node:fs';
import type { FixtureRef } from '../authz/matrix.ts';

/**
 * Test accounts and fixture record ids for the running app, provided by the
 * environment as JSON at $PORTICO_TEST_ACCOUNTS. The harness cannot create
 * these itself: password hashing and TOTP enrolment belong to the app, so the
 * API/Platform workstream provisions them (OPEN-ISSUES.md, "test accounts").
 */
type Staff = { email: string; password: string; totpSecret: string };
type BusinessLogin = { email: string; password: string };
export type TestAccounts = {
  otherTenantBaseURL: string;
  staff: Record<'staff_viewer' | 'staff_reviewer' | 'staff_admin', Staff>;
  otherTenantStaffAdmin: Staff;
  business: Record<'business_owner' | 'business_other', BusinessLogin>;
  /** Single-use claim links minted by the provisioner for the pages that open one. */
  claims?: Record<'fresh' | 'existingAccount', { token: string; businessId: string; legalName: string; email: string }>;
  /** Single-use claim links minted by the provisioner for the pages that open one. */
  claims?: Record<'fresh' | 'existingAccount', { token: string; businessId: string; legalName: string; email: string }>;
  /** ownedBusinessId is owned by business_owner; unclaimedBusinessId is source=migration, account_id null. */
  records: Record<FixtureRef, string>;
};

const REQUIRED = [
  'otherTenantBaseURL',
  'staff.staff_viewer.email', 'staff.staff_viewer.password', 'staff.staff_viewer.totpSecret',
  'staff.staff_reviewer.email', 'staff.staff_reviewer.password', 'staff.staff_reviewer.totpSecret',
  'staff.staff_admin.email', 'staff.staff_admin.password', 'staff.staff_admin.totpSecret',
  'otherTenantStaffAdmin.email', 'otherTenantStaffAdmin.password', 'otherTenantStaffAdmin.totpSecret',
  'business.business_owner.email', 'business.business_owner.password',
  'business.business_other.email', 'business.business_other.password',
  'records.ownedBusinessId', 'records.anyBusinessId', 'records.unclaimedBusinessId', 'records.submissionId',
];

export function parseAccounts(json: string): TestAccounts {
  const raw = JSON.parse(json) as Record<string, unknown>;
  const get = (path: string) => path.split('.').reduce<any>((o, k) => (o == null ? undefined : o[k]), raw);
  const missing = REQUIRED.filter((p) => typeof get(p) !== 'string' || get(p) === '');
  if (missing.length) {
    // report the shallowest missing object once rather than each of its leaves
    const collapsed = [...new Set(missing.map((p) => (get(p.split('.').slice(0, -1).join('.')) === undefined ? p.split('.').slice(0, -1).join('.') : p)))];
    throw new Error(`test accounts file is missing: ${collapsed.join(', ')}`);
  }
  return raw as unknown as TestAccounts;
}

let cached: TestAccounts | null | undefined;
export function loadAccounts(): TestAccounts | null {
  if (cached !== undefined) return cached;
  const path = process.env.PORTICO_TEST_ACCOUNTS;
  cached = path ? parseAccounts(readFileSync(path, 'utf8')) : null;
  return cached;
}
