#!/usr/bin/env python3
"""Regenerates the API mutant patches in this directory from the CURRENT source (run from the repository root, tree clean):

    python3 artifacts/w5/round3/api-mutants/make-patches.py

Each mutant is one small text change to one file under src/. The patch (a `git diff`), its sha256 and the NAME OF THE TEST THAT MUST FAIL are
written to mutants.tsv; ../run-api-mutants.sh then applies each patch, runs the export API tests and requires the named test to fail.
The patches are the committed record; this script only exists so they can be regenerated when the source they patch changes."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w5/round3/api-mutants'
EP = 'src/Portico.Api/Features/Staff/StaffExportsEndpoints.cs'
SO = 'src/Portico.Api/Infrastructure/Http/SameOrigin.cs'
ST = 'src/Portico.Api/Infrastructure/Export/IExportStore.cs'


def sub(old, new):
    def f(s):
        assert old in s, 'missing: ' + old[:80]
        return s.replace(old, new, 1)
    return f


# name, file, the change, the test whose failure kills it
MUTANTS = [
    ('busy-mapping-removed', EP, sub('        "export_busy" => ApiErrors.TemporarilyUnavailable(ctx),\n', ''),
     'export_busy_the_database_asking_the_caller_to_retry_is_a_503'),
    ('unreadable-file-not-caught', EP, sub('catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)', 'catch (Exception ex) when (ex is IOException)'),
     'A_file_the_service_cannot_read_is_a_503'),
    ('failed-audit-not-throttled', EP, sub('await AuditRefusalAsync(db, audit, session, "export.download_failed", jobId, reason, ct);',
                                          'await audit.WriteAsync("export.download_failed", "export_job", jobId, after: new { reason }, ct: ct);'),
     'A_missing_files_503_carries_Retry_After_and_repeating_it'),
    ('503-without-retry-after', EP, sub('return ApiErrors.TemporarilyUnavailable(ctx, "This export cannot be read right now. Try again in a moment.", 5);',
                                       'return ApiErrors.Of(StatusCodes.Status503ServiceUnavailable, "temporarily_unavailable", "This export cannot be read right now. Try again in a moment.");'),
     'A_missing_files_503_carries_Retry_After_and_repeating_it'),
    ('prefetch-allowed', SO, sub('IsAccepted(ctx.HttpContext.Request) && !IsPrefetch(ctx.HttpContext.Request) ?', 'IsAccepted(ctx.HttpContext.Request) ?'),
     'A_prefetch_is_refused_on_the_counted_routes'),
    ('trailing-slash-kept', ST, sub('Path.TrimEndingDirectorySeparator(Path.GetFullPath(', '(Path.GetFullPath('),
     'A_storage_path_written_with_a_trailing_slash_opens_files'),
    ('retry-after-from-detail-only', EP, sub('long.TryParse(ex.Hint ?? ex.Detail, out var seconds)', 'long.TryParse(ex.Detail, out var seconds)'),
     'The_429_Retry_After_is_the_seconds_until_the_job_that_must_leave_the_window_does'),
    ('status-window-is-two-hours', EP, sub("completed_at + interval '1 hour' end as expires_at", "completed_at + interval '2 hours' end as expires_at"),
     'The_status_expiry_and_the_410_boundary_are_the_same_hour'),
]

rows = []
for i, (name, path, change, killer) in enumerate(MUTANTS, 1):
    original = open(path).read()
    open(path, 'w').write(change(original))
    diff = subprocess.run(['git', 'diff', '--', path], capture_output=True, text=True, check=True).stdout
    open(path, 'w').write(original)
    assert diff.strip(), name
    patch = '%02d-%s.patch' % (i, name)
    open(os.path.join(HERE, patch), 'w').write(diff)
    rows.append((name, patch, killer, hashlib.sha256(diff.encode()).hexdigest()))

with open(os.path.join(HERE, 'mutants.tsv'), 'w') as f:
    f.write('# name<TAB>patch<TAB>a substring of the test that must fail<TAB>sha256 of the patch. Run by ../run-api-mutants.sh over the HEAD the patches were made against.\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print(len(rows), 'patches')
