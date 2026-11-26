import { test, expect } from '@playwright/test';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { classifyApiProbe, SURFACES } from '../fixtures/surfaces.ts';
import { parseAccounts } from '../fixtures/accounts.ts';
import { FLOWS } from '../e2e/flows.ts';

test.describe('surface probe classification', () => {
  test('unreachable app is missing, with the reason', () => {
    expect(classifyApiProbe({ error: 'connect ECONNREFUSED 127.0.0.1:8080' })).toEqual({
      present: false,
      detail: 'app not reachable (connect ECONNREFUSED 127.0.0.1:8080)',
    });
  });

  for (const status of [404, 405, 501]) {
    test(`HTTP ${status} means the route is not built yet`, () => {
      expect(classifyApiProbe({ status }).present).toBe(false);
    });
  }

  for (const status of [200, 201, 202, 204, 400, 401, 403, 410, 415, 429]) {
    test(`HTTP ${status} means the route exists`, () => {
      expect(classifyApiProbe({ status }).present).toBe(true);
    });
  }

  test('a 5xx is not "missing": it must fail the test, not skip it', () => {
    expect(classifyApiProbe({ status: 500 }).present).toBe(true);
  });
});

test.describe('flow manifest', () => {
  test('there are six demo flows', () => {
    expect(Object.keys(FLOWS)).toHaveLength(6);
  });

  test('every surface a flow waits on is registered with an owning workstream', () => {
    const unknown = Object.values(FLOWS).flatMap((f) => f.surfaces.filter((s) => !(s in SURFACES)).map((s) => `${f.id}: ${s}`));
    expect(unknown).toEqual([]);
    for (const s of Object.values(SURFACES)) expect(s.workstream.length).toBeGreaterThan(0);
  });

  test('each flow has exactly one spec file, and that spec gates on its manifest entry', () => {
    const dir = join(import.meta.dirname, '../e2e/flows');
    const files = readdirSync(dir).filter((f) => f.endsWith('.spec.ts'));
    for (const flow of Object.values(FLOWS)) {
      const matches = files.filter((f) => readFileSync(join(dir, f), 'utf8').includes(`FLOWS.${flow.id}`));
      expect(matches, `${flow.id} spec`).toHaveLength(1);
    }
  });
});

test.describe('test accounts file', () => {
  const valid = {
    otherTenantBaseURL: 'http://othercity.localhost:8080',
    staff: {
      staff_viewer: { email: 'v@staff.example', password: 'p', totpSecret: 'GEZDGNBV' },
      staff_reviewer: { email: 'r@staff.example', password: 'p', totpSecret: 'GEZDGNBV' },
      staff_admin: { email: 'a@staff.example', password: 'p', totpSecret: 'GEZDGNBV' },
    },
    otherTenantStaffAdmin: { email: 'o@staff.example', password: 'p', totpSecret: 'GEZDGNBV' },
    business: {
      business_owner: { email: 'owner@biz.example', password: 'p' },
      business_other: { email: 'other@biz.example', password: 'p' },
    },
    records: {
      ownedBusinessId: '00000000-0000-4000-8000-000000000001',
      anyBusinessId: '00000000-0000-4000-8000-000000000002',
      unclaimedBusinessId: '00000000-0000-4000-8000-000000000003',
      submissionId: '00000000-0000-4000-8000-000000000004',
    },
  };

  test('a complete file parses', () => {
    expect(parseAccounts(JSON.stringify(valid)).staff.staff_admin.email).toBe('a@staff.example');
  });

  test('a missing entry is named in the error', () => {
    const broken = structuredClone(valid) as Record<string, any>;
    delete broken.staff.staff_reviewer;
    delete broken.records.submissionId;
    expect(() => parseAccounts(JSON.stringify(broken))).toThrow(/staff\.staff_reviewer.*records\.submissionId/s);
  });
});
