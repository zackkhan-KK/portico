import re, sys
root = '/Users/zackkhan/Downloads/portico-build/.claude/worktrees/agent-a11055030d52e27c8/'

def blocks(text):
    """yield (before, ours, theirs, after_index) for each conflict block"""
    pat = re.compile(r'<<<<<<< HEAD\n(.*?)=======\n(.*?)>>>>>>> [0-9a-f]+\n', re.S)
    return pat

def resolve(path, chooser):
    s = open(root + path).read()
    pat = blocks(s)
    n = [0]
    def repl(m):
        n[0] += 1
        return chooser(n[0], m.group(1), m.group(2))
    out = pat.sub(repl, s)
    open(root + path, 'w').write(out)
    print(path, 'resolved', n[0])

# csproj: both
resolve('src/Portico.Api/Portico.Api.csproj', lambda i, ours, theirs: ours + theirs)

# setup.sh: both, the 011 block closed by its own fi, then 010's (which shares the file's fi)
resolve('setup.sh', lambda i, ours, theirs: ours + 'fi\n\n' + theirs)

# rollback_008_check.sh: theirs (the generic loops cover 011_down and re-apply every later migration)
resolve('db/tests/rollback_008_check.sh', lambda i, ours, theirs: theirs)

# PILOT-READINESS: both, theirs renumbered after ours (ours already has a 17)
def pilot(i, ours, theirs):
    theirs = theirs.replace('| 17 |', '| 18 |', 1).replace('| 18 | **Do not deploy', '| 19 | **Do not deploy', 1)
    return ours + theirs
resolve('docs/PILOT-READINESS.md', pilot)

# definer_008_test.sql
def definer(i, ours, theirs):
    if i == 1:
        return theirs.replace('-- [S1] The security-definer functions in the public schema are EXACTLY these thirteen:',
                              '-- [S1] The security-definer functions in the public schema are EXACTLY these thirty (thirteen from 008, eleven from 010, six from 011):')
    if i == 2:
        head = ours.rstrip('\n')
        assert head.endswith('])'), head[-40:]
        head = head[:-2] + ',\n'
        return head + theirs
    if i == 3:
        return "  '[S1a] the security definer functions are exactly the thirty expected (thirteen from 008, eleven from 010, six from 011); differences: ' || :'s1_diff');\n"
    if i == 4:
        return "  '[S4c] the definer policies are exactly the 34 expected (table, name, command, kind); differences: ' || :'s4c_diff');\n"
    if i == 5:
        t = theirs.replace('staff_user.locked_until, upload_intent.consumed_at', 'staff_user.locked_until, submission_document.scan_status, upload_intent.consumed_at')
        return t.replace('the fourteen columns listed in the check above (five from 008, nine from 010)', 'the fifteen columns listed in the check above (five from 008, nine from 010, one from 011)')
    raise AssertionError(i)
resolve('db/tests/definer_008_test.sql', definer)

# StaffSubmissionsTests: ours' extra form row, theirs' nullable id and its explicit failure
def staff(i, ours, theirs):
    if i == 1:
        form = ours[:ours.index('        var id = await')]
        return form + theirs
    if i == 2:
        return theirs
    raise AssertionError(i)
resolve('tests/Portico.Api.Tests/StaffSubmissionsTests.cs', staff)
