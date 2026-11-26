/**
 * Synthetic Lake Forest business records for load, pagination, export and demo
 * testing. Every value is invented:
 *   - business and street names are built from invented stems, not real words
 *   - email and web domains are under .example (RFC 2606, never resolvable)
 *   - phones are in 555-0100..0199, the range reserved for fiction
 * Nothing is scraped, and the City's published registration list is not used.
 */
import { createHash } from 'node:crypto';
import { formFields, type FormDefinition, type FormField } from '../forms.ts';

export type Business = {
  id: string;
  account_id: null;
  legal_name: string;
  dba: string | null;
  business_type: string;
  naics: string | null;
  contact_name: string;
  contact_email: string;
  contact_phone: string | null;
  address_line1: string;
  address_line2: string | null;
  city: string;
  state: string;
  postal_code: string;
  website: string | null;
  status: 'active' | 'inactive' | 'closed';
  source: 'migration' | 'portal' | 'staff';
  created_at: string;
  updated_at: string;
};
export type Submission = {
  id: string;
  business_id: string;
  form_key: string;
  data: Record<string, unknown>;
  status: 'submitted' | 'in_review' | 'needs_info' | 'accepted' | 'declined';
  submitter_email: string;
  submitted_at: string;
  reviewed_at: string | null;
};
export type Document = {
  id: string;
  submission_id: string;
  filename: string;
  content_type: string;
  byte_size: number;
  storage_key: string;
  checksum: string;
  scan_status: 'pending' | 'clean' | 'skipped';
  uploaded_at: string;
};
export type Dataset = {
  meta: { synthetic: true; seed: number; tenant: 'lakeforest'; from: string; to: string };
  businesses: Business[];
  submissions: Submission[];
  documents: Document[];
};
export type Options = {
  forms: FormDefinition[];
  businesses?: number;
  withAttachments?: number;
  seed?: number;
  from?: string;
  to?: string;
};

// ---- deterministic randomness ----
function mulberry32(seed: number) {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}
type Rng = ReturnType<typeof mulberry32>;
const pick = <T>(r: Rng, xs: readonly T[]): T => xs[Math.floor(r() * xs.length)]!;
const weighted = <T extends string>(r: Rng, table: Record<T, number>): T => {
  const total = Object.values<number>(table).reduce((a, b) => a + b, 0);
  let x = r() * total;
  for (const [k, w] of Object.entries<number>(table)) if ((x -= w) < 0) return k as T;
  return Object.keys(table)[0] as T;
};
const int = (r: Rng, lo: number, hi: number) => lo + Math.floor(r() * (hi - lo + 1));
function uuid(r: Rng): string {
  const b = Array.from({ length: 16 }, () => Math.floor(r() * 256));
  b[6] = (b[6]! & 0x0f) | 0x40;
  b[8] = (b[8]! & 0x3f) | 0x80;
  const h = b.map((x) => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

// ---- invented vocabulary ----
const STEM_A = ['Zan', 'Quor', 'Vel', 'Thal', 'Orv', 'Kesh', 'Myr', 'Brax', 'Ilv', 'Wex', 'Yor', 'Fen', 'Dro', 'Lux', 'Pry', 'Sorv', 'Tamb', 'Uln', 'Gry', 'Hask'];
const STEM_B = ['ivo', 'enna', 'ax', 'orra', 'ille', 'ent', 'ova', 'ith', 'uma', 'ex', 'ara', 'one', 'iss', 'ulo', 'ane'];
const NOUNS: Record<string, string[]> = {
  Retail: ['Goods', 'Outfitters', 'Mercantile', 'Supply', 'Boutique'],
  'Restaurant or food service': ['Kitchen', 'Bakery', 'Cafe', 'Taqueria', 'Bistro'],
  'Professional services': ['Consulting', 'Advisors', 'Accounting', 'Legal Group', 'Design'],
  'Medical or health': ['Wellness', 'Dental', 'Physical Therapy', 'Optometry', 'Clinic'],
  Manufacturing: ['Fabrication', 'Components', 'Machining', 'Plastics', 'Assembly'],
  'Construction or trades': ['Builders', 'Electric', 'Plumbing', 'Roofing', 'Landscaping'],
  Technology: ['Labs', 'Software', 'Systems', 'Analytics', 'Networks'],
  Nonprofit: ['Foundation', 'Alliance', 'Collective', 'Society', 'Fund'],
  Other: ['Services', 'Works', 'Company', 'Ventures', 'Studio'],
};
const NAICS: Record<string, string | null> = {
  Retail: '44', 'Restaurant or food service': '72', 'Professional services': '54', 'Medical or health': '62',
  Manufacturing: '31', 'Construction or trades': '23', Technology: '51', Nonprofit: '81', Other: null,
};
const SUFFIX = ['LLC', 'Inc.', 'Co.', 'Group', 'Partners', 'Corp.', 'LP'];
const FIRST = ['Alex', 'Jordan', 'Sam', 'Taylor', 'Morgan', 'Riley', 'Casey', 'Jamie', 'Avery', 'Quinn', 'Rowan', 'Drew', 'Parker', 'Reese', 'Skyler', 'Emerson', 'Harper', 'Logan', 'Dakota', 'Finley'];
const STREET_KIND = ['Way', 'Lane', 'Court', 'Drive', 'Circle', 'Parkway'];
const ZIPS = ['92630', '92610'];
const HOME_TYPES = ['Tutoring', 'Bookkeeping', 'Online retail', 'Graphic design', 'Pet grooming', 'Photography'];
const FILES: [string, string][] = [
  ['lease-agreement.pdf', 'application/pdf'],
  ['certificate-of-insurance.pdf', 'application/pdf'],
  ['state-registration.pdf', 'application/pdf'],
  ['storefront-photo.jpg', 'image/jpeg'],
  ['floor-plan.png', 'image/png'],
  ['owner-statement.docx', 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'],
];

const slug = (s: string) => s.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
const stem = (r: Rng) => pick(r, STEM_A) + pick(r, STEM_B);
const iso = (ms: number) => new Date(ms).toISOString();
const DAY = 86_400_000;

export function generateLakeForest(opts: Options): Dataset {
  const {
    forms,
    businesses: count = 8000,
    withAttachments = 300,
    seed = 0x5eed,
    from = '2024-11-27T00:00:00Z',
    to = '2026-11-26T23:59:59Z',
  } = opts;
  const r = mulberry32(seed);
  const t0 = Date.parse(from);
  const t1 = Date.parse(to);
  const commercial = forms.find((f) => formFields(f).some((x) => x.type === 'file_multi'));
  const home = forms.find((f) => f !== commercial);
  if (!commercial) throw new Error('no form with a file field: cannot generate attachments');
  const types = formFields(commercial).find((f) => f.key === 'business_type')?.options ?? Object.keys(NOUNS);

  const names = new Set<string>();
  const businesses: Business[] = [];
  for (let i = 0; i < count; i++) {
    const business_type = pick(r, types);
    let legal_name = '';
    let brand = '';
    for (let attempt = 0; !legal_name || names.has(legal_name); attempt++) {
      brand = stem(r);
      legal_name = `${brand} ${pick(r, NOUNS[business_type] ?? NOUNS.Other!)} ${pick(r, SUFFIX)}`;
      if (attempt > 20) legal_name = `${legal_name} ${i}`;
    }
    names.add(legal_name);
    const created = t0 + Math.floor(r() * (t1 - t0));
    const updated = r() < 0.6 ? created : created + Math.floor(r() * (t1 - created) * 0.3);
    const domain = `${slug(legal_name.replace(/ (LLC|Inc\.|Co\.|Group|Partners|Corp\.|LP)( \d+)?$/, ''))}.example`;
    const first = pick(r, FIRST);
    businesses.push({
      id: uuid(r),
      account_id: null,
      legal_name,
      dba: r() < 0.15 ? `${brand} ${pick(r, NOUNS[business_type] ?? NOUNS.Other!)}` : null,
      business_type,
      naics: NAICS[business_type] ?? null,
      contact_name: `${first} ${stem(r)}`,
      contact_email: `${first.toLowerCase()}@${domain}`,
      contact_phone: r() < 0.7 ? `(949) 555-01${String(int(r, 0, 99)).padStart(2, '0')}` : null,
      address_line1: `${int(r, 100, 29999)} ${stem(r)} ${pick(r, STREET_KIND)}`,
      address_line2: r() < 0.15 ? `Suite ${int(r, 100, 450)}` : null,
      city: 'Lake Forest',
      state: 'CA',
      postal_code: pick(r, ZIPS),
      website: r() < 0.5 ? `https://${domain.replace(/\.example$/, '')}.example` : null,
      status: weighted(r, { active: 78, inactive: 15, closed: 7 }),
      source: weighted(r, { migration: 85, portal: 12, staff: 3 }),
      created_at: iso(created),
      updated_at: iso(updated),
    });
  }

  const submissions: Submission[] = [];
  for (const b of businesses) {
    if (b.source === 'migration' && r() >= 0.3) continue;
    const form = home && r() < 0.15 ? home : commercial;
    const submitted = Date.parse(b.created_at);
    const ageDays = (t1 - submitted) / DAY;
    const openShare = ageDays < 14 ? 0.8 : ageDays < 60 ? 0.35 : 0.05;
    const status: Submission['status'] =
      r() < openShare
        ? weighted(r, { submitted: 50, in_review: 30, needs_info: 20 })
        : weighted(r, { accepted: 85, declined: 15 });
    const reviewed = status === 'submitted' ? null : Math.min(t1, submitted + int(r, 1, 20) * DAY);
    submissions.push({
      id: uuid(r),
      business_id: b.id,
      form_key: form.key,
      data: formData(r, formFields(form), b),
      status,
      submitter_email: b.contact_email,
      submitted_at: b.created_at,
      reviewed_at: reviewed === null ? null : iso(reviewed),
    });
  }

  const eligible = submissions.filter((s) => s.form_key === commercial.key);
  if (eligible.length < withAttachments) {
    throw new Error(`only ${eligible.length} submissions accept files; cannot attach to ${withAttachments}`);
  }
  // Partial Fisher-Yates: choose exactly `withAttachments` distinct submissions.
  for (let i = 0; i < withAttachments; i++) {
    const j = i + Math.floor(r() * (eligible.length - i));
    [eligible[i], eligible[j]] = [eligible[j]!, eligible[i]!];
  }
  const fileField = formFields(commercial).find((f) => f.type === 'file_multi')!;
  const maxBytes = fileField.max_bytes ?? 10_485_760;
  const documents: Document[] = [];
  for (const s of eligible.slice(0, withAttachments)) {
    const n = int(r, 1, Math.min(3, fileField.max_files ?? 3));
    for (let k = 0; k < n; k++) {
      const [filename, content_type] = pick(r, FILES.filter(([, ct]) => fileField.accept?.includes(ct) ?? true));
      const id = uuid(r);
      documents.push({
        id,
        submission_id: s.id,
        filename,
        content_type,
        byte_size: Math.min(maxBytes, Math.floor(15_000 * Math.exp(r() * Math.log(maxBytes / 16_000)))),
        storage_key: `seed/${uuid(r)}`,
        checksum: createHash('sha256').update(`${seed}:${id}`).digest('hex'),
        scan_status: weighted(r, { clean: 95, pending: 4, skipped: 1 }),
        uploaded_at: s.submitted_at,
      });
    }
  }

  return { meta: { synthetic: true, seed, tenant: 'lakeforest', from, to }, businesses, submissions, documents };
}

/** Submission payload built from the form definition, so it validates against the stored schema. */
function formData(r: Rng, fields: FormField[], b: Business): Record<string, unknown> {
  const data: Record<string, unknown> = {};
  for (const f of fields) {
    const column = f.maps_to?.startsWith('business.') ? f.maps_to.slice('business.'.length) : undefined;
    const fromBusiness = column ? (b as unknown as Record<string, unknown>)[column] : undefined;
    let v: unknown;
    if (fromBusiness !== undefined && fromBusiness !== null) v = fromBusiness;
    else if (f.key === 'business_type') v = f.options ? b.business_type : pick(r, HOME_TYPES);
    else if (f.type === 'checkbox') v = f.required ? true : r() < 0.7;
    else if (f.type === 'date') v = b.created_at.slice(0, 10);
    else if (f.type === 'number') v = int(r, f.min ?? 0, 40);
    else if (f.type === 'file_multi') v = undefined; // files live in submission_document
    else if (f.required) v = f.default ?? `${f.label}`;
    if (v !== undefined) data[f.key] = v;
  }
  return data;
}

// ---- SQL ----
const q = (v: unknown): string =>
  v === null || v === undefined ? 'null' : typeof v === 'number' ? String(v) : `'${String(v).replace(/'/g, "''")}'`;

function batches<T>(rows: T[], size = 500): T[][] {
  const out: T[][] = [];
  for (let i = 0; i < rows.length; i += size) out.push(rows.slice(i, i + size));
  return out;
}

export function toSql(ds: Dataset): string {
  const out: string[] = [
    `-- SYNTHETIC Lake Forest dataset (seed ${ds.meta.seed}). Invented records, not real businesses.`,
    `-- ${ds.businesses.length} businesses, ${ds.submissions.length} submissions, ${ds.documents.length} documents.`,
    `-- Generated by tests/seed/generate-lakeforest.ts. Idempotent: re-running inserts nothing new.`,
    'begin;',
    "select set_config('app.tenant_id', (select id::text from resolve_tenant('lakeforest')), true);",
    "select set_config('app.actor_type', 'staff', true);",
    "do $$ begin if app_tenant() is null then raise exception 'tenant lakeforest not found: load db/seed/001_lakeforest.sql first'; end if; end $$;",
  ];
  const bcols = ['id', 'legal_name', 'dba', 'business_type', 'naics', 'contact_name', 'contact_email', 'contact_phone',
    'address_line1', 'address_line2', 'city', 'state', 'postal_code', 'website', 'status', 'source', 'created_at', 'updated_at'] as const;
  for (const chunk of batches(ds.businesses)) {
    out.push(
      `insert into business (tenant_id, account_id, ${bcols.join(', ')}) values\n` +
        chunk.map((b) => `(app_tenant(), null, ${bcols.map((c) => q(b[c])).join(', ')})`).join(',\n') +
        '\non conflict (id) do nothing;',
    );
  }
  for (const chunk of batches(ds.submissions)) {
    out.push(
      'insert into submission (id, tenant_id, business_id, form_definition_id, form_version, data, status, submitter_email, submitted_at, reviewed_at)\n' +
        'select v.id::uuid, app_tenant(), v.business_id::uuid, f.id, f.version, v.data::jsonb, v.status, v.email, v.submitted_at::timestamptz, v.reviewed_at::timestamptz\nfrom (values\n' +
        chunk
          .map((s) => `(${[s.id, s.business_id, s.form_key, JSON.stringify(s.data), s.status, s.submitter_email, s.submitted_at, s.reviewed_at].map(q).join(', ')})`)
          .join(',\n') +
        '\n) as v(id, business_id, form_key, data, status, email, submitted_at, reviewed_at)\n' +
        'join form_definition f on f.tenant_id = app_tenant() and f.key = v.form_key and f.is_active\non conflict (id) do nothing;',
    );
  }
  const dcols = ['id', 'submission_id', 'filename', 'content_type', 'byte_size', 'storage_key', 'checksum', 'scan_status', 'uploaded_at'] as const;
  for (const chunk of batches(ds.documents)) {
    out.push(
      `insert into submission_document (tenant_id, ${dcols.join(', ')}) values\n` +
        chunk.map((d) => `(app_tenant(), ${dcols.map((c) => q(d[c])).join(', ')})`).join(',\n') +
        '\non conflict (id) do nothing;',
    );
  }
  out.push('commit;', '');
  return out.join('\n');
}
