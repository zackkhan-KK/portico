import { test, expect } from '@playwright/test';

/**
 * The api:idempotency-conflict surface probe decides whether the F8 test RUNS or SKIPS. A skip hides a failure, so the probe must say "absent" only when the surface
 * really is absent (followup-1 round 2, blocker 2): an unreachable app, a form route that is 404/405/501, or a different body answered as a replay (200/201).
 * A first registration that is not 201 (400, 429, 5xx), a conflicting body that is neither 409 nor a replay, a form that is not 200, a body that is not JSON and a
 * schema of an unknown shape are all "present": the test then runs and fails with the real status. A fake request context plays the app.
 * PROBE_MODULE points the spec at another copy of the fixtures module (used to record the red run against the probe as it was).
 */
type Reply = { status: number; json?: unknown; jsonThrows?: Error } | Error;
const mod = await import(process.env.PROBE_MODULE ?? '../fixtures/surfaces.ts');
const probe = mod.idempotencyConflictProbe as (ctx: { request: unknown; browser: () => Promise<never>; baseURL: string }) => Promise<{ present: boolean; detail: string }>;

const FORM = { version: 3, title: 'Business Registration Form', schema: { sections: [{ fields: [{ key: 'legal_name', label: 'Legal name', type: 'text', required: true }] }] } };
const respond = (r: Reply) => {
  if (r instanceof Error) throw r;
  return { status: () => r.status, json: async () => { if (r.jsonThrows) throw r.jsonThrows; return r.json; } };
};
/** get: the form; post: the first registration, then the conflicting body. Anything the probe asks beyond the script is a test failure. */
function run(script: { form: Reply; first?: Reply; second?: Reply }) {
  const posts = [script.first, script.second];
  let n = 0;
  const request = {
    get: async () => respond(script.form),
    post: async () => { const r = posts[n++]; if (!r) throw new Error('the probe made a request the script did not expect'); return respond(r); },
  };
  return probe({ request, browser: async () => { throw new Error('no browser'); }, baseURL: 'https://lakeforest.localhost:7443' });
}
const okForm: Reply = { status: 200, json: FORM };

test.describe('idempotency probe: absent only when it really is absent', () => {
  test('the app cannot be reached: absent', async () => {
    const r = await run({ form: new Error('apiRequestContext.get: connect ECONNREFUSED 127.0.0.1:7443') });
    expect(r.present).toBe(false);
    expect(r.detail).toContain('app not reachable');
  });

  for (const status of [404, 405, 501]) {
    test(`the form route answers ${status}: absent`, async () => {
      expect((await run({ form: { status } })).present).toBe(false);
    });
  }

  for (const status of [200, 201]) {
    test(`a different body under a used key answered ${status} (a replay, migration 011 missing): absent`, async () => {
      const r = await run({ form: okForm, first: { status: 201 }, second: { status } });
      expect(r.present).toBe(false);
      expect(r.detail).toContain('migration 011 is not in this build');
    });
  }

  test('a different body under a used key answers 409: present', async () => {
    expect((await run({ form: okForm, first: { status: 201 }, second: { status: 409 } })).present).toBe(true);
  });
});

test.describe('idempotency probe: everything else is present, so the test runs and fails with the real status', () => {
  for (const status of [400, 429, 500, 503]) {
    test(`the form answers ${status}`, async () => {
      const r = await run({ form: { status } });
      expect(r.present, r.detail).toBe(true);
      expect(r.detail).toContain(String(status));
    });
    test(`the probe's FIRST registration answers ${status}`, async () => {
      const r = await run({ form: okForm, first: { status } });
      expect(r.present, r.detail).toBe(true);
      expect(r.detail).toContain(`${status}, not 201`);
    });
  }

  for (const status of [400, 429, 500]) {
    test(`the conflicting body answers ${status}`, async () => {
      const r = await run({ form: okForm, first: { status: 201 }, second: { status } });
      expect(r.present, r.detail).toBe(true);
      expect(r.detail).toContain(String(status));
    });
  }

  test('a form whose schema has a shape the probe does not know (sections is not a list)', async () => {
    const r = await run({ form: { status: 200, json: { version: 1, schema: { sections: 'nope' } } } });
    expect(r.present, r.detail).toBe(true);
    expect(r.detail).toContain('shape this probe does not know');
  });

  test('a form whose schema has no sections at all', async () => {
    const r = await run({ form: { status: 200, json: { version: 1, schema: {} } } });
    expect(r.present, r.detail).toBe(true);
  });

  test('a form body that is not JSON', async () => {
    const r = await run({ form: { status: 200, jsonThrows: new SyntaxError('Unexpected token < in JSON at position 0') } });
    expect(r.present, r.detail).toBe(true);
  });

  test('an unexpected error that is not a network error (a TypeError) is not an absence', async () => {
    const r = await run({ form: new TypeError("Cannot read properties of undefined (reading 'status')") });
    expect(r.present, r.detail).toBe(true);
    expect(r.detail).toContain('not an absence');
  });

  test('the first POST fails with a network error: absent (the app went away)', async () => {
    const r = await run({ form: okForm, first: new Error('apiRequestContext.post: socket hang up') });
    expect(r.present).toBe(false);
  });
});
