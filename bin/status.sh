#!/usr/bin/env bash
# Portico program status. The supervisor's instrument panel.
# Reads the repository and git; its DATABASE sections create and drop scratch databases, so they run only on a marked throwaway (bin/throwaway-guard.sh) and are otherwise skipped. Run from the repo root.
#
#   ./bin/status.sh          full sweep
#   ./bin/status.sh --brief  headline numbers only
set -uo pipefail
BRIEF=${1:-}
cd "$(git rev-parse --show-toplevel 2>/dev/null || echo .)"

hr(){ printf '%*s\n' 72 '' | tr ' ' '-'; }
sec(){ printf '\n%s\n' "$1"; hr; }

echo "PORTICO STATUS  $(date '+%Y-%m-%d %H:%M %Z')"
hr

# ---------------------------------------------------------------- source state
sec "SOURCE"
BRANCH=$(git branch --show-current 2>/dev/null || echo "NOT A REPO")
echo "branch            $BRANCH"
UNTRACKED=$(git ls-files --others --exclude-standard 2>/dev/null | wc -l | tr -d ' ')
MODIFIED=$(git diff --name-only 2>/dev/null | wc -l | tr -d ' ')
STAGED=$(git diff --cached --name-only 2>/dev/null | wc -l | tr -d ' ')
echo "untracked files   $UNTRACKED"
echo "modified          $MODIFIED"
echo "staged            $STAGED"
if [ "$UNTRACKED" -gt 0 ]; then
  echo
  echo "  AT RISK, not in git:"
  git ls-files --others --exclude-standard 2>/dev/null | head -12 | sed 's/^/    /'
  [ "$UNTRACKED" -gt 12 ] && echo "    ... and $((UNTRACKED-12)) more"
fi

# ------------------------------------------------------------------ workstreams
sec "WORKSTREAMS"
printf "%-18s %-10s %-22s %s\n" BRANCH COMMITS LAST AGE
for b in $(git branch --format='%(refname:short)' 2>/dev/null); do
  [ "$b" = "main" ] && continue
  N=$(git rev-list --count main.."$b" 2>/dev/null || echo 0)
  WHEN=$(git log -1 --format=%cr "$b" 2>/dev/null || echo "-")
  SUBJ=$(git log -1 --format=%s "$b" 2>/dev/null | cut -c1-20 || echo "-")
  FLAG=""
  LASTSEC=$(git log -1 --format=%ct "$b" 2>/dev/null || echo 0)
  NOWSEC=$(date +%s)
  [ "$N" -eq 0 ] && FLAG="  <-- NO WORK"
  [ "$N" -gt 0 ] && [ $(( (NOWSEC - LASTSEC) / 3600 )) -ge 4 ] && FLAG="  <-- STALE"
  printf "%-18s %-10s %-22s %s%s\n" "$b" "$N" "$SUBJ" "$WHEN" "$FLAG"
done

# -------------------------------------------------------------------- database
sec "DATABASE"
# The database sections CREATE AND DROP scratch databases on whatever PG* points at, so they run only against a marked throwaway on this machine (bin/throwaway-guard.sh; the marker is set by
# bin/mark-throwaway-cluster.sh on a fresh server). Otherwise they are SKIPPED and the sweep carries on: this script never stops on a refusal.
. bin/throwaway-guard.sh
if throwaway_ok; then DB_OK=1; else DB_OK=0; fi
if [ "$DB_OK" = 0 ]; then
  echo "database checks   SKIPPED  (PG* does not point at a marked throwaway on this machine: bin/mark-throwaway-cluster.sh on a fresh server; see bin/throwaway-guard.sh)"
elif command -v psql >/dev/null && psql -d postgres -c 'select 1' >/dev/null 2>&1; then   # every psql here names its database (-d): a PGDATABASE connection string could redirect one without it
  echo "connection        ok  (${PGHOST:-local socket}:${PGPORT:-5432})"
  echo "migrations        $(ls db/migrations/*.sql 2>/dev/null | wc -l | tr -d ' ') files"
  TDB=portico_status_$$
  psql -q -d postgres -c "create database $TDB" >/dev/null 2>&1
  CLEAN=yes
  for f in db/migrations/*.sql; do
    psql -q -d "$TDB" -v ON_ERROR_STOP=1 -f "$f" >/dev/null 2>&1 || CLEAN="FAILED at $f"
  done
  echo "apply from zero   $CLEAN"
  RERUN=yes
  for f in db/migrations/*.sql; do
    psql -q -d "$TDB" -v ON_ERROR_STOP=1 -f "$f" >/dev/null 2>&1 || RERUN="FAILED at $f"
  done
  echo "idempotent        $RERUN"
  psql -q -d postgres -c "drop database $TDB" >/dev/null 2>&1
else
  echo "connection        UNREACHABLE  (source .envrc?)"
fi

# ----------------------------------------------------------------------- tests
sec "TESTS"
# Each db suite runs on its OWN scratch database built from the migrations alone.
# Isolation also gets 000_test_fixture.sql; that fixture defines its own 'lakeforest'
# tenant and collides with 001_lakeforest.sql, so the two never share a database.
# The other suites seed their own fixture tenants. A suite shows N/expected only when
# psql exits 0 and the count matches exactly; anything else is labelled, never a clean count.
if [ "$DB_OK" = 1 ] && psql -d postgres -c 'select 1' >/dev/null 2>&1; then
  run_suite(){ # name file expected [extra seed]
    local name="$1" file="$2" expected="$3" extra="${4:-}" tdb="portico_status_t$$_${5:-x}" out rc passes f bad=""
    if [ ! -f "$file" ]; then printf "%-22s %s\n" "$name" "missing ($file)"; return; fi
    # Setup must succeed end to end; a failed step prints SETUP FAILED and no count.
    if ! psql -q -v ON_ERROR_STOP=1 -d postgres -c "create database $tdb" >/dev/null 2>&1; then
      printf "%-22s %s\n" "$name" "SETUP FAILED (create database $tdb)"; return
    fi
    for f in db/migrations/*.sql; do
      if ! psql -q -v ON_ERROR_STOP=1 -d "$tdb" -f "$f" >/dev/null 2>&1; then bad="$f"; break; fi
    done
    if [ -z "$bad" ] && [ -n "$extra" ]; then
      psql -q -v ON_ERROR_STOP=1 -d "$tdb" -f "$extra" >/dev/null 2>&1 || bad="$extra"
    fi
    if [ -n "$bad" ]; then
      psql -q -d postgres -c "drop database if exists $tdb" >/dev/null 2>&1
      printf "%-22s %s\n" "$name" "SETUP FAILED ($bad)"; return
    fi
    out="$(psql -v ON_ERROR_STOP=1 -d "$tdb" -f "$file" 2>&1)"; rc=$?
    passes="$(grep -c 'NOTICE:  pass  ' <<< "$out")"
    psql -q -d postgres -c "drop database if exists $tdb" >/dev/null 2>&1
    if [ "$rc" -eq 0 ] && [ "$passes" -eq "$expected" ]; then
      printf "%-22s %s/%s\n" "$name" "$passes" "$expected"
    elif [ "$rc" -ne 0 ]; then
      printf "%-22s %s/%s  FAILED (psql exit %s)\n" "$name" "$passes" "$expected" "$rc"
    else
      printf "%-22s %s/%s  COUNT MISMATCH\n" "$name" "$passes" "$expected"
    fi
  }
  run_suite "isolation"      db/tests/isolation_test.sql      10 db/seed/000_test_fixture.sql iso
  run_suite "security 003"   db/tests/security_003_test.sql   20 "" s003
  run_suite "hardening 005"  db/tests/hardening_005_test.sql  12 "" h005
  run_suite "auth audit 006" db/tests/auth_audit_006_test.sql 7  "" a006
  run_suite "staff login 007" db/tests/staff_login_007_test.sql 21 "" s007
  run_suite "control coverage" db/tests/control_coverage_test.sql 181 "" cc
  run_suite "definer 008"    db/tests/definer_008_test.sql    105 "" d008
  run_suite "write split 009" db/tests/write_split_009_test.sql 77 "" ws9
  run_suite "export job" db/tests/export_job_test.sql 35 "" ej
  # A suite file nobody registered here is reported, never silently skipped. Only real
  # `run_suite "..."` call lines count (anchored at the line start, so a comment or this loop
  # cannot satisfy it), and the path is matched as a fixed string between spaces.
  for path in db/tests/*.sql; do
    grep -E '^[[:space:]]*run_suite[[:space:]]+"' "$0" | grep -qF " $path " \
      || printf "%-22s %s\n" "UNREGISTERED SUITE" "$path"
  done
else
  echo "db suites         NOT RUN ($([ "$DB_OK" = 0 ] && echo 'not a marked throwaway: see above' || echo 'database unreachable'))"
fi
if [ -d tests ] && [ -f tests/package.json ]; then
  SPECS=$(find tests -name '*.spec.ts' 2>/dev/null | wc -l | tr -d ' ')
  SKIPPED=$(grep -rl 'test.skip\|describe.skip\|\.fixme' tests --include='*.spec.ts' 2>/dev/null | wc -l | tr -d ' ')
  printf "%-22s %s\n" "harness specs" "$SPECS files, $SKIPPED containing skips"
fi
DOTNET=$(find . -name '*.Tests.csproj' 2>/dev/null | head -1)
[ -n "$DOTNET" ] && printf "%-22s %s\n" "dotnet test project" "$DOTNET"

# ------------------------------------------------------------------ demo flows
sec "DEMO FLOWS (the only thing that counts on Dec 8)"
flow(){ printf "  %-34s %s\n" "$1" "$2"; }
EP(){ grep -q "$1" api/openapi.yaml 2>/dev/null && echo yes || echo no; }
# Numbered as docs/SUPERVISOR-CHARTER.md section 2 and tests/e2e/flows.ts: F1 registration with an attachment,
# F2 claim and update, F3 staff review with MFA and audit, F4 second form type, F5 full export, F6 screen reader.
F1=$(EP 'register/'); F2=$(EP 'claim');              F3=$(EP 'staff/mfa')
# F4 is the SECOND form type: it needs the public forms endpoint AND both seeded form keys (a contract entry for the endpoint alone
# says nothing about the second form). F6 is the same public form read by a screen reader, so it shares F1's page and endpoint.
SEED=db/seed/001_lakeforest.sql
F4=$(EP 'public/forms'); grep -q "'commercial_registration'" $SEED 2>/dev/null && grep -q "'home_occupancy'" $SEED 2>/dev/null || F4=no
F5=$(EP 'staff/exports'); F6=$(EP 'register/'); [ "$F6" = yes ] && [ "$F1" = yes ] || F6=no
flow "" "endpoint present in contract"
flow "F1 registration + attachment"  "$F1"
flow "F2 claim and update"          "$F2"
flow "F3 staff review + MFA + audit" "$F3"
flow "F4 second form type (both form keys seeded)" "$F4"
flow "F5 full export"               "$F5"
flow "F6 public form, screen reader (shares F1 page)" "$F6"
echo
INCONTRACT=$(printf '%s\n' "$F1" "$F2" "$F3" "$F4" "$F5" "$F6" | grep -c '^yes$')
echo "  endpoint present in contract: $INCONTRACT of 6  (a spec entry, not an implementation)"
# This panel is read-only and never runs the e2e suite, so it cannot claim any flow passes.
echo "  passing end to end: 0 of 6 (no e2e run)"

# ------------------------------------------------------------------- contract
sec "CONTRACT DRIFT"
if [ -f api/openapi.yaml ]; then
  SPEC=$(grep -cE '^\s+/api/' api/openapi.yaml 2>/dev/null || echo 0)
  echo "endpoints in spec $SPEC"
  IMPL=$(grep -rohE '"/api/[a-z/{}._-]+"' --include='*.cs' --include='*.ts' . 2>/dev/null | sort -u | wc -l | tr -d ' ')
  echo "referenced in code $IMPL"
  [ "$IMPL" -gt "$SPEC" ] && echo "  WARNING: more paths in code than in the spec. Something was invented in a branch."
fi

[ "$BRIEF" = "--brief" ] && exit 0

# --------------------------------------------------------------------- actions
sec "WHAT THIS MEANS"
[ "$UNTRACKED" -gt 0 ] && echo "  ACT: $UNTRACKED files are not in git. Commit before anything else runs."
for b in $(git branch --format='%(refname:short)' 2>/dev/null); do
  [ "$b" = "main" ] && continue
  N=$(git rev-list --count main.."$b" 2>/dev/null || echo 0)
  [ "$N" -eq 0 ] && echo "  ACT: $b has no commits. Idle agent or blocked agent. Find out which, within the hour."
done
echo
echo "  Report with numbers. Attach a decision to anything below high confidence."
