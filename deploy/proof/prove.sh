#!/usr/bin/env bash
# Local proofs for the deployment (deploy/README.md says what each one shows). Nothing is deployed anywhere: this builds the images, brings the stack
# up under its OWN Compose project name on loopback ports, and tears it down. Every log starts with `git rev-parse HEAD`.
#
#   deploy/proof/prove.sh <step> [args]
#   steps: up | migrate-twice | ledger | refuse <config key>... | clamd-down | backup-restore | down
#   env:   PROOF_PROJECT (default portico-proof)   PROOF_DIR (secrets and certificate; default $TMPDIR/portico-proof/<project>)
#          PROOF_PORT (app, default 7870)  PROOF_DBPORT (database, default 55876)  PROOF_TAG (image tag, default local)
#          PROOF_SRC (the source tree to build; default this repository. A git archive of another branch works: it needs only to contain
#          db/, src/, design/, global.json and a copy of deploy/ )   PROOF_LABEL (what the tree is, written into every log)
#          PROOF_OUT (log directory, default artifacts/w6/deploy-1)   PROOF_LOG (log file name; default <step>)
# Needs docker, node (the served Playwright run), psql is NOT needed on the host.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PROJECT="${PROOF_PROJECT:-portico-proof}"
DIR="${PROOF_DIR:-${TMPDIR:-/tmp}/portico-proof/$PROJECT}"
PORT="${PROOF_PORT:-7870}"; DBPORT="${PROOF_DBPORT:-55876}"; TAG="${PROOF_TAG:-local}"
SRC="${PROOF_SRC:-$ROOT}"; LABEL="${PROOF_LABEL:-this repository}"
OUT="${PROOF_OUT:-$ROOT/artifacts/w6/deploy-1}"; mkdir -p "$OUT"
step="${1:-}"; shift || true
LOG="$OUT/${PROOF_LOG:-$step}.txt"

dc() {
  PORTICO_SRC="$SRC" PORTICO_TAG="$TAG" docker compose -p "$PROJECT" -f "$ROOT/deploy/compose.yaml" -f "$ROOT/deploy/compose.proof.yaml" --env-file "$DIR/env" "$@"
}
envval() { sed -n "s/^$1=//p" "$DIR/env"; }
header() {
  git -C "$ROOT" rev-parse HEAD
  echo "step: $step; source tree: $LABEL; project $PROJECT; app 127.0.0.1:$PORT; db 127.0.0.1:$DBPORT; $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo
}
ensure_env() { [[ -f "$DIR/env" ]] || "$ROOT/deploy/proof/make-env.sh" "$DIR" "$PROJECT" "$PORT" "$DBPORT" > /dev/null; }
sanitise() { sed -E "s#$ROOT#<repo>#g; s#$DIR#<proof-dir>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g"; }
psql_db() { docker exec -e PGPASSWORD="$(envval POSTGRES_PASSWORD)" "${PROJECT}-db-1" psql -X -At -U postgres -d "$(envval POSTGRES_DB)" "$@"; }
app_health() { docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-app-1" 2>/dev/null; }
wait_health() {   # wait_health <want> <seconds>
  local i; for ((i = 0; i < $2; i += 3)); do [[ "$(app_health)" == "$1" ]] && return 0; sleep 3; done; return 1
}
served_env() {    # the environment the served Playwright specs run with (same as the CI app job)
  export PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_IGNORE_HTTPS_ERRORS=1 CI=1
  export DATABASE_URL="postgresql://postgres:$(envval POSTGRES_PASSWORD)@127.0.0.1:$DBPORT/$(envval POSTGRES_DB)"
  unset PORTICO_STRICT_SURFACES PORTICO_OUTBOX_PATH PORTICO_TEST_ACCOUNTS
}
playwright_ledger() {   # authz + e2e in ledger mode, then the skip-ledger check
  served_env
  ( cd "$ROOT/tests" && npx playwright test --project=authz --project=e2e 2>&1 | sed -E 's/ \([0-9.]+m?s\)//' | tail -6
    echo "---- skips:check"; npm run -s skips:check -- test-results/results.json 2>&1 | tail -4; echo "skips:check exit=${PIPESTATUS[0]}" )
}

case "$step" in
  env) ensure_env; echo "ok" ;;

  up)
    ensure_env
    {
      header
      echo "### from clean: down -v, then up -d --build --wait"
      dc down -v --remove-orphans 2>&1 | tail -3
      dc up -d --build --wait 2>&1 | grep -E "Healthy|Started|Exited|Error|error|unhealthy" | sort -u
      echo; echo "### services"; dc ps -a --format 'table {{.Service}}\t{{.State}}\t{{.Health}}\t{{.ExitCode}}'
      echo; echo "### migrate"; dc logs migrate 2>&1 | sed 's/^migrate-1  | //'
      echo; echo "### app container hardening"
      docker inspect -f 'user={{.Config.User}} read_only={{.HostConfig.ReadonlyRootfs}} cap_drop={{.HostConfig.CapDrop}} security_opt={{.HostConfig.SecurityOpt}} health={{.State.Health.Status}}' "${PROJECT}-app-1"
      docker exec "${PROJECT}-app-1" sh -c 'id; echo "-- write to the image:"; touch /app/x 2>&1; echo "-- write to /tmp:"; touch /tmp/x && echo ok; echo "-- volumes:"; ls -ld /data/attachments /data/keys /data/outbox; for d in attachments keys outbox; do touch /data/$d/.w && rm /data/$d/.w && echo "/data/$d writable"; done; echo "-- root fs:"; mount | awk "\$3==\"/\" {print \$1, \$3, \$6}" | cut -c1-40'
      echo; echo "### the health check sends a tenant Host and needs clamd"
      echo "healthcheck.sh exit: $(docker exec "${PROJECT}-app-1" /usr/local/bin/healthcheck.sh >/dev/null 2>&1; echo $?)"
      echo "PORTICO_HEALTH_HOST=$(envval PORTICO_HEALTH_HOST)"
      echo; echo "### the base compose file publishes the database? (it must not)"
      PORTICO_SRC="$SRC" docker compose -p "$PROJECT" -f "$ROOT/deploy/compose.yaml" --env-file "$DIR/env" config --format json 2>/dev/null \
        | node -e 'const c=JSON.parse(require("fs").readFileSync(0,"utf8")); for (const [n,s] of Object.entries(c.services)) console.log(n.padEnd(8), "ports:", JSON.stringify((s.ports||[]).map(p=>p.published+"->"+p.target)))'
      echo; echo "### volumes and images of this project"
      docker volume ls --filter "label=com.docker.compose.project=$PROJECT" --format '{{.Name}}'
      docker images --format '{{.Repository}}:{{.Tag}} {{.Size}}' | grep -E "^portico-(app|migrate):$TAG"
    } 2>&1 | sanitise > "$LOG"
    tail -25 "$LOG" ;;

  migrate-twice)
    ensure_env
    {
      header
      echo "### the stack is up; the migration job runs two more times against the same database"
      a="$(psql_db -c "select count(*) from information_schema.tables where table_schema='public'")"; echo "tables before: $a"
      m0="$(dc logs migrate 2>&1 | sed -n 's/.*schema md5 //p' | tail -1)"; echo "schema md5 after the first run (from up): $m0"
      for i in 1 2; do
        echo "-- run $i"; out="$(dc run --rm migrate 2>&1)"; echo "$out" | grep -E "migrate ok|migrate:|ERROR" ; echo "exit=$?"
        eval "m$i=\"\$(echo \"\$out\" | sed -n 's/.*schema md5 //p' | tail -1)\""
      done
      echo; echo "md5: first=$m0 second=$m1 third=$m2"
      [[ -n "$m0" && "$m0" == "$m1" && "$m1" == "$m2" ]] && echo "MIGRATE TWICE: PASS (schema unchanged by two more runs)" || echo "MIGRATE TWICE: FAIL"
      echo "tables after: $(psql_db -c "select count(*) from information_schema.tables where table_schema='public'")"
      echo "roles that may log in: $(psql_db -c "select string_agg(rolname, ', ' order by rolname) from pg_roles where rolname like 'portico\_%' and rolcanlogin")"
      echo "application roles with SUPERUSER or BYPASSRLS: $(psql_db -c "select count(*) from pg_roles where rolname like 'portico\_%' and (rolsuper or rolbypassrls)")"
    } 2>&1 | sanitise > "$LOG"
    tail -8 "$LOG" ;;

  ledger)
    ensure_env
    { header; echo "### authz + e2e, ledger mode (CI=1, no strict), against the composed app over HTTPS"; playwright_ledger; } 2>&1 | sanitise > "$LOG"
    tail -8 "$LOG" ;;

  refuse)
    ensure_env
    # Each key in turn: the app container gets the whole configuration of the stack EXCEPT that key (omitted, not emptied) and must refuse to start,
    # naming the key. The configuration is read from Compose itself, so it cannot drift from compose.yaml.
    {
      header
      echo "### refuse to start outside Development when ONE setting is missing (image portico-app:$TAG)"
      PORTICO_SRC="$SRC" PORTICO_TAG="$TAG" docker compose -p "$PROJECT" -f "$ROOT/deploy/compose.yaml" -f "$ROOT/deploy/compose.proof.yaml" --env-file "$DIR/env" config --format json 2>/dev/null > "$DIR/config.json"
      node -e '
        const c = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8")).services.app.environment;
        // health-check settings are not the app'"'"'s, and the proof runs over plain HTTP (no certificate is mounted into these throwaway containers)
        const skip = new Set(["PORTICO_HEALTH_HOST", "PORTICO_REQUIRE_SCANNER", "PORTICO_HEALTH_SCHEME", "ASPNETCORE_URLS", "ASPNETCORE_Kestrel__Certificates__Default__Path", "ASPNETCORE_Kestrel__Certificates__Default__Password"]);
        for (const [k, v] of Object.entries(c)) if (!skip.has(k)) console.log(k + "=" + v);
        console.log("ASPNETCORE_URLS=http://+:8080");
      ' "$DIR/config.json" > "$DIR/app.env"
      fails=0
      # Sanity first: with everything present the app must get past configuration (it then needs the database; the stack is up for that).
      for key in "$@"; do
        envname="${key//:/__}"
        grep -v "^$envname=" "$DIR/app.env" > "$DIR/app.minus.env"
        grep -q "^$envname=" "$DIR/app.env" || { echo "$key: not part of this tree's configuration (compose passes $envname; the tree ignores it)"; }
        cid="$(docker run -d --network "${PROJECT}_internal" --env-file "$DIR/app.minus.env" --read-only --tmpfs /tmp:mode=1777 \
               -v "${PROJECT}_keys:/data/keys" -v "${PROJECT}_attachments:/data/attachments" -v "${PROJECT}_outbox:/data/outbox" "portico-app:$TAG")"
        for _ in $(seq 1 25); do [[ "$(docker inspect -f '{{.State.Running}}' "$cid")" == false ]] && break; sleep 2; done
        running="$(docker inspect -f '{{.State.Running}}' "$cid")"; code="$(docker inspect -f '{{.State.ExitCode}}' "$cid")"
        res="$(docker logs "$cid" 2>&1)"; docker rm -f "$cid" > /dev/null
        if [[ "$running" == false && "$code" != 0 ]] && grep -q "$key" <<< "$res"; then verdict="REFUSES (exit $code, names $key)"; else verdict="DOES NOT REFUSE (still running: $running, exit $code)"; fails=$((fails + 1)); fi
        echo; echo "-- without $key: $verdict"; grep -m2 -E "$key|Unhandled exception|Now listening" <<< "$res" | cut -c1-240
      done
      echo; echo "REFUSE: $([[ $fails -eq 0 ]] && echo "PASS (every listed setting refuses when missing)" || echo "$fails setting(s) do NOT refuse")"
    } 2>&1 | sanitise > "$LOG"
    grep -E "^-- without|^REFUSE" "$LOG" ;;

  down) dc down -v --remove-orphans 2>&1 | tail -3 ;;

  *) sed -n '2,14p' "$0"; exit 64 ;;
esac
