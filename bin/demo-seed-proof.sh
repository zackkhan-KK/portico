#!/usr/bin/env bash
# W10 evidence: the demo profile of tests/E2eProvision, and proof that the e2e profile is unchanged. Writes artifacts/demo-seed/<short sha>-proof.log; its first line is `git rev-parse HEAD`.
#   bin/demo-seed-proof.sh [BASE_SHA]        (BASE_SHA: the commit whose tests/E2eProvision is the baseline; default is main at the time W10 was made)
#
# It starts ITS OWN throwaway Postgres: `docker run --rm` named portico-demo-<random>, published on 127.0.0.1 only, a random password. It stops that container, by id, on exit, and touches no
# other container. Needs: docker, dotnet, psql, git, openssl, shasum. (Docker needs the sandbox lifted: that is a permission decision for whoever runs this, not something the script works around.)
#
# What it does, in order (each step prints PASS or FAIL; the exit status is the number of FAILs):
#   1  setup.sh, twice, on the throwaway cluster (DB=portico_e2e): the migrations, the Lake Forest seed and every db suite, both times.
#   2  The BASELINE provisioner (BASE_SHA's tests/E2eProvision, built from `git archive`) provisions database A with the e2e profile; THIS tree's provisioner, `--profile e2e` and with no
#      --profile at all, provisions database B and C. Their rows (bin/demo-seed-e2e-rows.sql) and their accounts JSON (ids and TOTP secrets masked, passwords kept) must be IDENTICAL.
#   3  This tree's `--profile demo` provisions database B twice. The e2e rows in B must STILL equal A's. The demo summary is logged with every password and TOTP secret redacted,
#      and the script then checks that no secret it was shown is anywhere in the log. The demo's rows are counted from the database.
#      It then simulates a rehearsal of flow 2 and 3 (an account on the migrated mailbox, a claim token, a decided application, an edited phone) and runs the demo again: the
#      demo must be restored. A run with --out must warn and write nothing; every demo run's working directory is an empty directory that must still be empty.
#   4  Refusals: the demo profile on a database without the marker, on non-loopback hosts (before any connection), and an unknown --profile, all stop.
# Every path in the log is relative or a basename: the worktree and temp directories are cut from the output (scrub, below). No recursive delete anywhere; scratch is left.
set -uo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
ROOT="$PWD"
HEAD_SHA="$(git rev-parse HEAD)"
BASE="${1:-5ae64c7d0dafde72217cdc45e92986e35c984321}"
LOG_DIR="$ROOT/artifacts/demo-seed"
LOG="$LOG_DIR/${HEAD_SHA:0:8}-proof.log"
mkdir -p "$LOG_DIR"

main() {
  echo "$HEAD_SHA"
  echo "baseline $BASE; tree state (src tests db bin): $( [[ -z "$(git status --porcelain -- src tests db bin)" ]] && echo clean || echo DIRTY )"
  echo "started $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  fails=0
  pass() { echo "PASS  $*"; }
  fail() { echo "FAIL  $*"; fails=$((fails + 1)); }

  WORK="$(mktemp -d "${TMPDIR:-/tmp}/portico-demo-proof.XXXXXX")"
  PW="$(openssl rand -hex 16)"
  CID=""
  # The container id is written to a file the caller reads after this function's pipeline has closed, because the caller stops the container (by id) and removes WORK:
  # an EXIT trap inside a pipeline's subshell is not reliable across bash versions.
  echo "$WORK" > "$STATE_DIR/work"

  # ---- the container: ours, loopback only, random password, random port -----------------------
  PORT=""
  for attempt in 1 2 3 4 5; do
    try_port=$((20000 + RANDOM % 20000))
    NAME="portico-demo-$(openssl rand -hex 4)"
    if CID="$(docker run -d --rm --name "$NAME" -e POSTGRES_PASSWORD="$PW" -p "127.0.0.1:${try_port}:5432" postgres:16-alpine 2> "$WORK/docker.err")"; then PORT="$try_port"; break; fi
    CID=""
  done
  [[ -n "$PORT" ]] || { echo "could not start a throwaway container"; cat "$WORK/docker.err"; return 1; }
  echo "$CID" > "$STATE_DIR/cid"
  echo "container $NAME (${CID:0:12}) on 127.0.0.1:$PORT"
  export PGHOST=127.0.0.1 PGPORT="$PORT" PGUSER=postgres PGPASSWORD="$PW"
  ready=0
  for _ in $(seq 1 60); do
    if psql -X -Atq -d postgres -c 'select 1' > /dev/null 2>&1; then ready=$((ready + 1)); [[ $ready -ge 2 ]] && break; else ready=0; fi
    sleep 1
  done
  [[ $ready -ge 2 ]] || { echo "postgres did not become ready"; return 1; }
  bin/mark-throwaway-cluster.sh

  # ---- 1. setup.sh, twice ---------------------------------------------------------------------
  for run in 1 2; do
    if DB=portico_e2e ./setup.sh >"$WORK/setup$run.log" 2>&1; then pass "setup.sh run $run: $(tail -n 2 "$WORK/setup$run.log" | head -n 1)"; else fail "setup.sh run $run"; tail -n 25 "$WORK/setup$run.log"; fi
  done

  # ---- builds ---------------------------------------------------------------------------------
  mkdir -p "$WORK/base" "$WORK/keys"
  git archive "$BASE" src design tests/E2eProvision global.json | tar -x -C "$WORK/base"
  if dotnet build "$WORK/base/tests/E2eProvision" -nologo -v q -o "$WORK/base-out" > "$WORK/build-base.log" 2>&1; then pass "baseline provisioner built from $BASE"; else fail "baseline build"; tail -n 20 "$WORK/build-base.log"; fi
  if dotnet build tests/E2eProvision -nologo -v q -o "$WORK/new-out" > "$WORK/build-new.log" 2>&1; then pass "current provisioner built from $HEAD_SHA"; else fail "current build"; tail -n 20 "$WORK/build-new.log"; fi

  new_db() { # name, marked?
    psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "create database $1"
    [[ "${2:-marked}" == marked ]] && psql -X -q -v ON_ERROR_STOP=1 -d postgres -c "comment on database $1 is 'portico:e2e-throwaway'"
    for f in db/migrations/*.sql; do PGOPTIONS='-c client_min_messages=warning' psql -X -q -v ON_ERROR_STOP=1 -d "$1" -f "$f" || return 1; done
    psql -X -q -v ON_ERROR_STOP=1 -d "$1" -f db/seed/001_lakeforest.sql
  }
  cs() { echo "Host=127.0.0.1;Port=$PORT;Database=$1;Username=postgres;Password=$PW"; }
  mask() { # accounts JSON or stdout: GUIDs and TOTP secrets masked, passwords and everything else kept
    sed -E 's/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/<guid>/g; s/("totpSecret": ")[A-Z2-7]+/\1<totp>/; s#accounts written to .*#accounts written to <out>#'
  }
  rows() { psql -X -q -d "$1" -f bin/demo-seed-e2e-rows.sql; }

  new_db portico_cmp_a && new_db portico_cmp_b && new_db portico_cmp_c || { fail "could not build the comparison databases"; return 1; }

  # ---- 2. baseline e2e vs this tree's e2e -----------------------------------------------------
  PORTICO_E2E_DB="$(cs portico_cmp_a)" dotnet "$WORK/base-out/E2eProvision.dll" --keys "$WORK/keys" --port 7443 --out "$WORK/a.json" > "$WORK/a.out" 2>&1 || { fail "baseline provisioner failed"; cat "$WORK/a.out"; }
  PORTICO_E2E_DB="$(cs portico_cmp_b)" dotnet "$WORK/new-out/E2eProvision.dll" --profile e2e --keys "$WORK/keys" --port 7443 --out "$WORK/b.json" > "$WORK/b.out" 2>&1 || { fail "--profile e2e failed"; cat "$WORK/b.out"; }
  PORTICO_E2E_DB="$(cs portico_cmp_c)" dotnet "$WORK/new-out/E2eProvision.dll" --keys "$WORK/keys" --port 7443 --out "$WORK/c.json" > "$WORK/c.out" 2>&1 || { fail "default profile failed"; cat "$WORK/c.out"; }
  mask < "$WORK/a.out" > "$WORK/a.out.n"; mask < "$WORK/b.out" > "$WORK/b.out.n"; mask < "$WORK/c.out" > "$WORK/c.out.n"
  mask < "$WORK/a.json" > "$WORK/a.json.n"; mask < "$WORK/b.json" > "$WORK/b.json.n"; mask < "$WORK/c.json" > "$WORK/c.json.n"
  rows portico_cmp_a > "$WORK/a.rows"; rows portico_cmp_b > "$WORK/b.rows"; rows portico_cmp_c > "$WORK/c.rows"
  echo "baseline stdout (masked): $(cat "$WORK/a.out.n")"
  echo "baseline accounts JSON keys and passwords (masked):"; grep -E '"(email|password|totpSecret|otherTenantBaseURL)"' "$WORK/a.json.n" | sed 's/^/    /'
  echo "row dump: $(wc -l < "$WORK/a.rows" | tr -d ' ') lines, sha256 $(shasum -a 256 "$WORK/a.rows" | cut -c1-16)..."
  for pair in "b:--profile e2e" "c:no --profile"; do
    k="${pair%%:*}"; label="${pair#*:}"
    for kind in out.n json.n rows; do
      if cmp -s "$WORK/a.$kind" "$WORK/$k.$kind"; then pass "e2e unchanged ($label): $kind identical to baseline ($(shasum -a 256 "$WORK/$k.$kind" | cut -c1-16)...)"; else fail "e2e CHANGED ($label): $kind differs"; diff "$WORK/a.$kind" "$WORK/$k.$kind" | head -n 20; fi
    done
  done

  # ---- 3. the demo profile --------------------------------------------------------------------
  # The demo's stdout holds passwords: it is kept in shell variables, never in a file.
  # It runs with its working directory set to an EMPTY directory, which must still be empty afterwards: the demo profile writes no file anywhere.
  EMPTY="$WORK/empty-cwd"; mkdir "$EMPTY"
  demo() { ( cd "$EMPTY" && PORTICO_E2E_DB="$(cs portico_cmp_b)" dotnet "$WORK/new-out/E2eProvision.dll" --profile demo --keys "$WORK/keys" --port 7443 "$@" 2>&1 ); }
  DEMO1="$(demo)" && pass "demo profile run 1" || { fail "demo profile run 1"; echo "$DEMO1"; }
  snap() { psql -X -Atq -d portico_cmp_b -c "select (select count(*) from staff_user where tenant_id = t.id), (select count(*) from business_account where tenant_id = t.id), (select count(*) from business where tenant_id = t.id), (select count(*) from submission where tenant_id = t.id), (select count(*) from submission_note where tenant_id = t.id), (select count(*) from audit_event where tenant_id = t.id), (select count(*) from form_definition where tenant_id = t.id) from tenant t where t.slug = 'larkmoor'"; }
  s1="$(snap)"
  DEMO2="$(demo)" && pass "demo profile run 2" || { fail "demo profile run 2"; echo "$DEMO2"; }
  s2="$(snap)"
  echo "demo tenant rows (staff|accounts|businesses|submissions|notes|audit|forms): after run 1 = $s1, after run 2 = $s2"
  [[ "$s1" == "$s2" ]] && pass "demo profile is idempotent: a second run added no rows" || fail "demo second run changed row counts"
  [[ "$s1" == "3|1|8|7|3|11|2" ]] && pass "demo rows are 3 staff, 1 business account, 8 businesses, 7 applications, 3 notes, 11 audit events, 2 forms" || fail "demo row counts are not what the walkthrough needs: $s1"
  echo "demo applications by state:"; psql -X -Atq -d portico_cmp_b -c "select s.status, count(*) from submission s join tenant t on t.id = s.tenant_id where t.slug = 'larkmoor' group by 1 order by 1" | sed 's/^/    /'
  echo "demo summary as printed (passwords and TOTP secrets redacted by this script):"
  echo "$DEMO1" | sed -E 's/^( +(password|TOTP) +).*/\1<redacted>/' | sed 's/^/    /'

  # A rehearsal of flow 2, as the claim page leaves it: an account on the migrated business's mailbox, linked, with a claim token; and the phone edited. Then a re-run.
  psql -X -q -v ON_ERROR_STOP=1 -d portico_cmp_b -c "with t as (select id from tenant where slug = 'larkmoor'), a as (insert into business_account (tenant_id, email, password_hash, email_verified_at, status) select id, 'hello@juniper-thread.example.com', 'x', now(), 'active' from t returning id, tenant_id) update business b set account_id = a.id, contact_phone = '(555) 010-0199' from a where b.tenant_id = a.tenant_id and b.legal_name = 'Juniper & Thread Studio'"
  psql -X -q -v ON_ERROR_STOP=1 -d portico_cmp_b -c "insert into claim_token (tenant_id, business_id, token_hash, expires_at, consumed_at) select tenant_id, id, md5('rehearsal'), now() + interval '1 day', now() from business where legal_name = 'Juniper & Thread Studio' and tenant_id = (select id from tenant where slug = 'larkmoor')"
  psql -X -q -v ON_ERROR_STOP=1 -d portico_cmp_b -c "update submission set status = 'accepted', reviewed_at = now() where tenant_id = (select id from tenant where slug = 'larkmoor') and status = 'submitted' and reference = (select min(reference) from submission where status = 'submitted' and tenant_id = (select id from tenant where slug = 'larkmoor'))"
  echo "after the simulated rehearsal: $(psql -X -Atq -d portico_cmp_b -c "select (select count(*) from business_account where email = 'hello@juniper-thread.example.com'), (select count(*) from claim_token), (select count(*) from submission s join tenant t on t.id = s.tenant_id where t.slug = 'larkmoor' and s.status = 'submitted')") (juniper accounts | claim tokens | submitted applications)"
  DEMO3="$(demo)" && pass "demo profile run 3 (a re-run after the simulated rehearsal)" || { fail "demo profile run 3"; echo "$DEMO3"; }
  after="$(psql -X -Atq -d portico_cmp_b -c "select (select count(*) from business_account where email = 'hello@juniper-thread.example.com'), (select count(*) from claim_token), (select count(*) from submission s join tenant t on t.id = s.tenant_id where t.slug = 'larkmoor' and s.status = 'submitted'), (select contact_phone from business where legal_name = 'Juniper & Thread Studio' and account_id is null and tenant_id = (select id from tenant where slug = 'larkmoor'))")"
  [[ "$after" == "0|0|3|(555) 010-0105" ]] && pass "a re-run restored flow 2 (no account on the migrated mailbox, no claim tokens, phone back) and flow 3 (3 applications submitted again): $after" || fail "a re-run did not restore the demo: $after"
  [[ "$(snap)" == "$s1" ]] && pass "and the demo tenant's row counts are the seeded ones again" || fail "row counts after the re-run differ from the seeded ones"

  # --out is not used by the demo profile: it says so, and writes nothing.
  DEMO4="$(demo --out "$WORK/must-not-exist.json")" && pass "demo profile with --out given (run 4)" || { fail "demo profile run 4"; echo "$DEMO4"; }
  if echo "$DEMO4" | grep -q "Warning: --out is ignored by the demo profile" && [[ ! -e "$WORK/must-not-exist.json" ]]; then pass "--out with the demo profile warns that it is ignored and creates no file"; else fail "--out with the demo profile did not warn, or a file was created"; fi
  [[ -z "$(ls -A "$EMPTY")" ]] && pass "the working directory of all four demo runs is still empty: nothing was written beside the process" || fail "the demo profile wrote into its working directory: $(ls -A "$EMPTY")"

  { echo "$DEMO1"; echo "$DEMO2"; echo "$DEMO3"; echo "$DEMO4"; } | grep -E '^ +(password|TOTP) ' | sed -E 's/^ +(password|TOTP) +//' > "$SECRETS"
  n_secrets="$(wc -l < "$SECRETS" | tr -d ' ')"
  [[ "$n_secrets" == 28 ]] && pass "the demo printed $n_secrets secrets over four runs (4 passwords and 3 TOTP secrets per run), each to stdout" || fail "expected 28 printed secrets, saw $n_secrets"
  [[ "$(sort -u "$SECRETS" | wc -l | tr -d ' ')" == "$n_secrets" ]] && pass "no printed secret repeated, within a run or between runs" || fail "a secret repeated"
  rows portico_cmp_b > "$WORK/b2.rows"
  cmp -s "$WORK/a.rows" "$WORK/b2.rows" && pass "e2e rows still identical to the baseline after two demo runs in the same database" || { fail "the demo profile changed an e2e row"; diff "$WORK/a.rows" "$WORK/b2.rows" | head -n 20; }
  [[ "$(ls "$WORK"/*.json | wc -l | tr -d ' ')" == 3 ]] && pass "the demo profile wrote no accounts file (only the three e2e runs did)" || fail "an unexpected accounts file exists"

  # ---- 4. refusals ----------------------------------------------------------------------------
  new_db portico_cmp_unmarked unmarked || fail "could not build the unmarked database"
  PORTICO_E2E_DB="$(cs portico_cmp_unmarked)" dotnet "$WORK/new-out/E2eProvision.dll" --profile demo --keys "$WORK/keys" > "$WORK/refuse.out" 2>&1
  rc=$?
  if [[ $rc -ne 0 ]] && grep -q "not marked as a throwaway" "$WORK/refuse.out" && [[ "$(psql -X -Atq -d portico_cmp_unmarked -c 'select count(*) from tenant where slug = $$larkmoor$$')" == 0 ]]; then pass "demo profile refuses a database without the marker (exit $rc), and wrote nothing"; else fail "demo profile did not refuse an unmarked database (exit $rc)"; fi
  for host in 192.0.2.10 db.example.com; do
    PORTICO_E2E_DB="Host=$host;Database=portico;Username=postgres;Password=not-a-real-password" dotnet "$WORK/new-out/E2eProvision.dll" --profile demo --keys "$WORK/keys" > "$WORK/remote.out" 2>&1
    rc=$?
    if [[ $rc -ne 0 ]] && grep -q "is not this machine" "$WORK/remote.out"; then pass "demo profile refuses a non-loopback host ($host) before connecting (exit $rc)"; else fail "demo profile did not refuse the non-loopback host $host (exit $rc)"; fi
  done
  PORTICO_E2E_DB="$(cs portico_cmp_b)" dotnet "$WORK/new-out/E2eProvision.dll" --profile nonsense --keys "$WORK/keys" > "$WORK/bad.out" 2>&1
  rc=$?
  if [[ $rc -ne 0 ]] && grep -q "must be 'e2e' or 'demo'" "$WORK/bad.out"; then pass "an unknown --profile is refused (exit $rc)"; else fail "unknown --profile not refused"; fi

  echo "finished $(date -u +%Y-%m-%dT%H:%M:%SZ); FAIL count $fails"
  return "$fails"
}

# The secrets the demo printed go to a file OUTSIDE the work directory, so that after the pipeline has closed the log they can be searched for in it.
SECRETS="$(mktemp "${TMPDIR:-/tmp}/portico-demo-secrets.XXXXXX")"
trap 'rm -f "$SECRETS"' EXIT
STATE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/portico-demo-state.XXXXXX")"
# What reaches the log names no directory of this machine: the worktree and the temp directory are cut from every path, so a path is relative or a basename.
scrub() { sed -E -e "s#${ROOT}/##g" -e "s#${ROOT#/private}/##g" -e 's#(/private)?/var/folders/[^/ ]+/[^/ ]+/T/+##g' -e "s#(/private)?${TMPDIR:-/tmp}/+##g"; }
main 2>&1 | scrub | tee "$LOG"
status="${PIPESTATUS[0]}"
# Stop OUR container, by the id it printed, and nothing else. (No recursive delete anywhere in this script: the scratch directory is left, and named in the log.)
if [[ -s "$STATE_DIR/cid" ]]; then
  cid="$(cat "$STATE_DIR/cid")"
  if docker stop "$cid" > /dev/null 2>&1; then echo "stopped container ${cid:0:12} (by id)" | tee -a "$LOG"; else echo "FAIL  could not stop container ${cid:0:12}" | tee -a "$LOG"; status=$((status + 1)); fi
fi
[[ -s "$STATE_DIR/work" ]] && echo "scratch directory left in the temp directory as $(basename "$(cat "$STATE_DIR/work")") (throwaway data only: the e2e fixture passwords and a key ring for a database that no longer exists; no demo secret is in it)" | tee -a "$LOG"
if [[ -s "$SECRETS" ]] && grep -F -q -f "$SECRETS" "$LOG"; then
  echo "FAIL  the log holds a password or TOTP secret the demo printed" | tee -a "$LOG"; status=$((status + 1))
elif [[ -s "$SECRETS" ]]; then
  echo "PASS  none of the $(wc -l < "$SECRETS" | tr -d ' ') printed passwords and TOTP secrets is in this log" | tee -a "$LOG"
else
  echo "FAIL  no secrets were captured, so the log could not be checked" | tee -a "$LOG"; status=$((status + 1))
fi
rm -f "$STATE_DIR/cid" "$STATE_DIR/work" "$SECRETS"
rmdir "$STATE_DIR"
exit "$status"
