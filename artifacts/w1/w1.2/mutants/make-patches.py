#!/usr/bin/env python3
"""Regenerates the W1.2 mutant patches from the CURRENT source (run from the repository root with a clean tree):
    python3 artifacts/w1/w1.2/mutants/make-patches.py
Each patch, its sha256 and the test that must fail are written to mutants.tsv; ../run-mutants.sh applies each to HEAD and requires the named test to fail."""
import hashlib
import os
import subprocess

HERE = 'artifacts/w1/w1.2/mutants'
SO = 'src/Portico.Api/Infrastructure/Http/SameOriginWrites.cs'


def sub(old, new):
    def f(s):
        assert old in s, old[:80]
        return s.replace(old, new, 1)
    return f


M = [
    ('prefetch-refusal-removed', SO, sub('return siteOk && originOk && !prefetch', 'return siteOk && originOk   // MUTANT: no prefetch refusal'),
     'A_prefetch_of_the_download_link_is_refused_403_cross_site_request'),
    ('prefetch-match-is-case-sensitive', SO, sub('.Contains("prefetch", StringComparison.OrdinalIgnoreCase)', '.Contains("prefetch", StringComparison.Ordinal)'),
     'A_prefetch_of_the_download_link_is_refused_403_cross_site_request'),
    ('prefetch-refused-on-writes-too', SO, sub('var prefetch = read && request.Headers', 'var prefetch = request.Headers'),
     'Sign_out_with_a_prefetch_header_is_not_refused_because_a_write_is_never_speculative'),
    ('every-request-is-refused-as-a-prefetch', SO, sub('.Contains("prefetch", StringComparison.OrdinalIgnoreCase);', '.Contains("", StringComparison.OrdinalIgnoreCase);   // MUTANT: matches everything'),
     'The_same_download_without_a_prefetch_header_still_works'),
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
with open(os.path.join(HERE, 'mutants.tsv'), 'w') as f:
    f.write('# name<TAB>patch<TAB>a substring of the test that must fail<TAB>sha256 of the patch.\n')
    for r in rows:
        f.write('\t'.join(r) + '\n')
print(len(rows), 'patches')
