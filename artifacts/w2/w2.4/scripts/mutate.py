"""Applies ONE mutant (one or more textual replacements) to the source, runs the named check, restores every file, and writes a log whose first line is `git rev-parse HEAD`,
whose second line is `git status --porcelain` (untracked files included) and whose third is the command. The tree must be CLEAN before the mutant is applied, so the sha names
exactly the code that was mutated. The only paths allowed to differ are the evidence output directory itself (artifacts/w2/w2.4/final), which the evidence scripts fill as they go.

usage: mutate.py <repo-relative file> <needle> <replacement> <out file> <description> <runner: dotnet|e2e> [filter] [--also <file> <needle> <replacement>]...
  dotnet  dotnet test tests/Portico.Api.Tests --filter "<filter>"
  e2e     artifacts/w2/w2.2/round3/scripts/run.sh <spec> -g "<filter>"   (serves the mutated code through W6's bin/serve-app.sh; see that script's env)
  --also  a further replacement in another file (or the same one) for a COMBINED mutant; every needle must be found exactly once.
  --equivalent <reason>  the mutant is claimed to change nothing a caller can observe: if it SURVIVES the verdict reads EQUIVALENT (with the reason), if it is killed it is still KILLED.
Verdicts: KILLED (at least one test is NAMED as failing, and the log lists them), SURVIVED (everything passed), EQUIVALENT (survived, and claimed so with a reason), INFRA (the mutant
did not build, the filter matched no test, the containers did not start, or the run failed WITHOUT any failing test named: says nothing either way).
Run from anywhere inside the repository; needs PGHOST/PGPORT/PGUSER/PGPASSWORD for the e2e runner and the dotnet tests' own Testcontainers for dotnet."""
import os, re, signal, subprocess, sys, tempfile

# A mutant run that does not finish is a FAILED run, never a kill: a mutant that removes a time bound can make the very test that guards it wait forever (the 23-hour hang of the
# first final run was exactly that). The command runs in its own process group; past MUTATE_TIMEOUT seconds (default 1500) the whole group is killed and the verdict is INFRA.
TIMEOUT = int(os.environ.get('MUTATE_TIMEOUT', '1500'))
class Result:
    def __init__(self, stdout, returncode, timed_out): self.stdout, self.stderr, self.returncode, self.timed_out = stdout, '', returncode, timed_out
def run_limited(cmd, cwd):
    with tempfile.TemporaryFile('w+') as sink:
        p = subprocess.Popen(cmd, stdout=sink, stderr=subprocess.STDOUT, text=True, cwd=cwd, start_new_session=True)
        timed_out = False
        try: p.wait(timeout=TIMEOUT)
        except subprocess.TimeoutExpired:
            timed_out = True
            for sig in (signal.SIGTERM, signal.SIGKILL):
                try: os.killpg(p.pid, sig)
                except ProcessLookupError: break
                try: p.wait(timeout=10); break
                except subprocess.TimeoutExpired: pass
        sink.seek(0)
        return Result(sink.read(), p.returncode, timed_out)

root = subprocess.run(['git', 'rev-parse', '--show-toplevel'], capture_output=True, text=True).stdout.strip() + '/'
args = sys.argv[1:]
equivalent = None
if '--equivalent' in args:
    i = args.index('--equivalent')
    equivalent = args[i + 1]
    del args[i:i + 2]
extra = []
while '--also' in args:
    i = args.index('--also')
    extra.append(tuple(args[i + 1:i + 4]))
    del args[i:i + 4]
rel, needle, repl, out, desc, runner = args[:6]
flt = args[6] if len(args) > 6 else ''
edits = [(rel, needle, repl)] + extra

originals = {}
for f, n, _ in edits:
    originals.setdefault(f, open(root + f).read())
    assert originals[f].count(n) == 1, ('needle found %d times in %s: %s' % (originals[f].count(n), f, n[:80]))
if os.environ.get('MUTATE_CHECK_NEEDLES'):        # a dry run: every needle is found exactly once, nothing is applied or run
    print('needles ok', desc)
    sys.exit(0)

tree = subprocess.run(['git', 'status', '--porcelain', '--untracked-files=normal', '--', '.', ':(exclude)artifacts/w2/w2.4/final'], capture_output=True, text=True, cwd=root).stdout.strip()
assert not tree, 'the tree is not clean, so the HEAD stamp would not name what was mutated:\n' + tree
head = subprocess.run(['git', 'rev-parse', 'HEAD'], capture_output=True, text=True, cwd=root).stdout.strip()

if runner == 'dotnet':
    cmd = ['dotnet', 'test', root + 'tests/Portico.Api.Tests', '--filter', flt]
    cmdline = 'dotnet test tests/Portico.Api.Tests --filter "%s"' % flt
else:
    spec = os.environ.get('SPEC', 'request-limits.spec.ts')
    cmd = [root + 'artifacts/w2/w2.2/round3/scripts/run.sh', spec] + (['-g', flt] if flt else [])
    cmdline = 'artifacts/w2/w2.2/round3/scripts/run.sh %s%s  (the served app is rebuilt with the mutant)' % (spec, (' -g "%s"' % flt) if flt else '')
log = [head, 'git status --porcelain (untracked files included, the output directory excluded): clean', 'command: ' + cmdline, 'mutant: ' + desc,
       'files: ' + ', '.join(sorted(originals)), '']
verdict = 'INFRA'
try:
    mutated = dict(originals)
    for f, n, r in edits:
        mutated[f] = mutated[f].replace(n, r, 1)
    for f, text in mutated.items():
        open(root + f, 'w').write(text)
    log += ['--- patch ---', subprocess.run(['git', 'diff', '--'] + sorted(originals), capture_output=True, text=True, cwd=root).stdout, '--- result ---']
    INFRA_MARKS = ('ResourceReaperException', 'Cannot connect to the Docker', 'Docker API responded with status code')
    for attempt in (1, 2):
        r = run_limited(cmd, root)
        if r.timed_out: break
        text = r.stdout + '\n' + r.stderr
        if not any(m in text for m in INFRA_MARKS): break
        # The test containers could not be started: no test of ours ran, so this says nothing about the mutant (a run of tests that ALL fail for that reason must never read as KILLED).
        log += ['(attempt %d: the Testcontainers/Docker infrastructure failed, not a test: %s)' % (attempt, next(m for m in INFRA_MARKS if m in text))]
    keep = [l.rstrip()[:260] for l in text.splitlines()
            if l.strip().startswith(('✓', '✘', 'Failed ', '  Failed', 'Passed!', 'Failed!', 'COUNT PROBE', 'count probe')) or 'passed' in l or ' failed' in l or 'error CS' in l or 'No test matches' in l]
    log += keep or ['(no result lines: %s)' % (r.stdout[-300:] + r.stderr[-300:])]
    if r.timed_out:
        verdict = 'INFRA (TIMED OUT after %ds: the run hung and was killed; a hang is a failure, not a kill)' % TIMEOUT
    elif any(m in text for m in INFRA_MARKS):
        verdict = 'INFRA (Docker/Testcontainers failed twice)'
    elif 'error CS' in text or 'Build FAILED' in text or 'No test matches' in text or 'No test is available' in text:
        verdict = 'INFRA (the mutant did not build, or the filter matched no test)'
    else:
        # A mutant is KILLED only when a test is NAMED as failing: a run that exits non-zero for any other reason (a crash, a timeout, a missing tool) proves nothing about the tests.
        named = [l.strip()[:200] for l in text.splitlines() if re.match(r'^\s*Failed\s+[\w.]+\.[\w.`]+', l) or re.match(r'^\s*✘', l)]
        if named:
            verdict = 'KILLED'
            log += ['', 'failing tests named: %d' % len(named)] + ['  ' + n for n in named[:8]]
        elif r.returncode != 0:
            verdict = 'INFRA (the run failed, but no failing test is named)'
        else:
            verdict = 'EQUIVALENT (%s)' % equivalent if equivalent else 'SURVIVED'
finally:
    for f, text in originals.items():
        open(root + f, 'w').write(text)
after = subprocess.run(['git', 'status', '--porcelain', '--untracked-files=normal', '--', '.', ':(exclude)artifacts/w2/w2.4/final'], capture_output=True, text=True, cwd=root).stdout.strip()
log += ['', 'verdict: ' + verdict, 'tree after the restore: ' + (after.replace('\n', ' | ') or 'clean')]
dest = out if os.path.isabs(out) else root + out
os.makedirs(os.path.dirname(dest), exist_ok=True)
open(dest, 'w').write('\n'.join(log) + '\n')
print(verdict, desc)
