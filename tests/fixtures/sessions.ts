import { request, type APIRequestContext } from '@playwright/test';
import type { Role } from '../authz/matrix.ts';
import type { TestAccounts } from './accounts.ts';
import { freshTotp } from '../lib/totp.ts';
import { ignoreTls } from '../lib/paths.ts';

/**
 * API sessions per role, signed in through the real auth endpoints.
 * Request body field names (email, password, code) are ASSUMED; the contract has
 * no request schemas yet (OPEN-ISSUES.md, "request schemas").
 */
async function expectStatus(res: { status(): number; text(): Promise<string> }, want: number, what: string) {
  if (res.status() !== want) throw new Error(`${what}: expected ${want}, got ${res.status()}: ${(await res.text()).slice(0, 200)}`);
}

async function staffSignIn(baseURL: string, creds: TestAccounts['otherTenantStaffAdmin'], withMfa: boolean) {
  const ctx = await request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
  await expectStatus(await ctx.post('/api/auth/staff/login', { data: { email: creds.email, password: creds.password } }), 200, `staff login ${creds.email}`);
  if (withMfa) {
    await expectStatus(await ctx.post('/api/auth/staff/mfa/verify', { data: { code: await freshTotp(creds.totpSecret) } }), 204, `staff MFA ${creds.email}`);
  }
  return ctx;
}

export async function signIn(role: Role, baseURL: string, accounts: TestAccounts | null): Promise<APIRequestContext> {
  if (role === 'anonymous') return request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
  if (!accounts) throw new Error(`role ${role} needs PORTICO_TEST_ACCOUNTS`);
  switch (role) {
    case 'business_owner':
    case 'business_other': {
      const ctx = await request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls() });
      const c = accounts.business[role];
      await expectStatus(await ctx.post('/api/auth/business/login', { data: c }), 204, `business login ${c.email}`);
      return ctx;
    }
    case 'staff_mfa_pending':
      return staffSignIn(baseURL, accounts.staff.staff_viewer, false);
    case 'staff_viewer':
    case 'staff_reviewer':
    case 'staff_admin':
      return staffSignIn(baseURL, accounts.staff[role], true);
    case 'staff_other_tenant': {
      // A real session from another tenant, replayed against this tenant's host.
      const other = await staffSignIn(accounts.otherTenantBaseURL, accounts.otherTenantStaffAdmin, true);
      const state = await other.storageState();
      await other.dispose();
      const host = new URL(baseURL).hostname;
      return request.newContext({ baseURL, ignoreHTTPSErrors: ignoreTls(), storageState: { cookies: state.cookies.map((c) => ({ ...c, domain: host })), origins: [] } });
    }
  }
}
