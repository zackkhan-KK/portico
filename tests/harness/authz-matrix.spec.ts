import { test, expect } from '@playwright/test';
import { parseOperations, loadOperations } from '../lib/openapi.ts';
import { MATRIX, ROLES, type Role, type Expectation } from '../authz/matrix.ts';

test.describe('openapi loader', () => {
  test('lists every method/path pair with its declared responses', () => {
    const ops = parseOperations(`
openapi: 3.1.0
paths:
  /a/{id}:
    get: { tags: [x], responses: { "200": { description: ok }, "404": { description: no } } }
    patch: { responses: { "200": { description: ok } } }
    parameters: []
`);
    expect(ops).toEqual([
      { key: 'GET /a/{id}', method: 'GET', path: '/a/{id}', tags: ['x'], responses: ['200', '404'] },
      { key: 'PATCH /a/{id}', method: 'PATCH', path: '/a/{id}', tags: [], responses: ['200'] },
    ]);
  });
});

test.describe('role x endpoint matrix is complete and coherent', () => {
  const ops = loadOperations();
  const isAllowed = (e: Expectation) => e === 'allow' || (typeof e === 'number' && e >= 200 && e < 300);
  const isPublicOrAuth = (path: string) => path.startsWith('/api/public/') || path.startsWith('/api/auth/');

  test('the contract has operations to test', () => {
    expect(ops.length).toBeGreaterThan(0);
  });

  test('every openapi operation has a matrix row', () => {
    const missing = ops.map((o) => o.key).filter((k) => !(k in MATRIX));
    expect(missing, 'add these to tests/authz/matrix.ts').toEqual([]);
  });

  test('no matrix row for an operation the contract no longer has', () => {
    const keys = new Set(ops.map((o) => o.key));
    expect(Object.keys(MATRIX).filter((k) => !keys.has(k))).toEqual([]);
  });

  test('every row states an expectation for every role', () => {
    const gaps = Object.entries(MATRIX).flatMap(([k, row]) =>
      ROLES.filter((r) => row.expect[r] === undefined).map((r) => `${k} :: ${r}`),
    );
    expect(gaps).toEqual([]);
  });

  test('success codes in the matrix are ones the contract declares', () => {
    const declared = new Map(ops.map((o) => [o.key, o.responses]));
    const wrong = Object.entries(MATRIX).flatMap(([k, row]) =>
      ROLES.map((r) => row.expect[r])
        .filter((e): e is number => typeof e === 'number' && e < 300 && !declared.get(k)?.includes(String(e)))
        .map((e) => `${k} expects ${e}`),
    );
    expect(wrong).toEqual([]);
  });

  test('no unauthenticated or wrong-audience role is ever allowed past a protected route', () => {
    const leaks: string[] = [];
    for (const [k, row] of Object.entries(MATRIX)) {
      const path = k.split(' ')[1]!;
      if (isPublicOrAuth(path)) continue;
      const denied: Role[] = ['anonymous', 'staff_mfa_pending', 'staff_other_tenant'];
      if (path.startsWith('/api/staff/')) denied.push('business_owner', 'business_other');
      if (path.startsWith('/api/business/')) denied.push('staff_viewer', 'staff_reviewer', 'staff_admin');
      for (const r of denied) if (isAllowed(row.expect[r])) leaks.push(`${k} allows ${r}`);
    }
    expect(leaks).toEqual([]);
  });

  test('staff roles are monotonic: viewer <= reviewer <= admin', () => {
    const broken = Object.entries(MATRIX)
      .filter(([, row]) => {
        const [v, rv, a] = (['staff_viewer', 'staff_reviewer', 'staff_admin'] as const).map((r) => isAllowed(row.expect[r]));
        return (v && !rv) || (rv && !a);
      })
      .map(([k]) => k);
    expect(broken).toEqual([]);
  });
});
