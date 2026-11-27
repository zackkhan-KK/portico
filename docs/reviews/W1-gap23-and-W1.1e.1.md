# W1: gap 23 round 1 (w5.1 66a296f) and W1.1e.1 (w1.1e 041f368), 27 Nov

| Slice | Reviewer | Verdict |
| --- | --- | --- |
| W1.1e.1 (re-cut blocker, ruling 11(c)) | sme-security | **APPROVE** at 041f368 |
| W1.1e.1 | sme-qa | **APPROVE** at 041f368, with two merge conditions |
| Gap 23 | sme-security | REJECT, narrow (audit flood) |
| Gap 23 | sme-qa | REJECT, narrow (audit flood; the Linux evidence is not from a committed script; order evidence) |

## W1.1e.1: approved
Proven:
- `TcpOnlyListenerFactory`, registered last, is asked first. Unix socket, ListenHandle, named pipe and a later `ConfigureEndpointDefaults` are each refused on real Kestrel ("not TCP"), and the refusal fails startup loudly.
- Deleting either Program.cs registration fails a named test; 34/34 mutants are killed.
- Both reds fail on assertions; the logs are HEAD-stamped and src/tests are identical to the evidence head.

Merge conditions (at W1.1e's integration step):
1. The order evidence shows the actual order, not only the label: the framework diagnostic, or the first and last class run (qa 5).
2. The README says mutant 29 (a second `ConfigureEndpointDefaults`) is a text pin, not a behavioural kill (qa 6).

Into W1.1e.2:
- the pipeline test asserts `TcpOnlyListenerFactory` is the LAST `IConnectionListenerFactory` on the real host, so a later `UseSockets`/`UseNamedPipes` cannot re-open (security, medium; qa 7);
- the text pin becomes a regex over the comment-stripped file and also forbids `UseSockets`, `UseNamedPipes` and `UseQuic`;
- one Http3-with-a-Unix-socket test, or a README line that HTTP/3 is off;
- a known-invalid fd in the ListenHandle test.

## Gap 23: round 1, REJECT narrow
Proven:
- `RunAsRootGuard` comes before every service that touches a directory;
- the Linux `statx` layout is right on x64, arm64 and musl;
- the owner check runs before chmod, and a foreign directory stops startup;
- the role-denied 403 is identical whether or not the job exists;
- 16/16 mutants are killed by behavioural tests.

### Blockers
1. **The audit flood** (security 1, qa 2). The throttle key includes the job id taken from the URL, so a viewer looping random GUIDs writes one row each.
   - For `insufficient_role`, key on (staff, action, reason) with no URL job id, and record the route with a null entity rather than an unvalidated id.
   - Test: one viewer, 20 distinct random GUIDs, at most 1 row per minute.
   - Test: a foreign tenant's real job id is also bounded.
2. **Linux evidence from a committed script** (qa 1). `run-linux-check.sh` must write its own log:
   - refuse a dirty src/tests;
   - HEAD on line 1;
   - build first;
   - log the full summary, `uname -m` and the arch;
   - include `ProcessIdentityWiringTests`;
   - count the early returns as root, or Skip them with a reason (qa 9).
3. **Order evidence** in the reverse logs, as for W1.1e.1 (qa 5).

### Same pass
4. The throttle test injects a clock and uses a fresh viewer and job: exactly 1 row, and a different reason is not throttled together (qa 3).
5. Assert `RunAsRootGuard` is hosted service index 0, with a mutant that moves it (qa 4, security 5).
6. macOS x64: call `stat$INODE64`, or return null off arm64, so the lookup is refused rather than reading the gid (security 2).
7. `RequireSameOrigin` runs before `AuditRoleDenied`, so a cross-site request is not audited as a role denial (security 6).
8. Run the red with the same filter as the green, or state the difference (qa 8).

### Recorded elsewhere
- `DataProtection:KeysPath` gets no owner or mode check, so a foreign-owned key ring could forge sessions (security 7). This is added to PILOT-READINESS gap 23, and the same owner check runs on it in the next touch.
- `IsEnvironment("Testing")` disables the root guard, like the other Testing bypasses (security 3). The fix is one explicit opt-in for all of them, after the demo; W6 deploy-1 already asserts that no manifest sets Testing.
- The symlink parent-directory TOCTOU (security 4): document that the parent must be service-owned and not writable by others.
