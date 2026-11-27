#!/usr/bin/env node
// A dress rehearsal of .github/workflows/portico-tests.yml on this machine: every job, in the workflow's order, its `run:` steps executed VERBATIM, on an Ubuntu 24.04 container with a
// non-root `runner` user (bin/ci-rehearsal.Dockerfile), against a postgres:16 service container the job reaches on localhost:5432 (it shares the service's network namespace, as a
// GitHub service port does), from a fresh `git archive HEAD` (so a file you forgot to commit is missing here as it would be there), with TZ=UTC and Node 24.
//   node bin/ci-rehearsal.mjs [--logs DIR] [--jobs harness,dotnet,...] [--event pull_request|push|schedule] [--image TAG] [--ref REV] [--workflow FILE]
//        [--cpus N] [--memory SIZE] [--cold] [--no-ipv6] [--mangle-hosts] [--until STEP] [--prune]
//   default jobs: every job of the workflow (Object.keys(wf.jobs)) minus the excluded list, which is PRINTED (ledger-red is excluded unless --event schedule: it is the nightly, not a required check)
// One log per job in DIR (default artifacts/w6/ci-rehearsal), each starting with `git rev-parse HEAD`. It never reports green without running a job:
//   exit 0 only when at least one job ran, every requested job ran (none skipped), every job that ran succeeded, and none was cut short (--until gives PARTIAL, exits 1, and needs an explicit --logs).
//   An unknown job id is refused (exit 64). A job whose `needs:` was not run is logged `needs.<job>: ASSUMED success (not run)`.
//   --cold: no cache volumes (npm, nuget, playwright browsers): every download happens, as on a runner with a cold cache. Without it the volumes are WARM.
//   --workflow FILE: use this workflow file instead of the one in REV (for a doctored workflow in a negative control); the log says so and carries its sha256.
// Containers it starts are named portico-w6ci-* and run with --rm; it removes only those, and its named volumes (npm, nuget, playwright caches) with --prune.
// What it does NOT reproduce (docs/CI-REHEARSAL.md): the runner's CPU and RAM, x86-64 vs this machine's architecture, the GitHub-hosted network, actions/* semantics beyond the
// five used here (checkout, setup-node, setup-dotnet, upload-artifact), and `$GITHUB_STEP_SUMMARY` rendering.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const ROOT = path.resolve(path.dirname(new URL(import.meta.url).pathname), '..');
const YAML = createRequire(path.join(ROOT, 'tests', 'package.json'))('yaml');
const args = process.argv.slice(2);
const opt = (name, dflt) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : dflt; };
const DEFAULT_LOGS = path.join(ROOT, 'artifacts/w6/ci-rehearsal');
const LOGS = path.resolve(opt('--logs', DEFAULT_LOGS));
const IMAGE = opt('--image', 'portico-ci-base:w6');
const EVENT = opt('--event', 'pull_request');
const FULL = fs.mkdtempSync(path.join(os.tmpdir(), 'ci-rehearsal-'));        // full step output, for the person debugging; the committed logs carry the tail
const die = (code, msg) => { console.error(`ci-rehearsal: ${msg}`); process.exit(code); };

const sh = (cmd, a, o = {}) => spawnSync(cmd, a, { encoding: 'utf8', maxBuffer: 1 << 28, ...o });
const git = (...a) => sh('git', ['-C', ROOT, ...a]).stdout.trim();
const REF = opt('--ref', 'HEAD');                                             // what is tested: HEAD by default, or any branch/sha of this repository (its own workflow file is used)
const CPUS = opt('--cpus', ''), MEMORY = opt('--memory', '');
const NO_IPV6 = args.includes('--no-ipv6');
const MANGLE_HOSTS = args.includes('--mangle-hosts');                        // /etc/hosts without a final newline, before the job starts
const UNTIL = opt('--until', '');                                             // stop after the step whose name contains this: the job is PARTIAL, never success
const COLD = args.includes('--cold');
const WORKFLOW_FILE = opt('--workflow', '');
const HEAD = git('rev-parse', REF);                                           // the stamp of every log is the sha of the tree that was tested
if (!/^[0-9a-f]{40}$/.test(HEAD)) die(64, `cannot resolve --ref ${REF}`);
// Evidence files under artifacts/ change while the rehearsal runs (the logs it writes), and the archive of HEAD does not include them: only OTHER uncommitted changes are worth a warning.
const dirty = REF === 'HEAD' ? git('status', '--porcelain', '--', '.', ':!artifacts').trim() : '';
if (dirty) console.error('WARNING: uncommitted changes are NOT part of the rehearsal (it runs a git archive of HEAD):\n' + dirty);

const WS = '/home/runner/work/portico/portico', TMP = '/home/runner/work/_temp';
const wfText = WORKFLOW_FILE ? fs.readFileSync(WORKFLOW_FILE, 'utf8') : git('show', `${HEAD}:.github/workflows/portico-tests.yml`);
const wf = YAML.parse(wfText);
const WF_SHA = createHash('sha256').update(wfText).digest('hex').slice(0, 16);
// ---- which jobs: derived from the workflow, minus an explicit, printed exclusion; an unknown id is refused; nothing runs until the list is valid
const ALL_JOBS = Object.keys(wf.jobs);
const EXCLUDED = opt('--jobs', '') ? [] : (EVENT === 'schedule' ? [] : ['ledger-red']);
const WANT = opt('--jobs', '') ? opt('--jobs', '').split(',').filter(Boolean) : ALL_JOBS.filter((j) => !EXCLUDED.includes(j));
for (const j of WANT) if (!ALL_JOBS.includes(j)) die(64, `unknown job id "${j}"; the workflow has: ${ALL_JOBS.join(', ')}`);
if (WANT.length === 0) die(64, 'no jobs to run');
if (args.includes('--list')) {   // prints what WOULD run (derived from the workflow) and runs nothing: evidence for the default list, never a "green"
  console.log(`workflow jobs: ${ALL_JOBS.join(' ')}\nwould run: ${WANT.join(' ')}\nexcluded by default: ${EXCLUDED.length ? EXCLUDED.join(' ') : '(none)'}\n(--list ran no job)`);
  process.exit(0);
}
if (UNTIL && LOGS === DEFAULT_LOGS) die(64, '--until stops a job early, so its logs are PARTIAL evidence and must not land in the default logs directory: give an explicit --logs');
console.log(`ci-rehearsal: jobs ${WANT.join(' ')}; excluded by default: ${EXCLUDED.length ? EXCLUDED.join(' ') : '(none)'}; event ${EVENT}${COLD ? '; COLD caches' : '; warm caches'}`);
fs.mkdirSync(LOGS, { recursive: true });
const wfDefaultWd = wf.defaults?.run?.['working-directory'] ?? '.';
const started = [];                                                           // names of containers this run created
const rm = (name) => sh('docker', ['rm', '-f', name]);
const cleanup = () => { for (const n of started.splice(0)) rm(n); };
process.on('exit', cleanup); process.on('SIGINT', () => process.exit(130)); process.on('SIGTERM', () => process.exit(143));

// ---- expressions: the few GitHub uses in this workflow
function makeCtx(state) {
  return { inputs: { strict: false, ledger_red: false }, github: { event_name: EVENT }, runner: { temp: TMP }, env: {},
    success: () => !state.failed, failure: () => state.failed, always: () => true, join: (a, s) => a.join(s), __needsResults: state.needsResults ?? [] };
}
const js = (expr, ctx) => new Function('ctx', `with (ctx) { return (${expr.replace(/needs\.\*\.result/g, '__needsResults')}); }`)(ctx);
const interpolate = (s, ctx) => String(s).replace(/\$\{\{([\s\S]*?)\}\}/g, (_, e) => { const v = js(e, ctx); return v == null ? '' : String(v); });
const truthy = (cond, ctx) => (cond === undefined ? ctx.success() : !!js(String(cond).replace(/^\$\{\{([\s\S]*)\}\}$/, '$1'), ctx));

// ---- containers
function dockerRun(name, extra, image, cmd = []) {
  rm(name);
  const r = sh('docker', ['run', '-d', '--rm', '--name', name, ...extra, image, ...cmd]);
  if (r.status !== 0) throw new Error(`docker run ${name}: ${r.stderr}`);
  started.push(name);
}
function waitHealthy(name, seconds) {
  for (let i = 0; i < seconds; i += 2) {
    const s = sh('docker', ['inspect', '-f', '{{.State.Health.Status}}', name]).stdout.trim();
    if (s === 'healthy') return true;
    sh('sleep', ['2']);
  }
  return false;
}
function serviceArgs(svc) {
  const out = ['--sysctl', 'net.ipv6.conf.all.disable_ipv6=0'];            // GitHub's runners have ::1; a container netns has it only when asked
  for (const [k, v] of Object.entries(svc.env ?? {})) out.push('-e', `${k}=${v}`);
  const opts = String(svc.options ?? '').replace(/\s+/g, ' ');
  for (const m of opts.matchAll(/(--health-[a-z-]+) ("[^"]*"|\S+)/g)) out.push(m[1], m[2].replace(/^"|"$/g, ''));
  return out;
}
const exec = (ctr, wd, env, script, outFile, timeoutMs, stepPath) => {
  const f = path.join(FULL, `script-${path.basename(stepPath)}`);
  fs.writeFileSync(f, script, { mode: 0o755 });
  // A unique path per step (the job and step number), and a failed copy fails the step: a stale script from an earlier step must never run in its place.
  const cp = sh('docker', ['cp', f, `${ctr}:${stepPath}`]);
  if (cp.status !== 0) { fs.writeFileSync(outFile, `docker cp of the step script to ${stepPath} failed: ${cp.stderr}`); return { status: 125, timedOut: false }; }
  const a = ['exec', '-u', 'runner', '-w', wd];
  for (const [k, v] of Object.entries(env)) a.push('-e', `${k}=${v}`);
  a.push(ctr, 'bash', '-e', stepPath);                                       // GitHub's default shell: `bash -e {0}` (no pipefail unless a step sets it)
  const fd = fs.openSync(outFile, 'w');
  const r = spawnSync('docker', a, { stdio: ['ignore', fd, fd], timeout: timeoutMs, killSignal: 'SIGKILL' });
  fs.closeSync(fd);
  return { status: r.status ?? (r.error ? 124 : 1), timedOut: !!r.error && /ETIMEDOUT/.test(String(r.error)) };
};
const inCtr = (ctr, script) => sh('docker', ['exec', '-u', 'runner', ctr, 'bash', '-c', script]);

// ---- one job
function runJob(id, job, results) {
  const lines = []; const log = (s = '') => lines.push(s);
  const t0 = Date.now(); const limitMs = (job['timeout-minutes'] ?? 360) * 60000;
  const state = { failed: false };
  const needs = [].concat(job.needs ?? []);
  const assumed = [];
  for (const nd of needs) if (!(nd in results) && !WANT.includes(nd)) { results[nd] = 'success'; assumed.push(nd); }   // a needed job that was not asked for is ASSUMED green (a single-job run), and every log says so
  state.needsResults = needs.map((n) => results[n] ?? 'skipped');
  const ctx = makeCtx(state);
  log(HEAD);
  log(`ci-rehearsal: job ${id} (${job.name ?? id}); event ${EVENT}; workflow .github/workflows/portico-tests.yml at ${REF === 'HEAD' ? 'HEAD' : `${REF} (the line above is ${REF}'s sha; the runner script is this checkout's ${git('rev-parse', 'HEAD').slice(0, 7)})`}; image ${IMAGE}${NO_IPV6 ? '; NEGATIVE CONTROL: no ::1 in the job container' : ''}${CPUS || MEMORY ? `; job container limited to ${CPUS || 'all'} cpus, ${MEMORY || 'all'} memory` : ''}`);
  if (REF !== 'HEAD') log(`NOT PART OF THIS BRANCH: this log tests the tree and workflow of ${REF} @ ${HEAD.slice(0, 7)}, not this checkout (the runner script is this checkout's ${git('rev-parse', 'HEAD').slice(0, 7)})`);
  if (WORKFLOW_FILE) log(`WORKFLOW OVERRIDE: ${WORKFLOW_FILE} (sha256 ${WF_SHA}...), not the workflow of ${REF}`);
  for (const nd of assumed) log(`needs.${nd}: ASSUMED success (not run)`);
  const alwaysRun = job.if !== undefined && /always\(\)/.test(String(job.if));
  if (needs.some((n) => results[n] !== 'success') && !alwaysRun) {
    log(`SKIPPED: needs ${needs.map((n) => `${n}=${results[n] ?? 'skipped'}`).join(', ')}`);
    log(`JOB ${id}: skipped`); return finish(id, lines, 'skipped');
  }
  ctx.state = state;
  if (job.if !== undefined && !truthy(job.if, ctx)) { log(`SKIPPED: if: ${job.if} is false for event ${EVENT}`); log(`JOB ${id}: skipped`); return finish(id, lines, 'skipped'); }

  const ctr = `portico-w6ci-${id}`; const svcName = `${ctr}-pg`;
  const svc = job.services?.postgres;
  try {
    const net = [];
    if (svc) {
      dockerRun(svcName, serviceArgs(svc), svc.image);
      if (!waitHealthy(svcName, 120)) throw new Error('the postgres service did not become healthy in 120 s');
      net.push('--network', `container:${svcName}`);
      log(`service: ${svc.image} (${svcName}), reached on localhost:5432 from the job container (shared network namespace), ::1 enabled`);
    }
    // Warm: named volumes keep the npm, NuGet and Playwright downloads between runs. --cold: none, so every download happens (a runner whose cache is empty).
    const mounts = COLD ? [] : ['-v', 'portico-w6ci-npm:/home/runner/.npm', '-v', 'portico-w6ci-nuget:/home/runner/.nuget', '-v', 'portico-w6ci-pw:/home/runner/.cache'];
    log(COLD ? 'caches: COLD (no cache volumes)' : 'caches: WARM (npm, NuGet and Playwright volumes carried over from earlier runs)');
    // The runner (a VM) has the IPv6 loopback; a container's loopback has it only when asked. A job with a service shares the service's namespace (set above).
    const extra = svc ? [] : ['--sysctl', `net.ipv6.conf.all.disable_ipv6=${NO_IPV6 ? 1 : 0}`];
    // A private repository's runner has 2 vCPU and 7 GB (public: 4 vCPU, 16 GB): `--cpus 2 --memory 7g` holds the JOB container to that. (Testcontainers' sibling containers and the
    // service container are not limited: they are separate containers on this Docker VM.)
    if (CPUS) extra.push('--cpus', CPUS); if (MEMORY) extra.push('--memory', MEMORY);
    if (id === 'dotnet') extra.push('-v', '/var/run/docker.sock:/var/run/docker.sock', '--group-add', '0', '-e', 'TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal');   // Testcontainers (rehearsal-only env)
    dockerRun(ctr, [...net, ...mounts, ...extra, '--entrypoint', 'sleep'], IMAGE, ['infinity']);
    // Cold mode has no cache volumes, so the home directories start empty (and root-owned if Docker made them): make them the runner's.
    inCtr(ctr, `mkdir -p ${WS} ${TMP}`); sh('docker', ['exec', '-u', 'root', ctr, 'bash', '-c', 'mkdir -p /home/runner/.npm /home/runner/.nuget /home/runner/.cache && chown runner:runner /home/runner/.npm /home/runner/.nuget /home/runner/.cache']);
    const info = inCtr(ctr, `. /etc/os-release; echo "$PRETTY_NAME, $(uname -m), TZ=$(date +%Z)"; echo "node $(node -v), npm $(npm -v), dotnet $(dotnet --version), $(psql --version), bash $BASH_VERSION, user $(id -un) (uid $(id -u))"; echo "::1 on lo: $(ip -6 addr show lo 2>/dev/null | grep -c 'inet6 ::1')"`).stdout;
    log(info.trim());
    log(`job timeout: ${job['timeout-minutes']} min`);

    const jobEnv = {}; const ghEnv = `${TMP}/_github_env`, ghSummary = `${TMP}/_github_step_summary`;
    const baseEnv = { HOME: '/home/runner', CI: 'true', GITHUB_ACTIONS: 'true', RUNNER_OS: 'Linux', RUNNER_TEMP: TMP, GITHUB_WORKSPACE: WS, GITHUB_ENV: ghEnv, GITHUB_STEP_SUMMARY: ghSummary,
      GITHUB_EVENT_NAME: EVENT, GITHUB_SHA: HEAD, GITHUB_REF: 'refs/heads/rehearsal', GITHUB_REPOSITORY: 'local/portico', TZ: 'UTC', LANG: 'C.UTF-8' };
    for (const [k, v] of Object.entries(job.env ?? {})) jobEnv[k] = interpolate(v, ctx);
    let n = 0;
    if (MANGLE_HOSTS) {   // the runner-images #12192 / #15347 shape: /etc/hosts WITHOUT a final newline
      sh('docker', ['exec', '-u', 'root', ctr, 'bash', '-c', 'printf "%s" "$(cat /etc/hosts)" > /tmp/h && cat /tmp/h > /etc/hosts']);
      log(`/etc/hosts made to end without a newline: last bytes ${JSON.stringify(inCtr(ctr, 'tail -c 30 /etc/hosts').stdout)}`);
    }
    for (const step of job.steps) {
      const nameOf = (s) => s.name ?? s.uses ?? String(s.run).split('\n')[0].slice(0, 70);
      if (UNTIL && n > 0 && nameOf(job.steps[n - 1]).includes(UNTIL)) {   // --until <name>: stop after the step whose name contains it. The job is PARTIAL, not success.
        const g = inCtr(ctr, 'getent ahostsv4 lakeforest.localhost othercity.localhost | awk \'{print $1, $NF}\' | sort -u; tail -n 3 /etc/hosts | cat -A');
        log(`\n### (rehearsal) stopped after "${UNTIL}"; what the tenant hosts resolve to (IPv4) and the end of /etc/hosts:\n${g.stdout.trim()}`);
        state.partial = `stopped after step ${n} "${UNTIL}"`;
        break;
      }
      n++; const name = step.name ?? step.uses ?? String(step.run).split('\n')[0].slice(0, 70);
      const stepCtx = makeCtx(state); stepCtx.__needsResults = state.needsResults;
      if (!truthy(step.if, stepCtx)) { log(`\n### [${n}] ${name}\nskipped (if: ${step.if ?? 'success()'}, job ${state.failed ? 'has failed' : 'ok'})`); continue; }
      const t1 = Date.now(); const remaining = limitMs - (t1 - t0);
      log(`\n### [${n}] ${name}`);
      const out = path.join(FULL, `${id}-${n}.txt`);
      let status = 0, timedOut = false;
      if (step.uses) {
        const u = step.uses.split('@')[0];
        if (u === 'actions/checkout') {
          // A real repository, as actions/checkout leaves one (tests/lib/workflow-calls.ts runs `git ls-files`): the tracked files of HEAD, committed once. Untracked and ignored
          // files of this working tree are absent, so a file that was never committed is missing here as it would be on the runner.
          const r = sh('bash', ['-c', `git -C '${ROOT}' archive ${HEAD} | docker exec -i -u runner ${ctr} tar -x -C ${WS} && docker exec -u runner -w ${WS} ${ctr} bash -c "git init -q && git add -A && git -c user.name=rehearsal -c user.email=rehearsal@localhost commit -qm 'checkout of ${HEAD}'"`]);
          status = r.status; fs.writeFileSync(out, r.stderr);
          log(`uses ${step.uses}: a fresh checkout of ${HEAD.slice(0, 7)} (the tracked files of HEAD in a new git repository)`);
        } else if (u === 'actions/setup-node') {
          const want = String(step.with?.['node-version']); const v = inCtr(ctr, 'node -v').stdout.trim();
          status = v.startsWith(`v${want}.`) ? 0 : 1; log(`uses ${step.uses}: node ${want} -> ${v}${status ? ' MISMATCH' : ''}`);
        } else if (u === 'actions/setup-dotnet') {
          const r = inCtr(ctr, `cd ${WS} && dotnet --version 2>&1`); status = r.status; log(`uses ${step.uses}: global.json -> dotnet ${r.stdout.trim()}`);
        } else if (u === 'actions/upload-artifact') {
          log(`uses ${step.uses}: not uploaded here (artifact ${step.with?.name}, path ${interpolate(step.with?.path ?? '', stepCtx)})`);
        } else { status = 1; log(`uses ${step.uses}: NOT SUPPORTED by the rehearsal runner`); }
      } else {
        const wd = path.posix.join(WS, step['working-directory'] ?? job.defaults?.run?.['working-directory'] ?? wfDefaultWd);
        const env = { ...baseEnv, ...jobEnv }; for (const [k, v] of Object.entries(step.env ?? {})) env[k] = interpolate(v, stepCtx);
        const script = interpolate(step.run, stepCtx);
        if (/sudo/.test(script)) log('(runs with real sudo, as on the runner)');
        ({ status, timedOut } = exec(ctr, wd, env, script, out, remaining, `/tmp/step-${id}-${n}.sh`));
        const ge = inCtr(ctr, `cat ${ghEnv} 2>/dev/null; : > ${ghEnv}`).stdout;
        for (const l of ge.split('\n')) { const m = l.match(/^([A-Za-z_][A-Za-z0-9_]*)=(.*)$/); if (m) jobEnv[m[1]] = m[2]; }
        const body = fs.existsSync(out) ? fs.readFileSync(out, 'utf8').replace(/\x1b\[[0-9;]*[A-Za-z]/g, '').split('\n') : [];
        const keep = status === 0 ? 12 : 90;
        if (body.length > keep) log(`... (${body.length - keep} earlier lines in the full output)`);
        for (const l of body.slice(-keep)) log(l.slice(0, 260));
      }
      const secs = Math.round((Date.now() - t1) / 1000);
      log(`-> exit ${status}${timedOut ? ' (JOB TIMEOUT)' : ''}, ${secs} s${step['continue-on-error'] ? ' (continue-on-error)' : ''}`);
      if (status !== 0 && !step['continue-on-error']) state.failed = true;
      if (timedOut) break;
    }
  } catch (e) { log(`RUNNER ERROR: ${e.message}`); state.failed = true; }
  const secs = Math.round((Date.now() - t0) / 1000);
  for (const nme of [ctr, svcName]) { sh('docker', ['stop', '-t', '2', nme]); started.splice(started.indexOf(nme) >>> 0, 1); }
  const res = state.failed ? 'failure' : state.partial ? 'partial' : 'success';
  const tail = assumed.length ? `; needs ASSUMED success (not run): ${assumed.join(', ')}` : '';
  log(`\nJOB ${id}: ${res === 'partial' ? `PARTIAL (${state.partial}; the job was NOT run to its end)` : res} (${secs} s of the workflow's ${job['timeout-minutes'] ?? '-'} min limit)${tail}`);
  return finish(id, lines, res);
}
function finish(id, lines, res) { fs.writeFileSync(path.join(LOGS, `${id}.txt`), lines.join('\n') + '\n'); console.log(`${id}: ${res}`); return res; }

const results = {};
for (const id of ALL_JOBS) {
  if (!WANT.includes(id)) continue;
  results[id] = runJob(id, wf.jobs[id], results);
}
cleanup();
if (args.includes('--prune')) for (const v of ['npm', 'nuget', 'pw']) sh('docker', ['volume', 'rm', `portico-w6ci-${v}`]);
console.log(Object.entries(results).map(([k, v]) => `${k}=${v}`).join(' '));
// Green means: at least one job ran, every requested job ran (none skipped), every job that ran succeeded, none was cut short.
const ran = Object.values(results).filter((r) => r !== 'skipped');
const notGreen = Object.entries(results).filter(([, r]) => r !== 'success');
if (ran.length === 0) { console.error('ci-rehearsal: NOT GREEN: no job ran'); process.exit(1); }
if (notGreen.length) { console.error(`ci-rehearsal: NOT GREEN: ${notGreen.map(([k, v]) => `${k}=${v}`).join(', ')}`); process.exit(1); }
process.exit(0);
