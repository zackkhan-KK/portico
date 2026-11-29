#!/bin/bash
# Final-head evidence for W2.2 round 4, the scan worker and round 5. The tree must be CLEAN (committed, untracked files included): every log's first line is
# `git rev-parse HEAD`, its second is `git status --porcelain` (untracked files included; the output directory itself excluded, because this script fills it), then the command.
# The logs are committed AFTER the run, in a commit that changes nothing outside artifacts/: src, tests and db at that commit equal the stamped HEAD. Run `git diff --stat <stamp> HEAD -- src tests db`
# to see that for yourself (it prints nothing).
# env: PGHOST PGPORT PGUSER PGPASSWORD (a superuser on a throwaway server). Nothing else: the e2e run takes main's bin/serve-app.sh and bin/count-probe.sh from the COMMIT main made them at
# (MAIN_SCRIPTS_REF, default 4f323b2) with git archive, never from a copy outside the repository, and prints their sha256 into e2e-run.txt.
# The dotnet runs use main's ClassOrder.cs: PORTICO_TEST_CLASS_ORDER (default | reverse | shuffle:<seed>) and PORTICO_TEST_CLASS_ORDER_LOG.
cd "$(dirname "$0")/../../../.." || exit 1
O=artifacts/w2/w2.4/final
EXCLUDE=":(exclude)$O"
tree_state() { git status --porcelain --untracked-files=normal -- . "$EXCLUDE"; }
dirty="$(tree_state)"
[ -z "$dirty" ] || { echo "the tree is not clean:"; echo "$dirty"; exit 1; }
mkdir -p $O
find $O -type f -delete                       # nothing from an earlier run survives to be mistaken for this one
mkdir -p $O
HEAD_SHA="$(git rev-parse HEAD)"
# A hang is a failure. Every step runs under with_timeout.py (its whole process group is killed at the ceiling and the log says PORTICO-STEP-TIMEOUT); a step that timed out makes the run INVALID.
# STEP_TIMEOUT: one dotnet suite, e2e run or real-clamd script (default 3600 s; a suite takes 3 to 8 minutes). MUTANT_SUITE_TIMEOUT: a whole mutant suite (default 32400 s); each mutant is also
# killed on its own after MUTATE_TIMEOUT (default 1500 s, see mutate.py) and reads INFRA.
STEP_TIMEOUT="${STEP_TIMEOUT:-3600}"; MUTANT_SUITE_TIMEOUT="${MUTANT_SUITE_TIMEOUT:-32400}"
WT="python3 artifacts/w2/w2.4/scripts/with_timeout.py"
INVALID=""
limited() { local secs="$1"; shift; $WT "$secs" "$@"; local rc=$?; [ "$rc" -ne 124 ] || INVALID="$INVALID | a step timed out: $*"; return $rc; }

stamp() { # stamp <out> <command line shown> -- <command...>
  local out="$1" shown="$2"; shift 3
  { echo "$HEAD_SHA"
    local state; state="$(tree_state | tr '\n' ' ')"
    echo "git status --porcelain (untracked files included, the output directory excluded): ${state:-clean}"
    echo "command: $shown"; echo
    local run; run="$($WT "$STEP_TIMEOUT" "$@" 2>&1 | cut -c1-300)"
    if grep -q "ResourceReaperException" <<<"$run"; then   # Testcontainers' reaper did not start: infrastructure, no test of ours ran. Said here, then run again.
      echo "attempt 1: the Testcontainers resource reaper did not start ($(grep -c '^  Failed ' <<<"$run") tests 'failed' with ResourceReaperException, none ran); attempt 2:"; echo
      run="$($WT "$STEP_TIMEOUT" "$@" 2>&1 | cut -c1-300)"
    fi
    if grep -q "^PORTICO-STEP-TIMEOUT" <<<"$run"; then INVALID="$INVALID | $out timed out"; fi
    echo "$run"; } > "$out"
  echo "== $out"; tail -3 "$out"
}

stamp $O/dotnet-default.stdout.txt "dotnet test tests/Portico.Api.Tests --logger trx;LogFileName=dotnet-default.trx --results-directory $O" -- dotnet test tests/Portico.Api.Tests --logger "trx;LogFileName=dotnet-default.trx" --results-directory $O
PORTICO_TEST_CLASS_ORDER=reverse PORTICO_TEST_CLASS_ORDER_LOG=$PWD/$O/order-reverse.classes.txt stamp $O/dotnet-reverse.stdout.txt "PORTICO_TEST_CLASS_ORDER=reverse PORTICO_TEST_CLASS_ORDER_LOG=$O/order-reverse.classes.txt dotnet test tests/Portico.Api.Tests --no-build --logger trx;LogFileName=dotnet-reverse.trx --results-directory $O" -- dotnet test tests/Portico.Api.Tests --no-build --logger "trx;LogFileName=dotnet-reverse.trx" --results-directory $O
PORTICO_TEST_CLASS_ORDER=shuffle:20261127 PORTICO_TEST_CLASS_ORDER_LOG=$PWD/$O/order-shuffle.classes.txt stamp $O/dotnet-shuffle.stdout.txt "PORTICO_TEST_CLASS_ORDER=shuffle:20261127 PORTICO_TEST_CLASS_ORDER_LOG=$O/order-shuffle.classes.txt dotnet test tests/Portico.Api.Tests --no-build --logger trx;LogFileName=dotnet-shuffle.trx --results-directory $O" -- dotnet test tests/Portico.Api.Tests --no-build --logger "trx;LogFileName=dotnet-shuffle.trx" --results-directory $O
stamp $O/check-registration.output.txt "bash bin/check-registration.sh" -- bash bin/check-registration.sh
DB=portico_final_$$ PORTICO_APP_PASSWORD=final_app_pw stamp $O/setup.sh.output.txt "DB=portico_final_<pid> PORTICO_APP_PASSWORD=<set> ./setup.sh" -- ./setup.sh
stamp $O/e2e-run.txt "artifacts/w2/w2.2/round3/scripts/run.sh  (the WEB process served, with no scanner login or password in its environment, beside a separate scanner process that has NO clamd: it proves the web process serves while the scanner fails closed, not that a file is scanned; the two share one OS user in this rig, which docs/RUN-THE-BUILD.md names as the rig's exemption; main's bin/serve-app.sh and bin/count-probe.sh at MAIN_SCRIPTS_REF, sha256 in the log; PORTICO_BODY_DEADLINE_SECONDS=20, DATABASE_URL, PORTICO_ATTACH_ROOT, PORTICO_SCANNER_PASSWORD; request-limits.spec.ts + public-attachments.spec.ts)" -- artifacts/w2/w2.2/round3/scripts/run.sh
limited "$STEP_TIMEOUT" python3 artifacts/w2/w2.4/scripts/sql_mutants.py $O/sql-mutants.txt
stamp $O/probe-role-clash.txt "sh artifacts/w2/w2.4/scripts/probe-role-clash.sh  (the 011 suite beside a database holding a grant to the OLD shared probe role: exit 0 only when it passes)" -- sh artifacts/w2/w2.4/scripts/probe-role-clash.sh
# W2.8: encrypted parts of a Word document against the same clamd (AlertEncrypted alone), and the scanner PROCESS against a clamd with and without the option
# (the second one, portico-w28-clamd-off on CLAMD_OFF_PORT, default 55311, is started without -e CLAMD_CONF_AlertEncrypted; the app must be built, which the dotnet runs above did).
stamp $O/real-clamd-encrypted-docx.txt "bash artifacts/w2/w2.4/scripts/real-clamd-encrypted-docx.sh  (a plain Word document, one with an encrypted part, one with an encrypted body, sent to the real clamd with AlertEncrypted alone)" -- bash artifacts/w2/w2.4/scripts/real-clamd-encrypted-docx.sh
stamp $O/real-clamd-canary.txt "bash artifacts/w2/w2.4/scripts/real-clamd-canary.sh  (the scanner process against four real clamd daemons: without AlertEncrypted it exits 1 naming AlertEncrypted and ScanPDF with 'it said: stream: OK'; with AlertEncrypted but ScanArchive no it exits 1 naming ScanArchive; with archive scanning but AlertEncryptedArchive no it exits 1 naming AlertEncryptedArchive; configured as the docs say it gets past both canaries; containers portico-w24-clamd 55310, portico-w28-clamd-off 55311, portico-w29-clamd-noarc 55313, portico-w291-clamd-noarcalert 55314)" -- bash artifacts/w2/w2.4/scripts/real-clamd-canary.sh
# W2.9: a real clamd container re-created mid-run WITHOUT AlertEncrypted releases nothing; the script owns its container (portico-w29-clamd, port 55312) and database volume and removes them.
stamp $O/real-clamd-restart.txt "bash artifacts/w2/w2.4/scripts/real-clamd-restart.sh  (tests/Portico.Api.Tests/RealClamdRestartTests.cs with PORTICO_REAL_CLAMD_RESTART=1: a real clamd restarted with AlertEncrypted off; nothing is cleared, scan_paused is audited, the ungated answer is OK, scanning resumes when the option is back)" -- bash artifacts/w2/w2.4/scripts/real-clamd-restart.sh
# W2.7: the REAL clamd, started with -e CLAMD_CONF_AlertEncrypted=yes (docs/RUN-THE-BUILD.md), on CLAMD_PORT (default 55310) in CLAMD_CONTAINER (default portico-w24-clamd).
stamp $O/real-clamd-encrypted.txt "bash artifacts/w2/w2.4/scripts/real-clamd-encrypted.sh  (a PDF that needs a password, and an owner-password-only PDF, sent to the real clamd with AlertEncrypted on)" -- bash artifacts/w2/w2.4/scripts/real-clamd-encrypted.sh
limited "$MUTANT_SUITE_TIMEOUT" artifacts/w2/w2.4/scripts/mutants_dotnet.sh
limited "$MUTANT_SUITE_TIMEOUT" artifacts/w2/w2.4/scripts/mutants_e2e.sh
# No INFRA mutant is a kill: any INFRA verdict, or a mutant log with no verdict at all, makes the run INVALID. SURVIVED is listed for the hand-back; the EQUIVALENT ones carry their reason in the log.
for f in $O/mutants/*.txt; do
  v="$(grep -m1 '^verdict: ' "$f")"
  case "$v" in
    "verdict: KILLED"*|"verdict: EQUIVALENT"*) ;;
    "verdict: SURVIVED"*) INVALID="$INVALID | SURVIVED: $f" ;;
    *) INVALID="$INVALID | ${v:-no verdict}: $f" ;;
  esac
done
{ echo "$HEAD_SHA"; echo "git status --porcelain at the end of the run (output directory excluded): $(tree_state | tr '\n' ' ')"; echo "src, tests and db against the stamped HEAD: $(git diff --stat "$HEAD_SHA" -- src tests db | tail -1)"
  if [ -n "$INVALID" ]; then echo "RUN INVALID (do not commit as evidence; every SURVIVED here must be named and explained by hand before it can count):$INVALID"; fi; } > $O/HEAD.txt
if [ -n "$INVALID" ]; then echo "RUN INVALID:$INVALID"; exit 1; fi
echo "final evidence written at $HEAD_SHA"
