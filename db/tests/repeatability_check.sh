#!/usr/bin/env bash
# Repeatability on a LONG-LIVED server, and bin/dev-up.sh reusing a Postgres that is already there (W6, self-hosted runner directive items 5 and 7).
#
# A container gave every run a clean server for free. A native server that outlives the run does not, so "setup.sh drops and recreates each suite database" is
# a claim to test, not to assume. This runs bin/dev-up.sh --no-app TWICE, back to back, on the server PG* points at, and fails unless:
#   1. dev-up used the server already listening on PGPORT and never ran `docker compose` (a stub docker on PATH records every call, and fails `compose up` with
#      the bind error Linux Docker gives). The CALL is what is asserted, not the error: on the build Mac, Docker Desktop does NOT refuse the port, it publishes
#      0.0.0.0:PGPORT beside a native server on 127.0.0.1:PGPORT and starts a second Postgres, so 127.0.0.1 and ::1 reach different servers (checked 27 Nov,
#      artifacts/w6-runner/red-dev-up.log);
#   2. both runs end "All N suites passed" with the same per-suite counts;
#   3. the server is in the SAME state after run 2 as after run 1: the same databases, the same roles, the same schema of the main database (pg_dump
#      --schema-only, sha256) and the same row count in every one of its tables. Anything a run leaves behind that the next run does not clear shows up here.
#
#   db/tests/repeatability_check.sh [WORK_DIR]
# REPEATABILITY_SELFTEST_LEFTOVER=1 plants a left-over database between the runs, to show check 3 goes red (it warns; such a run validates nothing).
# env: PG* a superuser connection to a MARKED throwaway cluster (bin/pg16-throwaway.sh start makes one). setup.sh's guard refuses anything else.
# Exit: 0 ok; 1 a check failed (each failure is printed); 2 usage or environment.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
W="${1:-$(mktemp -d "${TMPDIR:-/tmp}/repeat.XXXXXX")}"
mkdir -p "$W/stub"
[[ -n "${PGHOST:-}" && -n "${PGPORT:-}" ]] || { echo "PGHOST and PGPORT must be set (the server to reuse)" >&2; exit 2; }
DB="${DB:-portico}"

# The stub docker. `info` answers (Docker is up); `compose up` fails exactly as it does when PGPORT is taken; anything else fails. Every call is logged.
cat > "$W/stub/docker" <<EOF
#!/usr/bin/env bash
echo "docker \$*" >> "$W/docker.calls"
case "\$1 \${2:-}" in
  "info "*) exit 0 ;;
  "compose up") echo "Error response from daemon: failed to set up container networking: Bind for 0.0.0.0:${PGPORT} failed: port is already allocated" >&2; exit 1 ;;
  *) echo "stub docker: \$* is not available in this check" >&2; exit 1 ;;
esac
EOF
chmod +x "$W/stub/docker"
: > "$W/docker.calls"

snapshot() { # the server's state, one line per fact, sorted
  psql -X -At -d postgres -c "select 'db ' || datname from pg_database where datname not in ('template0','template1') order by 1"
  psql -X -At -d postgres -c "select 'role ' || rolname || ' login=' || rolcanlogin || ' super=' || rolsuper from pg_roles where rolname !~ '^pg_' order by 1"
  # The dump's exit status is checked and an empty dump is refused: a sha256 of nothing (e3b0c442...) would compare equal every time.
  local dump; dump="$(pg_dump --schema-only --no-owner -d "$DB")" || { echo "pg_dump of $DB failed" >&2; return 1; }
  # pg_dump 16.10+ writes `\restrict <random key>` and `\unrestrict <key>` into every dump (CVE-2025-8714), so two dumps of one unchanged database differ there.
  dump="$(grep -Ev '^(-- Dumped|\\(un)?restrict )' <<< "$dump")"
  [[ "$(grep -c '^CREATE ' <<< "$dump")" -gt 0 ]] || { echo "pg_dump of $DB has no CREATE statement" >&2; return 1; }
  echo "schema $(grep -c '^CREATE ' <<< "$dump") creates, sha256 $(shasum -a 256 <<< "$dump" | cut -d' ' -f1)"
  psql -X -At -d "$DB" -c "select format('rows %I.%I %s', n.nspname, c.relname, (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from %I.%I', n.nspname, c.relname), false, true, '')))[1]::text)
                           from pg_class c join pg_namespace n on n.oid = c.relnamespace
                           where c.relkind in ('r','p') and n.nspname not in ('pg_catalog','information_schema') order by 1"
}

failures=()
fail() { failures+=("$1"); echo "FAIL: $1" >&2; }

for run in 1 2; do
  echo "==> run $run: bin/dev-up.sh --no-app against ${PGHOST}:${PGPORT}"
  PATH="$W/stub:$PATH" bin/dev-up.sh --no-app > "$W/run$run.log" 2>&1
  rc=$?
  echo "    exit $rc"
  [[ $rc -eq 0 ]] || { fail "run $run: bin/dev-up.sh exited $rc"; tail -15 "$W/run$run.log" >&2; }
  grep -E '^All [0-9]+ suites passed' "$W/run$run.log" > "$W/counts$run" || fail "run $run: no 'All N suites passed' line"
  grep -E '^  [a-z_0-9]+ +[0-9]+/[0-9]+  ok$' "$W/run$run.log" >> "$W/counts$run"
  snapshot > "$W/state$run" 2>&1 || fail "run $run: could not read the server's state"
  echo "    $(head -1 "$W/counts$run")"
  # Self-test only: plant left-over state between the runs, which check 3 must report. It prints a warning; a run with it set validates nothing.
  if [[ $run -eq 1 && "${REPEATABILITY_SELFTEST_LEFTOVER:-}" == "1" ]]; then
    echo "!!! WARNING: REPEATABILITY_SELFTEST_LEFTOVER=1: planting a left-over database portico_leftover_probe. This run proves the check can fail; it validates nothing. !!!" >&2
    psql -X -q -d postgres -c "create database portico_leftover_probe"
  fi
done

if grep -q '^docker compose' "$W/docker.calls"; then
  fail "bin/dev-up.sh ran docker compose although a Postgres was listening on ${PGPORT}: $(grep '^docker compose' "$W/docker.calls" | head -2 | tr '\n' ';')"
fi
if [[ -s "$W/counts1" ]] && ! diff -u "$W/counts1" "$W/counts2" > "$W/counts.diff"; then fail "the two runs' suite counts differ: $(cat "$W/counts.diff")"; fi
if [[ -s "$W/state1" ]] && ! diff -u "$W/state1" "$W/state2" > "$W/state.diff"; then fail "the server's state after run 2 differs from after run 1 (left-over state): $(head -20 "$W/state.diff")"; fi
grep -q '^db ' "$W/state1" 2>/dev/null || fail "the state snapshot is empty: nothing was compared"

if [[ ${#failures[@]} -gt 0 ]]; then
  echo "REPEATABILITY FAILED (${#failures[@]}): work dir $W" >&2
  exit 1
fi
echo "REPEATABILITY ok: two back-to-back runs on ${PGHOST}:${PGPORT}, no docker compose, identical counts ($(sed -n 's/^All \([0-9]*\) suites passed (\(.*\))\./\1 suites: \2/p' "$W/counts1")), identical state ($(wc -l < "$W/state1" | tr -d ' ') facts)"
