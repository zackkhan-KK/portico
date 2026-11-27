import { execFileSync } from 'node:child_process';

/**
 * Fixture writes for e2e specs, through psql and $DATABASE_URL. That role is the privileged migration
 * role (see db.ts), so it bypasses RLS: it is for arranging a test's starting state and for simulating
 * "someone else changed this" (a second user), never for the thing under test. Values are interpolated
 * by the caller; callers pass only literals they wrote or ids they read back, never user input.
 */
function psql(sql: string): string {
  const url = process.env.DATABASE_URL;
  if (!url) throw new Error('DATABASE_URL not set');
  return execFileSync('psql', [url, '-v', 'ON_ERROR_STOP=1', '-qAtc', sql], { encoding: 'utf8' }).trim();
}

/** Run a statement that returns no rows. */
export const execSql = (sql: string): void => void psql(sql);

/** Run a statement that returns one value (e.g. `insert ... returning id`). */
export const scalarSql = (sql: string): string => psql(sql);

export type FixtureSubmission = { id: string; businessName: string };

/**
 * One submission with its own business, in the named tenant, tagged so a later run can clear it.
 * `minutesAhead` places it in the queue: the queue is newest first and fixtures are dated a day ahead,
 * so they sit above anything real and a larger value sorts higher.
 */
export function createSubmission(opts: {
  tenant: string;
  businessName: string;
  status?: 'submitted' | 'in_review' | 'needs_info' | 'accepted' | 'declined';
  minutesAhead?: number;
  /** The form key; the tenant must own it (lakeforest: commercial_registration and home_occupancy). */
  form?: string;
}): FixtureSubmission {
  const { tenant, businessName, status = 'submitted', minutesAhead = 0, form = 'commercial_registration' } = opts;
  if (!/^[a-z0-9_]+$/.test(form)) throw new Error(`unsafe form key: ${form}`);
  if (!/^[A-Za-z0-9 ._-]+$/.test(businessName)) throw new Error(`unsafe fixture name: ${businessName}`);
  if (!/^[a-z0-9-]+$/.test(tenant)) throw new Error(`unsafe tenant slug: ${tenant}`);
  const businessId = scalarSql(
    `insert into business (tenant_id, legal_name, source) select id, '${businessName}', 'staff' from tenant where slug = '${tenant}' returning id`,
  );
  // The tenant must already own an active commercial_registration form: lakeforest from its seed, docscity from
  // tests/E2eProvision. Forms are never created here (docs/reviews/W4.2-round1.md, R2).
  const id = scalarSql(`
    insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitter_email, submitted_at)
    select f.tenant_id, '${businessId}', f.id, f.version,
           jsonb_build_object('legal_name', '${businessName}', 'employees', 3), '${status}',
           'e2e-submitter@example.test', now() + interval '1 day' + interval '${minutesAhead} minutes'
    from form_definition f join tenant t on t.id = f.tenant_id
    where t.slug = '${tenant}' and f.key = '${form}' and f.is_active
    returning id`);
  if (!id) throw new Error(`tenant ${tenant} has no active ${form} form: run tests/E2eProvision first`);
  return { id, businessName };
}

/** Remove the fixtures any earlier run left behind, so the queue stays one page long. */
export function clearFixtures(): void {
  // Fixtures are recognised by their business name, never by a marker inside the stored answers.
  execSql(`delete from submission where business_id in (select id from business where source = 'staff' and legal_name like 'W42 %')`);
  execSql(`delete from business where source = 'staff' and legal_name like 'W42 %'`);
}

/** Change an application's status the way another reviewer's decision would, without going through the app. */
export function setStatus(id: string, status: 'submitted' | 'in_review' | 'needs_info' | 'accepted' | 'declined'): void {
  execSql(`update submission set status = '${status}' where id = '${id}'`);
}

/** Change the row the way a second reviewer saving a decision would, without going through the app. */
export function touchSubmission(id: string): void {
  execSql(`update submission set status = status where id = '${id}'`);
}

/** Attach a file record to a submission. The bytes are not in any store: only the row the pane lists. */
export function addDocument(
  submissionId: string,
  filename: string,
  scan: 'pending' | 'clean' | 'infected' | 'skipped',
  bytes = 2048,
): string {
  if (!/^[A-Za-z0-9 ._-]+$/.test(filename)) throw new Error(`unsafe fixture file name: ${filename}`);
  return scalarSql(`
    insert into submission_document (tenant_id, submission_id, filename, content_type, byte_size, storage_key, checksum, scan_status)
    select tenant_id, id, '${filename}', 'application/pdf', ${bytes}, 'e2e/' || gen_random_uuid()::text, 'sha256:e2e', '${scan}'
    from submission where id = '${submissionId}'
    returning id`);
}

/**
 * Many applications at once, for paging: `count` submissions for one tenant, each with its own business named
 * "<prefix> 001", "<prefix> 002", ..., dated a day or two ahead so they sort above real data, one minute apart.
 * The prefix must start "W42 " so clearFixtures() removes them.
 */
export function createManySubmissions(opts: {
  tenant: string;
  prefix: string;
  count: number;
  status: 'submitted' | 'in_review' | 'needs_info' | 'accepted' | 'declined';
  /** The form key; the tenant must own it. Defaults to commercial_registration. */
  form?: string;
}): void {
  const { tenant, prefix, count, status, form = 'commercial_registration' } = opts;
  if (!/^[a-z0-9_]+$/.test(form)) throw new Error(`unsafe form key: ${form}`);
  if (!/^W42 [A-Za-z0-9 ._-]+$/.test(prefix)) throw new Error(`fixture prefix must start "W42 " and be plain: ${prefix}`);
  if (!/^[a-z0-9-]+$/.test(tenant)) throw new Error(`unsafe tenant slug: ${tenant}`);
  if (!Number.isInteger(count) || count < 1 || count > 500) throw new Error(`bad count: ${count}`);
  execSql(`
    with made as (
      insert into business (tenant_id, legal_name, source)
      select t.id, '${prefix} ' || lpad(g::text, 3, '0'), 'staff' from tenant t, generate_series(1, ${count}) g where t.slug = '${tenant}'
      returning id, legal_name
    )
    insert into submission (tenant_id, business_id, form_definition_id, form_version, data, status, submitter_email, submitted_at)
    select f.tenant_id, m.id, f.id, f.version, jsonb_build_object('legal_name', m.legal_name, 'employees', 3), '${status}',
           'e2e-submitter@example.test', now() + interval '2 days' + row_number() over (order by m.legal_name) * interval '1 minute'
    from made m
    join form_definition f on f.tenant_id = (select id from tenant where slug = '${tenant}') and f.key = '${form}' and f.is_active`);
}
