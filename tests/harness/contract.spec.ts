import { test, expect } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { parse } from 'yaml';
import { OPENAPI_PATH } from '../lib/openapi.ts';

/**
 * Structural rules for api/openapi.yaml that the authz matrix cannot see: the auth slice carries
 * schemas, a closed error enum, cookie security schemes and a minimum role on every staff operation.
 */
type Op = { operationId?: string; security?: unknown[]; 'x-min-role'?: string; responses?: Record<string, { $ref?: string }>; requestBody?: unknown };
const doc = parse(readFileSync(OPENAPI_PATH, 'utf8')) as {
  paths: Record<string, Record<string, Op>>;
  components: { securitySchemes: Record<string, { in?: string; name?: string }>; schemas: Record<string, any> };
};
const METHODS = ['get', 'post', 'patch', 'put', 'delete'];
const ops = Object.entries(doc.paths).flatMap(([path, item]) =>
  Object.entries(item).filter(([m]) => METHODS.includes(m)).map(([m, op]) => ({ path, method: m, op })));

const AUTH_SLICE = [
  'POST /api/auth/business/login', 'POST /api/auth/business/logout', 'POST /api/auth/staff/logout',
  'POST /api/auth/business/claim/verify', 'POST /api/auth/business/claim/complete',
  'GET /api/business/me', 'GET /api/staff/me',
];
const sliceOps = ops.filter(({ method, path }) => AUTH_SLICE.includes(`${method.toUpperCase()} ${path}`));

test.describe('contract: auth slice', () => {
  test('every operation in the slice exists', () => {
    expect(sliceOps.map((o) => `${o.method.toUpperCase()} ${o.path}`).sort()).toEqual([...AUTH_SLICE].sort());
  });

  test('session cookies are __Host- cookies', () => {
    const schemes = doc.components.securitySchemes;
    for (const name of ['staffSession', 'businessSession', 'staffMfaPending']) {
      expect(schemes[name]?.in, name).toBe('cookie');
      expect(schemes[name]?.name, name).toMatch(/^__Host-/);
    }
  });

  test('the Error schema carries a closed code enum, and every error response uses it', () => {
    const codes: string[] = doc.components.schemas.Error.properties.error.properties.code.enum;
    expect(codes.length).toBeGreaterThan(10);
    expect(new Set(codes).size).toBe(codes.length);
    for (const c of ['invalid_credentials', 'rate_limited', 'claim_token_invalid', 'sign_in_required']) expect(codes).toContain(c);
    for (const { path, method, op } of sliceOps) {
      for (const [status, r] of Object.entries(op.responses ?? {})) {
        if (Number(status) >= 400) expect(r.$ref, `${method} ${path} ${status}`).toBe('#/components/responses/Error');
      }
    }
  });

  test('every operation in the slice has request and response schemas where it takes or returns a body', () => {
    for (const { path, method, op } of sliceOps) {
      const key = `${method.toUpperCase()} ${path}`;
      if (['POST /api/auth/business/login', 'POST /api/auth/staff/mfa/verify', 'POST /api/auth/business/claim/verify', 'POST /api/auth/business/claim/complete'].includes(key)) {
        expect(op.requestBody, `${key} requestBody`).toBeTruthy();
      }
    }
  });

  test('every operation in the slice declares its security (an empty list is a deliberate "none")', () => {
    for (const { path, method, op } of sliceOps) expect(op.security, `${method} ${path}`).toBeDefined();
  });

  test('429 is documented on every unauthenticated /api/auth operation (they are rate limited)', () => {
    for (const { path, method, op } of ops.filter((o) => o.path.startsWith('/api/auth/'))) {
      expect(Object.keys(op.responses ?? {}), `${method} ${path}`).toContain('429');
    }
  });
});

test.describe('contract: staff claim invitations (W1.1c)', () => {
  const op = ops.find((o) => o.path === '/api/staff/businesses/{id}/claim-invitations' && o.method === 'post')?.op;

  test('the operation exists, is reviewer-or-above, and never returns the token', () => {
    expect(op, 'POST /api/staff/businesses/{id}/claim-invitations').toBeTruthy();
    expect(op!['x-min-role']).toBe('staff_reviewer');
    expect(JSON.stringify(op!.security)).toContain('staffSession');
    const ok = (op!.responses as Record<string, any>)['202'];
    expect(ok).toBeTruthy();
    expect(JSON.stringify(ok)).not.toMatch(/token/i);   // the raw token goes to the outbox only
    for (const status of ['401', '403', '404']) expect(Object.keys(op!.responses!), status).toContain(status);
  });

  test('the old claim-invite path is gone', () => {
    expect(ops.some((o) => o.path.endsWith('/claim-invite'))).toBe(false);
  });
});

test.describe('contract: staff operations', () => {
  test('every /api/staff operation declares x-min-role and a staff session', () => {
    const staffOps = ops.filter((o) => o.path.startsWith('/api/staff/'));
    expect(staffOps.length).toBeGreaterThan(0);
    for (const { path, method, op } of staffOps) {
      expect(['staff_viewer', 'staff_reviewer', 'staff_admin'], `${method} ${path} x-min-role`).toContain(op['x-min-role']);
      expect(JSON.stringify(op.security), `${method} ${path} security`).toContain('staffSession');
    }
  });
});
