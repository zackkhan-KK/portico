/**
 * Generate the synthetic Lake Forest dataset as idempotent SQL.
 *
 *   npm run seed:lakeforest -- [--out FILE] [--businesses 8000] [--attachments 300] [--seed 24301]
 *
 * Load AFTER db/migrations/*.sql and db/seed/001_lakeforest.sql, as the migration
 * role (not portico_app). Default output: tests/.generated/lakeforest-synthetic.sql
 */
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { parseArgs } from 'node:util';
import { REPO_ROOT } from '../lib/paths.ts';
import { readFormDefinitions } from '../lib/forms.ts';
import { generateLakeForest, toSql } from '../lib/seed/lakeforest.ts';

const { values } = parseArgs({
  options: {
    out: { type: 'string', default: join(REPO_ROOT, 'tests/.generated/lakeforest-synthetic.sql') },
    businesses: { type: 'string', default: '8000' },
    attachments: { type: 'string', default: '300' },
    seed: { type: 'string', default: String(0x5eed) },
  },
});

const forms = readFormDefinitions(readFileSync(join(REPO_ROOT, 'db/seed/001_lakeforest.sql'), 'utf8'));
const ds = generateLakeForest({
  forms,
  businesses: Number(values.businesses),
  withAttachments: Number(values.attachments),
  seed: Number(values.seed),
});
mkdirSync(dirname(values.out!), { recursive: true });
writeFileSync(values.out!, toSql(ds));
console.log(
  `wrote ${values.out}: ${ds.businesses.length} businesses, ${ds.submissions.length} submissions, ` +
    `${ds.documents.length} documents on ${new Set(ds.documents.map((d) => d.submission_id)).size} submissions`,
);
