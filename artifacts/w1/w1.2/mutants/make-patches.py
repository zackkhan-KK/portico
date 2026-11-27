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


AR = 'src/Portico.Api/Infrastructure/Http/ApiRouting.cs'
CEIL = 'A_prefetch_read_is_refused_and_never_counts_toward_the_ceiling'
DL = 'A_prefetch_of_the_download_link_is_refused_403_cross_site_request'


def chain(*subs):
    def f(s):
        for g in subs:
            s = g(s)
        return s
    return f


CHECK = ("            group.AddEndpointFilter(async (ctx, next) =>\n"
         "                SameOriginWrites.Check(ctx.HttpContext.Request) ?? await next(ctx));\n\n")
LIMITER_END = ("                return await next(ctx);\n            });\n        }\n        group.AddEndpointFilter")

M = [
    ('prefetch-refusal-removed', SO, sub('return siteOk && originOk && !prefetch', 'return siteOk && originOk   // MUTANT: no prefetch refusal'), DL),
    ('prefetch-match-is-case-sensitive', SO, sub('string.Equals(token, "prefetch", StringComparison.OrdinalIgnoreCase)', 'string.Equals(token, "prefetch", StringComparison.Ordinal)'), DL),
    ('prefetch-refused-on-writes-too', SO, sub('var prefetch = read && IsPrefetch(request);', 'var prefetch = IsPrefetch(request);'),
     'Sign_out_with_a_prefetch_header_is_not_refused_because_a_write_is_never_speculative'),
    ('every-read-is-refused-as-a-prefetch', SO, sub('        return false;\n    }\n}', '        return true;   // MUTANT: every read is a prefetch\n    }\n}'),
     'The_same_download_without_a_prefetch_header_still_works'),
    ('purpose-header-ignored', SO, sub('["Sec-Purpose", "Purpose", "X-Moz"]', '["Sec-Purpose", "X-Moz"]'), CEIL),
    ('x-moz-header-ignored', SO, sub('["Sec-Purpose", "Purpose", "X-Moz"]', '["Sec-Purpose", "Purpose"]'), CEIL),
    ('sec-purpose-header-ignored', SO, sub('["Sec-Purpose", "Purpose", "X-Moz"]', '["Purpose", "X-Moz"]'), DL),
    ('token-split-removed', SO, sub("new[] { ';', ',' }", "new[] { '\\u0001' }"), DL),
    ('token-match-is-a-substring', SO, sub('string.Equals(token, "prefetch", StringComparison.OrdinalIgnoreCase)', 'token.Contains("prefetch", StringComparison.OrdinalIgnoreCase)'),
     'Anything_that_is_not_the_token_prefetch_is_an_ordinary_read'),
    ('refusal-runs-after-the-ceiling', AR, chain(sub(CHECK, ''), sub(LIMITER_END, "                if (SameOriginWrites.Check(ctx.HttpContext.Request) is { } refusal) return refusal;   // MUTANT: the origin check now runs AFTER the ceiling\n                return await next(ctx);\n            });\n        }\n        group.AddEndpointFilter")),
     CEIL),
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
