#!/usr/bin/env bash
# Interrupt proof: start a FULL gate run, send SIGINT while mutants are running, then assert
#   1. the gate exits 130, and
#   2. no database named <this run's prefix>_* remains, and no session is left in one.
# Needs the standard PG* env vars (superuser). Run from anywhere; it finds the repository root.
# Job control (set -m) gives the background gate default SIGINT handling; without it a non-interactive
# shell starts background jobs with SIGINT ignored and the signal could never be delivered.
set -u
SIG="${1:-INT}"   # INT (expect 130) or HUP (expect 129) or TERM (expect 130)
case "$SIG" in INT|TERM) WANT=130 ;; HUP) WANT=129 ;; *) echo "usage: run.sh [INT|HUP|TERM]"; exit 64 ;; esac
cd "$(dirname "$0")/../../../.." || exit 99
OUT="$(mktemp -d "${TMPDIR:-/tmp}/mg-interrupt.XXXXXX")" || { echo "cannot create a temp dir"; exit 99; }
set -m
db/tests/mutation_gate.sh --out-root "$OUT" > "$OUT/stdout.txt" 2>&1 &
PID=$!
for _ in $(seq 1 240); do
  grep -q '==> mutating' "$OUT/stdout.txt" 2>/dev/null && break
  sleep 0.5
done
sleep 4   # let mutants be in flight
echo "sending SIG$SIG to gate pid $PID mid-run"
kill -"$SIG" "$PID"
wait "$PID"; rc=$?
PREFIX="$(sed -n 's/^ *database prefix for this run: //p' "$OUT/stdout.txt" | head -1)"
echo "gate exit code: $rc (expected $WANT)"
echo "run prefix: $PREFIX"
if [[ -z "$PREFIX" ]]; then echo "no run prefix found in the gate output; refusing to query"; tail -5 "$OUT/stdout.txt"; echo "INTERRUPT PROOF: FAIL"; exit 1; fi
sleep 2
left="$(psql -X -At -d "${GATE_ADMIN_DB:-postgres}" -c "select count(*) from pg_database where starts_with(datname, '${PREFIX}')")"
sess="$(psql -X -At -d "${GATE_ADMIN_DB:-postgres}" -c "select count(*) from pg_stat_activity where starts_with(datname, '${PREFIX}')")"
echo "databases left with that prefix: $left (expected 0)"
echo "sessions left in them: $sess (expected 0)"
echo "---- last lines of the interrupted run ----"
tail -4 "$OUT/stdout.txt"
if [[ "$rc" -eq "$WANT" && "$left" == 0 && "$sess" == 0 && -n "$PREFIX" ]]; then echo "INTERRUPT PROOF: PASS"; exit 0; fi
echo "INTERRUPT PROOF: FAIL"; exit 1
