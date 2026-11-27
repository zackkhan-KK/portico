#!/usr/bin/env python3
"""Regenerates the gap 23 mutant patches in this directory from the CURRENT source (run from the repository root, with a clean tree):

    python3 artifacts/w5/gap23/mutants/make-patches.py

Each mutant is one small text change to one file. The patch (a `git diff`), its sha256 and the NAME OF THE TEST THAT MUST FAIL are written to mutants.tsv;
../run-mutants.sh applies each patch to HEAD, runs the export and process-identity tests and requires the named test to fail."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w5/gap23/mutants'
ID = 'src/Portico.Api/Infrastructure/Startup/ProcessIdentity.cs'
EP = 'src/Portico.Api/Features/Staff/StaffExportsEndpoints.cs'
ST = 'src/Portico.Api/Infrastructure/Export/ExportStoreStartup.cs'
OB = 'src/Portico.Api/Infrastructure/Mail/OutboxLocation.cs'
PG = 'src/Portico.Api/Program.cs'


def sub(old, new, count=1):
    def f(s):
        assert old in s, 'missing: ' + old[:90]
        return s.replace(old, new, count)
    return f


M = [
    ('root-guard-never-refuses', ID, sub('if (!local && (isPrivileged ?? (() => Environment.IsPrivilegedProcess))())', 'if (false && !local && (isPrivileged ?? (() => Environment.IsPrivilegedProcess))())   /* MUTANT */'),
     'A_process_running_as_root_refuses_to_start_outside_development_and_testing'),
    ('root-guard-allows-production', ID, sub('var local = env.IsDevelopment() || env.IsEnvironment("Testing");', 'var local = true;   // MUTANT: every environment is treated as local'),
     'A_process_running_as_root_refuses_to_start_outside_development_and_testing'),
    ('root-guard-refuses-in-development', ID, sub('var local = env.IsDevelopment() || env.IsEnvironment("Testing");', 'var local = false;   // MUTANT: development is refused too'),
     'Root_is_allowed_in_development_and_testing'),
    ('root-guard-registration-deleted', PG, sub('services.AddHostedService<Portico.Api.Infrastructure.Startup.RunAsRootGuard>();', '/* MUTANT: the registration is deleted */'),
     'The_real_Program_registers_the_root_guard'),
    ('foreign-owner-accepted', ID, sub('if (owner != euid)', 'if (false)   // MUTANT'), 'A_directory_another_account_owns_is_refused_naming_both_uids'),
    ('undetermined-owner-assumed-fine', ID, sub('if (euid is null || owner is null)', 'if (false)   // MUTANT'), 'An_owner_that_cannot_be_determined_is_refused_not_assumed'),
    ('owner-lookup-always-null', ID, sub('return StatPath(path, buffer) == 0 ? BitConverter.ToUInt32(buffer, 16) : null;', 'return null;   // MUTANT'),
     'The_real_owner_lookup_agrees_with_the_real_effective_uid'),
    ('export-store-owner-not-checked', ST, sub('Startup.UnixOwner.RequireOwnedByService(path, "Export:StoragePath");', '/* MUTANT: not checked */'),
     'The_export_store_refuses_a_storage_path_another_account_owns_BEFORE_it_touches_the_mode'),
    ('export-store-owner-checked-after-chmod', ST, sub('                Startup.UnixOwner.RequireOwnedByService(path, "Export:StoragePath");        // owned by the effective uid, compared explicitly, BEFORE any chmod\n                File.SetUnixFileMode(path, PrivateDirectory);\n',
                                                       '                File.SetUnixFileMode(path, PrivateDirectory);   // MUTANT: the chmod first\n                Startup.UnixOwner.RequireOwnedByService(path, "Export:StoragePath");\n'),
     'The_export_store_refuses_a_storage_path_another_account_owns_BEFORE_it_touches_the_mode'),
    ('outbox-owner-not-checked', OB, sub('Startup.UnixOwner.RequireOwnedByService(Directory, "Mail:OutboxPath");', '/* MUTANT: not checked */'),
     'The_mail_outbox_refuses_a_directory_another_account_owns_BEFORE_it_touches_the_mode'),
    ('role-denied-request-not-audited', EP, sub('.AddEndpointFilter(AuditRoleDenied(StaffRole.Admin, "export.request_refused", withJob: false))', ''),
     'A_viewer_and_a_reviewer_refused_on_the_export_request_are_audited'),
    ('role-denied-download-not-audited', EP, sub('.AddEndpointFilter(AuditRoleDenied(StaffRole.Admin, "export.download_refused", withJob: true))', ''),
     'A_role_denied_download_is_audited_against_the_job'),
    ('role-denied-download-job-not-named', EP, sub('Guid? job = withJob && Guid.TryParse(', 'Guid? job = false && Guid.TryParse('), 'A_role_denied_download_is_audited_against_the_job'),
    ('role-denied-audit-not-throttled', EP, sub('await AuditRefusalAsync(http.RequestServices.GetRequiredService<RequestDb>(), http.RequestServices.GetRequiredService<AuditWriter>(), session, action, job, "insufficient_role", http.RequestAborted);',
                                                'await http.RequestServices.GetRequiredService<AuditWriter>().WriteAsync(action, "export_job", job, after: new { reason = "insufficient_role" }, ct: http.RequestAborted);   // MUTANT: no throttle'),
     'Repeating_a_role_denied_request_inside_a_minute_is_audited_once'),
    ('role-denied-audit-wrong-reason', EP, sub('session, action, job, "insufficient_role", http.RequestAborted);', 'session, action, job, "forbidden", http.RequestAborted);'), 'A_viewer_and_a_reviewer_refused_on_the_export_request_are_audited'),
    ('admin-audited-as-role-denied', EP, sub('if (session.IsStaff && session.StaffRole is { } role && role < minimum)', 'if (session.IsStaff && session.StaffRole is { } role && role <= minimum)   // MUTANT: the admin too'),
     'An_admin_is_not_audited_as_role_denied'),
]

rows = []
for i, (name, path, change, killer) in enumerate(M, 1):
    original = open(path).read()
    open(path, 'w').write(change(original))
    diff = subprocess.run(['git', 'diff', '--', path], capture_output=True, text=True, check=True).stdout
    open(path, 'w').write(original)
    assert diff.strip(), name
    patch = '%02d-%s.patch' % (i, name)
    open(os.path.join(HERE, patch), 'w').write(diff)
    rows.append((name, patch, killer, hashlib.sha256(diff.encode()).hexdigest()))

for f in os.listdir(HERE):
    if f.endswith('.patch') and f not in {r[1] for r in rows}:
        os.remove(os.path.join(HERE, f))
with open(os.path.join(HERE, 'mutants.tsv'), 'w') as f:
    f.write('# name<TAB>patch<TAB>a substring of the test that must fail<TAB>sha256 of the patch. Run by ../run-mutants.sh over the HEAD the patches were made against.\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print(len(rows), 'patches')
