#!/usr/bin/env python3
"""Adds the W5.5 application mutants (items 2 and 3 of docs/reviews/closure-28nov.md) to artifacts/w5/w5.2/app-mutants/: one patch per mutant, and a row for each in
mutants.tsv (name, patch, a substring of the test that must fail, sha256 of the patch). Run from the repository root with a clean tree:

    python3 artifacts/w5/w5.5/make-app-mutants.py

../w5.2/run-app-mutants.sh applies each patch to HEAD, builds, runs the export tests and requires the NAMED test among the failures. A mutant is one small text change to one file.
The change is computed BEFORE the file is opened for writing and the file is put back in a finally: a change that does not apply must never leave a file empty or mutated."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w5/w5.2/app-mutants'
PURGER = 'src/Portico.Api/Features/Exports/ExportPurger.cs'
SCRIPT = 'bin/write-export-root-marker.sh'
MIGRATION = 'db/migrations/013_export_worker.sql'


def sub(old, new):
    def f(s):
        assert s.count(old) == 1, 'expected exactly one occurrence of: ' + old[:90]
        return s.replace(old, new)
    return f


def first_after(marker, old, new):
    """old -> new in the FIRST occurrence after `marker` (the text of one function), where the same text occurs in others too."""
    def f(s):
        i = s.index(marker)
        j = s.index(old, i)
        return s[:j] + new + s[j + len(old):]
    return f


def both(*changes):
    def f(s):
        for c in changes:
            s = c(s)
        return s
    return f


LOG_TEST = 'A_pass_that_refused_something_is_a_Warning_one_that_only_deleted_is_Information_and_an_idle_one_says_nothing'
M = [
    ('retention-refusal-logged-as-information', PURGER,
     sub('log.LogWarning(\n                "Export retention pass: {Refused} REFUSED', 'log.LogInformation(\n                "Export retention pass: {Refused} REFUSED'),
     LOG_TEST),
    ('retention-warning-does-not-name-the-script', PURGER,
     sub('run bin/write-export-root-marker.sh <storage root> once ', 'run the marker step <storage root> once '),
     LOG_TEST),
    ('marker-script-overwrites-a-marker', SCRIPT,
     sub('if [[ -e "$marker" ]]; then\n  echo "already present: $marker (left as it is)"\n  exit 0\nfi\n', ''),
     'The_marker_script_is_idempotent_and_never_overwrites_a_marker_that_is_there'),
    ('marker-script-follows-a-link', SCRIPT,
     sub('[[ ! -L "$exports" ]] || refuse "$exports is a link. The store refuses a link at exports/, and so does this: nothing was written."\n', ''),
     'The_marker_script_refuses_a_missing_exports_directory_a_link_and_a_missing_argument_and_writes_nothing'),
    ('marker-script-makes-exports', SCRIPT,
     sub('[[ -d "$exports" ]]   || refuse "$exports does not exist.', '[[ -d "$exports" ]]   || mkdir -p "$exports" || refuse "$exports does not exist.'),
     'The_marker_script_refuses_a_missing_exports_directory_a_link_and_a_missing_argument_and_writes_nothing'),
    ('marker-script-world-readable', SCRIPT,
     both(sub('( umask 077; set -o noclobber', '( umask 022; set -o noclobber'), sub('chmod 600 "$marker"\n', '')),
     'The_marker_script_writes_the_marker_into_an_existing_exports_directory_and_the_sweep_then_accepts_the_volume'),
    # item 1 (the failed arm's grace). The grace is written in export_purge_candidates AND in export_purge_mark: with only the candidates copy removed the sweep is named the job, asks
    # mark, and mark's own copy refuses it, so nothing a dotnet test can see changes (a first attempt at this mutant survived for exactly that reason). Both copies go. The grace in
    # export_purge_tenants has no effect a dotnet test can see either (a tenant without a candidate is not listed): it, and each single copy, are killed by the retention SUITE
    # (db/tests/export_013_mutants.sh) once its [W] assertions exist.
    ('retention-failed-arm-without-the-grace-in-candidates-and-mark', MIGRATION,
     both(first_after('create or replace function export_purge_candidates(',
                      " and coalesce(j.lease_until, j.created_at) < now() - c_grace)", ")"),
          first_after('create or replace function export_purge_mark(',
                      " and coalesce(j.lease_until, j.created_at) < now() - c_grace)", ")")),
     'A_job_failed_as_attempts_exhausted_is_purged_only_after_the_grace_so_a_late_rename_does_not_outlive_its_purge'),
]

tsv = os.path.join(HERE, 'mutants.tsv')
existing = [l.split('\t')[0] for l in open(tsv).read().splitlines() if l and not l.startswith('#')]
number = len(existing)
rows = []
for name, path, change, killer in M:
    if name in existing:
        continue                       # added by an earlier run: the table and the patch are already committed
    number += 1
    original = open(path).read()
    mutated = change(original)
    try:
        open(path, 'w').write(mutated)
        diff = subprocess.run(['git', 'diff', '--', path], capture_output=True, text=True, check=True).stdout
    finally:
        open(path, 'w').write(original)
    assert diff.strip(), name
    patch = '%02d-%s.patch' % (number, name)
    open(os.path.join(HERE, patch), 'w').write(diff)
    rows.append('\t'.join((name, patch, killer, hashlib.sha256(diff.encode()).hexdigest())))

with open(tsv, 'a') as f:
    for r in rows:
        f.write(r + '\n')
print(len(rows), 'mutants added')
