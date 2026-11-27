#!/bin/bash
# Final-head evidence for W2.2 round 4 and the scan worker. The tree must be CLEAN (committed): every log's first line is `git rev-parse HEAD`, then the command.
# env: PGHOST PGPORT PGUSER PGPASSWORD (a superuser on a throwaway server), SERVE_APP and COUNT_PROBE (W6's scripts, from w6/followup-1 until it merges).
cd "$(dirname "$0")/../../../.." || exit 1
dirty="$(git status --porcelain --untracked-files=no)"
[ -z "$dirty" ] || { echo "the tree is not clean:"; echo "$dirty"; exit 1; }
O=artifacts/w2/w2.4/final
mkdir -p $O
HEAD_SHA="$(git rev-parse HEAD)"

stamp() { # stamp <out> <command line shown> -- <command...>
  local out="$1" shown="$2"; shift 3
  { echo "$HEAD_SHA"; echo "command: $shown"; echo; "$@" 2>&1 | cut -c1-300; } > "$out"
  echo "== $out"; tail -3 "$out"
}

stamp $O/dotnet-default.stdout.txt "dotnet test tests/Portico.Api.Tests --logger trx;LogFileName=dotnet-default.trx --results-directory $O" -- dotnet test tests/Portico.Api.Tests --logger "trx;LogFileName=dotnet-default.trx" --results-directory $O
PORTICO_TEST_ORDER=reverse PORTICO_TEST_ORDER_LOG=$PWD/$O/order-reverse.classes.txt stamp $O/dotnet-reverse.stdout.txt "PORTICO_TEST_ORDER=reverse PORTICO_TEST_ORDER_LOG=$O/order-reverse.classes.txt dotnet test tests/Portico.Api.Tests --logger trx;LogFileName=dotnet-reverse.trx --results-directory $O" -- dotnet test tests/Portico.Api.Tests --no-build --logger "trx;LogFileName=dotnet-reverse.trx" --results-directory $O
PORTICO_TEST_ORDER=shuffle:20261127 PORTICO_TEST_ORDER_LOG=$PWD/$O/order-shuffle.classes.txt stamp $O/dotnet-shuffle.stdout.txt "PORTICO_TEST_ORDER=shuffle:20261127 PORTICO_TEST_ORDER_LOG=$O/order-shuffle.classes.txt dotnet test tests/Portico.Api.Tests --logger trx;LogFileName=dotnet-shuffle.trx --results-directory $O" -- dotnet test tests/Portico.Api.Tests --no-build --logger "trx;LogFileName=dotnet-shuffle.trx" --results-directory $O
stamp $O/check-registration.output.txt "bash bin/check-registration.sh" -- bash bin/check-registration.sh
DB=portico_final_$$ PORTICO_APP_PASSWORD=final_app_pw stamp $O/setup.sh.output.txt "DB=portico_final_<pid> PORTICO_APP_PASSWORD=<set> ./setup.sh" -- ./setup.sh
stamp $O/e2e-run.txt "artifacts/w2/w2.2/round3/scripts/run.sh  (W6's bin/serve-app.sh and bin/count-probe.sh; PORTICO_BODY_DEADLINE_SECONDS=20, DATABASE_URL, PORTICO_ATTACH_ROOT, PORTICO_SCANNER_PASSWORD; request-limits.spec.ts + public-attachments.spec.ts)" -- artifacts/w2/w2.2/round3/scripts/run.sh
python3 artifacts/w2/w2.4/scripts/sql_mutants.py $O/sql-mutants.txt
artifacts/w2/w2.4/scripts/mutants_dotnet.sh
artifacts/w2/w2.4/scripts/mutants_e2e.sh
echo "final evidence written at $HEAD_SHA"
