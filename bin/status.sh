#!/usr/bin/env bash
# Portico program status. The supervisor's instrument panel.
# Read-only: inspects, never changes anything. Run from the repo root.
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
if command -v psql >/dev/null && psql -c 'select 1' >/dev/null 2>&1; then
  echo "connection        ok  ($PGHOST:${PGPORT:-5432})"
  echo "migrations        $(ls db/migrations/*.sql 2>/dev/null | wc -l | tr -d ' ') files"
  TDB=portico_status_$$
  psql -q -c "create database $TDB" >/dev/null 2>&1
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
  psql -q -c "drop database $TDB" >/dev/null 2>&1
else
  echo "connection        UNREACHABLE  (source .envrc?)"
fi

# ----------------------------------------------------------------------- tests
sec "TESTS"
count_pass(){ [ -f "$2" ] && psql -q -d "$1" -f "$2" 2>&1 | grep -c 'pass ' || echo 0; }
if psql -c 'select 1' >/dev/null 2>&1; then
  T=portico_status_t$$
  psql -q -c "create database $T" >/dev/null 2>&1
  for f in db/migrations/*.sql; do psql -q -d "$T" -f "$f" >/dev/null 2>&1; done
  psql -q -d "$T" -f db/seed/001_lakeforest.sql >/dev/null 2>&1
  psql -q -d "$T" -f db/seed/000_test_fixture.sql >/dev/null 2>&1
  printf "%-22s %s\n" "isolation"  "$(count_pass $T db/tests/isolation_test.sql)/10"
  printf "%-22s %s\n" "hardening"  "$(count_pass $T db/tests/hardening_005_test.sql)/12"
  psql -q -c "drop database $T" >/dev/null 2>&1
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
flow(){ printf "  %-42s %s\n" "$1" "$2"; }
EP(){ grep -q "$1" api/openapi.yaml 2>/dev/null && echo yes || echo no; }
flow "F1 public registration"      "$(EP 'public/submissions')"
flow "F2 home occupancy to letter" "$(EP 'staff/submissions')"
flow "F3 staff review + MFA"       "$(EP 'staff/mfa')"
flow "F4 claim migrated record"    "$(EP 'claim')"
flow "F5 business self-service"    "$(EP 'business/records')"
flow "F6 full export"              "$(EP 'staff/exports')"
echo
echo "  (endpoint present in the contract, NOT implemented or passing)"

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
