"""Applies ONE mutant to a source file, runs the named check, restores the file, and writes a log whose first line is `git rev-parse HEAD` (the tree must be CLEAN
before the mutant is applied, so the sha names exactly the code that was mutated) and whose second line is the command.

usage: mutate.py <repo-relative file> <needle> <replacement> <out file> <description> <runner: dotnet|e2e> [filter]
  dotnet  dotnet test tests/Portico.Api.Tests --filter "<filter>"
  e2e     artifacts/w2/w2.2/round3/scripts/run.sh <spec> -g "<filter>"   (serves the mutated code through W6's bin/serve-app.sh; see that script's env)
Run from anywhere inside the repository; needs PGHOST/PGPORT/PGUSER/PGPASSWORD for the e2e runner and the dotnet tests' own Testcontainers for dotnet."""
import os, subprocess, sys

root = subprocess.run(['git', 'rev-parse', '--show-toplevel'], capture_output=True, text=True).stdout.strip() + '/'
rel, needle, repl, out, desc, runner = sys.argv[1:7]
flt = sys.argv[7] if len(sys.argv) > 7 else ''
f = root + rel
dirty = subprocess.run(['git', 'status', '--porcelain', '--untracked-files=no'], capture_output=True, text=True, cwd=root).stdout.strip()
assert not dirty, 'the tree is not clean, so the HEAD stamp would not name what was mutated:\n' + dirty
orig = open(f).read()
assert orig.count(needle) == 1, ('needle found %d times' % orig.count(needle))
head = subprocess.run(['git', 'rev-parse', 'HEAD'], capture_output=True, text=True, cwd=root).stdout.strip()
if runner == 'dotnet':
    cmd = ['dotnet', 'test', root + 'tests/Portico.Api.Tests', '--filter', flt]
    cmdline = 'dotnet test tests/Portico.Api.Tests --filter "%s"' % flt
else:
    spec = os.environ.get('SPEC', 'request-limits.spec.ts')
    cmd = [root + 'artifacts/w2/w2.2/round3/scripts/run.sh', spec] + (['-g', flt] if flt else [])
    cmdline = 'artifacts/w2/w2.2/round3/scripts/run.sh %s%s  (the served app is rebuilt with the mutant)' % (spec, (' -g "%s"' % flt) if flt else '')
log = [head, 'command: ' + cmdline, 'mutant: ' + desc, 'file: ' + rel, '']
try:
    open(f, 'w').write(orig.replace(needle, repl, 1))
    log += ['--- patch ---', subprocess.run(['git', 'diff', '--', rel], capture_output=True, text=True, cwd=root).stdout, '--- result ---']
    r = subprocess.run(cmd, capture_output=True, text=True, cwd=root)
    keep = [l.rstrip()[:260] for l in r.stdout.splitlines() + r.stderr.splitlines()
            if l.strip().startswith(('✓', '✘', 'Failed ', '  Failed', 'Passed!', 'Failed!', 'COUNT PROBE', 'count probe')) or 'passed' in l or ' failed' in l or 'error CS' in l]
    log += keep or ['(no result lines: %s)' % (r.stdout[-300:] + r.stderr[-300:])]
    verdict = 'KILLED' if (r.returncode != 0 or any(l.strip().startswith(('✘', 'Failed')) for l in keep)) else 'SURVIVED'
finally:
    open(f, 'w').write(orig)
log += ['', 'verdict: ' + verdict]
os.makedirs(os.path.dirname(root + out), exist_ok=True)
open(root + out, 'w').write('\n'.join(log) + '\n')
print(verdict, desc)
