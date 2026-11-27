#!/usr/bin/env node
// The per-job result table of docs/CI-REHEARSAL.md, GENERATED from the job logs (no number is typed). Reads <dir>/<job>.txt and prints a markdown table; with --update-doc <file> it replaces the
// text between the markers `<!-- results-table:begin -->` and `<!-- results-table:end -->` in that file.
//   node artifacts/w6/ci-rehearsal/scripts/results-table.mjs <log dir> [--update-doc docs/CI-REHEARSAL.md] [--cold-dir <dir>]
import fs from 'node:fs';
import path from 'node:path';

const args = process.argv.slice(2);
const dir = args[0]; if (!dir) { console.error('usage: results-table.mjs <log dir> [--update-doc FILE] [--cold-dir DIR]'); process.exit(64); }
const flag = (n) => { const i = args.indexOf(n); return i >= 0 ? args[i + 1] : undefined; };
const JOBS = ['harness', 'dotnet', 'postgres16', 'app', 'mutation', 'gate', 'ledger-red'];

function summarise(job, t) {
  const m = (re) => t.match(re);
  const jobLine = m(/^JOB [\w-]+: (\w+(?: \([^)]*\))?) \((\d+) s of the workflow's (\S+) min limit\)/m);
  const result = jobLine ? jobLine[1] : 'NO RESULT LINE';
  const time = jobLine ? `${(Number(jobLine[2]) / 60).toFixed(1)} min (${jobLine[3]})` : '-';
  let what = '';
  if (job === 'harness') { const p = [...t.matchAll(/^\s+(\d+) passed \(/gm)].pop(); what = p ? `typecheck, ${p[1]} Playwright harness and db tests passed` : ''; }
  if (job === 'dotnet') { const p = m(/Passed!\s+- Failed:\s+(\d+), Passed:\s+(\d+), Skipped:\s+(\d+), Total:\s+(\d+)/); what = p ? `${p[2]} of ${p[4]} tests passed (${p[1]} failed, ${p[3]} skipped); Testcontainers against the host Docker` : ''; }
  // The job logs keep the LAST lines of each step, so a count read from them would undercount (a suite list is cut to its tail): these two rows state step exit codes, which are complete.
  const stepsOf = () => { const e = [...t.matchAll(/^-> exit (\d+)/gm)].map((x) => x[1]); return `${e.length} steps, ${e.filter((c) => c !== '0').length} with a non-zero exit`; };
  if (job === 'postgres16') what = `registration guard, every db suite with its exact pass count, rollbacks, seed, load twice, reconcile (${stepsOf()}; the per-suite counts are in the step's full output, not this tail)`;
  if (job === 'app') { const p = [...t.matchAll(/^\s+(\d+) (passed|skipped|failed|flaky)/gm)].map((x) => `${x[1]} ${x[2]}`); const l = m(/skip ledger: (\d+) skips listed.*?(\d+) passes pinned, (\d+) passed \((\d+) passed, (\d+) failed(?:, (\d+) flaky)?\)/); what = `serve, ready, count probe, provision, authz + e2e (${[...new Set(p)].join(', ')}); ledger: ${l ? `${l[1]} skips equal, ${l[2]} passes pinned, ${l[3]} passed, ${l[5]} failed, ${l[6] ?? '0'} flaky` : 'no ledger line'}`; }
  if (job === 'mutation') { const s = m(/The survivor set equals the ledger exactly: (\d+) accepted survivor\(s\), (\d+) killed, (\d+) inert, (\d+) infra/); what = s ? `self-test, full gate; survivor set equals the ledger (${s[1]} survivors, ${s[2]} killed, ${s[3]} inert, ${s[4]} infra)` : ''; }
  if (job === 'gate') { const a = [...t.matchAll(/needs\.([\w-]+): ASSUMED success/g)].map((x) => x[1]); what = a.length ? `aggregates; ASSUMED (not run): ${a.join(', ')}` : 'aggregates the needed jobs'; }
  if (job === 'ledger-red') what = `nightly, not a required check: the nine-case red proof (${stepsOf()})`;
  const stamp = t.split('\n')[0].slice(0, 7);
  const assumed = job !== 'gate' && /ASSUMED success/.test(t) ? ' (needs ASSUMED)' : '';
  return `| ${job} | ${result}${assumed}: ${what} | ${time} | \`${stamp}\` | \`${job}.txt\` |`;
}

const rows = [];
for (const j of JOBS) { const f = path.join(dir, `${j}.txt`); if (fs.existsSync(f)) rows.push(summarise(j, fs.readFileSync(f, 'utf8'))); }
const cold = flag('--cold-dir');
let table = `| Job | Result | Time here (limit) | Tested sha | Log |\n|---|---|---|---|---|\n${rows.join('\n')}`;
if (cold) for (const j of JOBS) { const f = path.join(cold, `${j}.txt`); if (fs.existsSync(f)) table += `\n${summarise(j, fs.readFileSync(f, 'utf8')).replace(`| ${j} |`, `| ${j} (COLD caches) |`).replace(`\`${j}.txt\``, `\`cold/${j}.txt\``)}`; }
const doc = flag('--update-doc');
if (doc) {
  const text = fs.readFileSync(doc, 'utf8');
  const b = '<!-- results-table:begin -->', e = '<!-- results-table:end -->';
  const i = text.indexOf(b), k = text.indexOf(e);
  if (i < 0 || k < 0 || k < i) { console.error(`no results-table markers in ${doc}`); process.exit(65); }
  fs.writeFileSync(doc, `${text.slice(0, i + b.length)}\n${table}\n${text.slice(k)}`);
  console.log(`updated ${doc}`);
} else console.log(table);
