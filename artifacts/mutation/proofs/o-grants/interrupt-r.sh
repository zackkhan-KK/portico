#!/usr/bin/env bash
# Interrupt proof for grant class R (alter role ... bypassrls). Role attributes are CLUSTER-WIDE, so a gate that dies while one is flipped would
# leave portico_app able to bypass RLS in every database on the cluster. This proof:
#   1. starts the gate on the single R mutant "portico_app" with a fixture suite that sleeps only while portico_app has BYPASSRLS,
#   2. waits until the gate is inside the R phase AND the attribute is observed true from a separate session (the mutation is live),
#   3. sends SIG<INT|HUP|TERM> to the gate,
#   4. asserts the exit code (130, or 129 for HUP), that no databases or sessions of the run remain, and that all four roles are back to the
#      BYPASSRLS value they had before the run (false).
# Needs the standard PG* env vars (superuser, throwaway Postgres 16: it flips a role attribute on the cluster it is pointed at).
set -u
SIG="${1:-INT}"
case "$SIG" in INT|TERM) WANT=130 ;; HUP) WANT=129 ;; *) echo "usage: interrupt-r.sh [INT|HUP|TERM]"; exit 64 ;; esac
cd "$(dirname "$0")/../../../.." || exit 99
ADMIN="${GATE_ADMIN_DB:-postgres}"
rolesql="select string_agg(rolname || '=' || rolbypassrls::text, ' ' order by rolname) from pg_roles where rolname in ('portico_app','portico_auth','portico_definer','portico_scanner')"
OUT="$(mktemp -d "${TMPDIR:-/tmp}/mg-grants-int.XXXXXX")" || { echo "cannot create a temp dir"; exit 99; }
set -m
"${MG_GATE:-db/tests/mutation_gate.sh}" --setup-file artifacts/mutation/proofs/o-grants/fixture/setup-o-sleep.sh --only-grant portico_app --out-root "$OUT" > "$OUT/stdout.txt" 2>&1 &
PID=$!
live=no
for _ in $(seq 1 240); do
  if grep -q '==> class R' "$OUT/stdout.txt" 2>/dev/null; then
    flag="$(psql -X -At -d "$ADMIN" -c "select rolbypassrls from pg_roles where rolname = 'portico_app'" 2>/dev/null)"
    if [[ "$flag" == t ]]; then live=yes; break; fi
  fi
  sleep 0.5
done
echo "mutation live (portico_app bypassrls observed true from another session): $live"
if [[ "$live" != yes ]]; then kill -KILL "$PID" 2>/dev/null; echo "the R mutant never became live; refusing to claim anything"; tail -5 "$OUT/stdout.txt"; echo "GRANT INTERRUPT PROOF: FAIL"; exit 1; fi
echo "roles while live: $(psql -X -At -d "$ADMIN" -c "$rolesql")"
echo "sending SIG$SIG to gate pid $PID"
kill -"$SIG" "$PID"
wait "$PID"; rc=$?
PREFIX="$(sed -n 's/^ *database prefix for this run: //p' "$OUT/stdout.txt" | head -1)"
echo "gate exit code: $rc (expected $WANT)"
sleep 2
left="$(psql -X -At -d "$ADMIN" -c "select count(*) from pg_database where starts_with(datname, '${PREFIX:-no-such-prefix}')")"
sess="$(psql -X -At -d "$ADMIN" -c "select count(*) from pg_stat_activity where starts_with(datname, '${PREFIX:-no-such-prefix}')")"
after="$(psql -X -At -d "$ADMIN" -c "$rolesql")"
echo "databases left: $left (expected 0); sessions left: $sess (expected 0)"
echo "roles after the interrupted run: $after"
echo "---- last lines of the interrupted run ----"
tail -4 "$OUT/stdout.txt"
if [[ "$rc" -eq "$WANT" && "$left" == 0 && "$sess" == 0 && -n "$PREFIX" && "$after" != *"=true"* ]]; then echo "GRANT INTERRUPT PROOF: PASS"; exit 0; fi
echo "GRANT INTERRUPT PROOF: FAIL"; exit 1
