#!/usr/bin/env bash
# Local proofs for the deployment (deploy/README.md says what each one shows). Nothing is deployed anywhere: this builds the images, brings the stack
# up under its OWN Compose project name on loopback ports, and tears it down. Every log starts with `git rev-parse HEAD`.
#
#   deploy/proof/prove.sh <step> [args]
#   steps: up | migrate-twice | ledger | refuse <config key>... | provision | clamd-down | backup-restore | down
#   (PROOF_PROVISIONER_SRC: a tree with tests/E2eProvision, branch w4.2, for `provision`; PROOF_ACCOUNTS: the accounts file it wrote)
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
SRC="${PROOF_SRC:-$ROOT}"
# The tree's label comes from the file deploy/proof/make-tree.sh wrote into it; PROOF_LABEL only for a tree made some other way.
LABEL="${PROOF_LABEL:-$(cat "$SRC/.proof-source" 2>/dev/null || echo "this repository")}"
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
  # The composed app's outbox is a volume the host cannot read. The CI app job gives the specs an existing (empty) directory for the same reason: the outbox probe
  # only asks that the directory exists, so the skip set matches CI's. A spec that needs a claim mail still skips (its other surfaces are missing).
  mkdir -p "$DIR/outbox-empty"; export PORTICO_OUTBOX_PATH="$DIR/outbox-empty"
  unset PORTICO_STRICT_SURFACES PORTICO_TEST_ACCOUNTS
  # With accounts (the `provision` step ran): the same conditions as the CI app job after W4's provisioning step.
  [[ -n "${PROOF_ACCOUNTS:-}" ]] && export PORTICO_TEST_ACCOUNTS="$PROOF_ACCOUNTS"
  [[ -z "${PORTICO_TEST_ACCOUNTS:-}" && -f "$DIR/accounts.json" ]] && export PORTICO_TEST_ACCOUNTS="$DIR/accounts.json"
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
        # --init: the same as `init: true` on the app service in compose.yaml. Without it the refusing app never exits (the red record t0-refuse-red-no-init.txt).
        cid="$(docker run -d $([[ -z "${PROOF_NO_INIT:-}" ]] && echo --init) --network "${PROJECT}_internal" --env-file "$DIR/app.minus.env" --read-only --tmpfs /tmp:mode=1777 \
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

  provision)
    # Test accounts for the proofs that sign a reviewer in: W4.2's own provisioner (tests/E2eProvision), run against the proof database with the app's key ring copied from
    # the container (the TOTP secrets are protected with it). PROOF_PROVISIONER_SRC is a checkout or archive of a tree that has tests/E2eProvision (branch w4.2).
    ensure_env
    prov="${PROOF_PROVISIONER_SRC:-$ROOT}"
    # The provisioner refuses any database that is not marked as a throwaway (bin/serve-app.sh does this for CI's database); the proof database is one.
    psql_db -c "comment on database \"$(envval POSTGRES_DB)\" is 'portico:e2e-throwaway'" > /dev/null
    kdir="$DIR/keys-$(date +%s)"
    docker cp "${PROJECT}-app-1:/data/keys" "$kdir" > /dev/null
    PORTICO_E2E_DB="Host=127.0.0.1;Port=$DBPORT;Database=$(envval POSTGRES_DB);Username=postgres;Password=$(envval POSTGRES_PASSWORD)" \
      dotnet run --project "$prov/tests/E2eProvision" -- --keys "$kdir" --port "$PORT" --out "$DIR/accounts.json" 2>&1 | tail -1 | sanitise
    chmod 600 "$DIR/accounts.json" ;;

  clamd-down)
    # Malware scanning FAILS CLOSED (owner ruling 2): a file is served only when its scan verdict is clean. With clamd down an uploaded file must stay pending and be
    # refused on download; when clamd returns, the same file is scanned, becomes clean, and is served. Needs an app that has attachments (W2.2) and a reviewer account
    # (the `provision` step).
    ensure_env
    acc="${PROOF_ACCOUNTS:-$DIR/accounts.json}"
    cname="${PROJECT}-clamd-1"; base="https://lakeforest.localhost:$PORT"
    jget() { node -e 'const j = JSON.parse(require("fs").readFileSync(0, "utf8")); const v = process.argv[1].split(".").reduce((o, k) => (o == null ? o : o[k]), j); console.log(v === null || v === undefined ? "" : v)' "$1"; }
    {
      header
      echo "### clamd up: the app is healthy"
      echo "clamd: $(docker inspect -f '{{.State.Health.Status}}' "$cname"); app: $(app_health)"
      echo; echo "### an anonymous visitor registers a business with ONE attached PDF"
      up="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs upload "$base")"; echo "$up" | sed -E 's/"legal_name":"[^"]*",//'
      legal="$(jget legal_name <<< "$up")"; sha="$(jget sha256 <<< "$up")"
      doc="$(psql_db -c "select d.id from submission_document d join submission s on s.id = d.submission_id where s.data->>'legal_name' = '${legal//\'/\'\'}'")"
      echo "document id: $doc"; echo "scan_status right after the upload: $(psql_db -c "select scan_status from submission_document where id = '$doc'")"
      echo; echo "### clamd KILLED (docker compose stop clamd)"
      dc stop clamd 2>&1 | grep -E "Stopped|Stopping" | head -1
      wait_health unhealthy 150 && echo "app container health: unhealthy (the health check needs clamd to answer PING)" || echo "app container health: $(app_health) (EXPECTED unhealthy)"
      for i in 1 2; do
        r="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs download "$base" "$acc" "$doc" --sha "$sha")"
        echo "download attempt $i with clamd down: $(jget status <<< "$r") $(jget error.code <<< "$r") ($(jget content_type <<< "$r")), bytes served: $(jget bytes <<< "$r"), the uploaded file: $(jget is_the_uploaded_file <<< "$r")"
        echo "  scan_status in the database: $(psql_db -c "select scan_status from submission_document where id = '$doc'")"
        [[ "$(jget status <<< "$r")" == 403 && "$(jget is_the_uploaded_file <<< "$r")" == false ]] || { echo "CLAMD DOWN: FAIL (the file was served, or not refused with 403)"; fail=1; }
      done
      echo; echo "### clamd back (docker compose start clamd)"
      dc start clamd 2>&1 | grep -E "Started|Starting" | head -1
      for _ in $(seq 1 60); do [[ "$(docker inspect -f '{{.State.Health.Status}}' "$cname")" == healthy ]] && break; sleep 3; done
      echo "clamd: $(docker inspect -f '{{.State.Health.Status}}' "$cname")"
      wait_health healthy 150 && echo "app container health: healthy again" || echo "app container health: $(app_health) (EXPECTED healthy)"
      # A scan that failed (clamd unreachable) is not retried at once: W2.2 round 3 pauses the document for about a minute after a failed scan, so the download is
      # tried every 10 s for up to 150 s. It must be refused until the file is clean, and served as soon as it is (never the other way round).
      for t in $(seq 0 10 150); do
        r="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs download "$base" "$acc" "$doc" --sha "$sha")"
        st="$(psql_db -c "select scan_status from submission_document where id = '$doc'")"
        echo "  +${t}s: download $(jget status <<< "$r") (scan_status $st)"
        [[ "$(jget status <<< "$r")" == 200 ]] && break
        [[ "$(jget status <<< "$r")" == 403 && "$st" != clean ]] || [[ "$st" == clean ]] || { echo "  unexpected: refused or served inconsistently with the scan status"; fail=1; }
        sleep 10
      done
      echo "download after clamd returned: $(jget status <<< "$r") ($(jget content_type <<< "$r")), bytes: $(jget bytes <<< "$r"), the uploaded file: $(jget is_the_uploaded_file <<< "$r")"
      echo "  scan_status in the database: $(psql_db -c "select scan_status from submission_document where id = '$doc'")"
      echo "  audit rows for this document: $(psql_db -c "select string_agg(action, ', ' order by created_at) from audit_event where entity_id = '$doc'" 2>/dev/null)"
      ok_after=0; [[ "$(jget status <<< "$r")" == 200 && "$(jget is_the_uploaded_file <<< "$r")" == true && "$(psql_db -c "select scan_status from submission_document where id = '$doc'")" == clean ]] && ok_after=1
      echo; if [[ "${fail:-0}" -eq 0 && $ok_after -eq 1 ]]; then echo "CLAMD DOWN: PASS (never served while clamd was down; scanned clean and served once it returned)"; else echo "CLAMD DOWN: FAIL"; fi
    } 2>&1 | sanitise > "$LOG"
    tail -14 "$LOG" ;;

  backup-restore)
    # Backup a running stack that holds data and an uploaded file, restore it into a FRESH stack (down -v), verify it, and run the served specs against the restored app.
    ensure_env
    # backup.sh refuses a directory that exists, so each run makes a new one (a stale one would be "restored" instead of this run's data); restored-download reads the name back.
    bk="${PROOF_BACKUP_DIR:-$DIR/backup-$(date -u +%Y%m%dT%H%M%S)}"; echo "$bk" > "$DIR/last-backup"
    {
      header
      export PORTICO_ENV_FILE="$DIR/env" PORTICO_PROJECT="$PROJECT" PORTICO_COMPOSE_EXTRA="-f $ROOT/deploy/compose.proof.yaml" PORTICO_SRC="$SRC" PORTICO_TAG="$TAG"
      echo "### backup of the running stack"
      "$ROOT/deploy/backup.sh" "$bk" 2>&1
      echo; echo "### manifest (first lines)"; sed -n '1,8p' "$bk/manifest.txt"; echo "..."; grep -c . "$bk/manifest.txt" | sed 's/^/manifest lines: /'
      echo "files are mode: $(stat -f %Lp "$bk" 2>/dev/null || stat -c %a "$bk") (dir) $(stat -f %Lp "$bk/db.dump" 2>/dev/null || stat -c %a "$bk/db.dump") (db.dump)"
      before_md5="$(sed -n 's/^schema md5: //p' "$bk/manifest.txt")"
      echo; echo "### destroy the stack and its volumes (down -v), then restore into a fresh one"
      dc down -v --remove-orphans 2>&1 | grep -E "Volume .*Removed" | wc -l | sed 's/^/volumes removed: /'
      echo "volumes left in this project: $(docker volume ls --filter "label=com.docker.compose.project=$PROJECT" -q | wc -l | tr -d ' ')"
      "$ROOT/deploy/restore.sh" "$bk" 2>&1
      rc=$?
      echo "restore exit code: $rc"
    } 2>&1 | sanitise > "$LOG"
    tail -14 "$LOG" ;;

  specs)
    # The public-intake specs (F1 with attachments, F6, the failed-submit page checks), STRICT, against the stack as it is now (after backup-restore: the RESTORED stack).
    ensure_env
    {
      header
      served_env
      export PORTICO_STRICT_SURFACES=1
      for f in tests/e2e/flows/f1-public-registration.spec.ts tests/e2e/flows/f6-screen-reader.spec.ts tests/e2e/public-form-errors.spec.ts; do echo "sha256 $(shasum -a 256 "$ROOT/$f" | cut -d' ' -f1)  $f"; done
      ( cd "$ROOT/tests" && npx playwright test e2e/flows/f1-public-registration.spec.ts e2e/flows/f6-screen-reader.spec.ts e2e/public-form-errors.spec.ts --project=e2e --retries=0 2>&1 \
          | grep -E "^  [0-9]+ (passed|failed|skipped)|✘" | sed -E 's/ \([0-9.]+m?s\)//' | tail -8 )
    } 2>&1 | sanitise > "$LOG"
    tail -5 "$LOG" ;;

  restored-download)
    # After backup-restore: the RESTORED stack serves the restored file to a restored staff account. That needs all three parts of the backup: the database (the document row and the
    # account), the attachments volume (the bytes) and the keys volume (the staff TOTP secret and the session cookies are protected with the restored key ring).
    ensure_env
    acc="${PROOF_ACCOUNTS:-$DIR/accounts.json}"; base="https://lakeforest.localhost:$PORT"
    jget() { node -e 'const j = JSON.parse(require("fs").readFileSync(0, "utf8")); const v = process.argv[1].split(".").reduce((o, k) => (o == null ? o : o[k]), j); console.log(v === null || v === undefined ? "" : v)' "$1"; }
    {
      header
      doc="$(psql_db -c "select id from submission_document limit 1")"
      [[ -n "$doc" ]] || { echo "RESTORED DOWNLOAD: FAIL (no document row in the restored database)"; exit 0; }
      echo "document in the restored database: $doc (scan_status $(psql_db -c "select scan_status from submission_document where id = '$doc'"))"
      r="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs download "$base" "$acc" "$doc")"
      got="$(jget sha256 <<< "$r")"
      echo "download as the restored reviewer: $(jget status <<< "$r") ($(jget content_type <<< "$r")), bytes: $(jget bytes <<< "$r"), sha256 $got"
      want="$(sed -n '/^## attachments/,$p' "${PROOF_BACKUP_DIR:-$(cat "$DIR/last-backup")}/manifest.txt" | grep -c "$got")"
      echo "that sha256 appears in the backup manifest's attachment list: $([[ "$want" -ge 1 ]] && echo yes || echo NO)"
      if [[ "$(jget status <<< "$r")" == 200 && "$want" -ge 1 ]]; then echo "RESTORED DOWNLOAD: PASS (the restored file, served to the restored account, byte for byte)"; else echo "RESTORED DOWNLOAD: FAIL"; fi
    } 2>&1 | sanitise > "$LOG"
    tail -6 "$LOG" ;;

  pool-budget)
    # PILOT-READINESS gap 22: App + Auth + Scanner pools must stay inside max_connections minus a reserve. Read from the RUNNING containers, not from the files.
    ensure_env
    RESERVE=20   # superuser_reserved_connections (3), the migration job, pg_dump, an operator's psql, monitoring, slack
    {
      header
      echo "### pools as the running app container has them (ConnectionStrings__*: Maximum Pool Size)"
      sum=0
      for k in App Auth Scanner; do
        n="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-app-1" | sed -n "s/^ConnectionStrings__$k=.*Maximum Pool Size=\([0-9]*\).*/\1/p")"
        echo "$k pool: ${n:-none}"; sum=$((sum + ${n:-0}))
      done
      max="$(psql_db -c 'show max_connections')"; sup="$(psql_db -c 'show superuser_reserved_connections')"; idle="$(psql_db -c 'show idle_in_transaction_session_timeout')"
      echo; echo "### the database as it is running"
      echo "max_connections=$max superuser_reserved_connections=$sup idle_in_transaction_session_timeout=$idle"
      echo; echo "### the arithmetic"
      echo "pools total $sum; reserve $RESERVE; limit max_connections - reserve = $((max - RESERVE))"
      [[ $sum -gt 0 && $sum -le $((max - RESERVE)) ]] && echo "POOL BUDGET: PASS ($sum <= $((max - RESERVE)), headroom $((max - RESERVE - sum)) beyond the reserve)" || echo "POOL BUDGET: FAIL"
      echo; echo "### live: connections held by each login right now (idle pool members open lazily, so this is a floor, not the cap)"
      psql_db -c "select usename, count(*) from pg_stat_activity where usename like 'portico\_%' group by 1 order by 1" | sed 's/^/  /'
    } 2>&1 | sanitise > "$LOG"
    tail -14 "$LOG" ;;

  seed-once)
    # The seed guard is what lets the migration job run on every deploy: it must load the seed into an EMPTY database and never touch a populated one.
    ensure_env
    mut="$DIR/migrate-noguard.sh"
    sed 's/ == 0 \]\]; then/ != never ]]; then/' "$ROOT/deploy/migrate.sh" > "$mut"; chmod 755 "$mut"
    {
      header
      echo "### the stack is up and its database is populated"
      t0="$(psql_db -c 'select count(*) from tenant')"; f0="$(psql_db -c 'select count(*) from form_definition')"; echo "tenants=$t0 form_definitions=$f0"
      echo "the mutant of deploy/migrate.sh: $(cmp -s "$mut" "$ROOT/deploy/migrate.sh" && echo 'IDENTICAL (the mutation did not apply)' || echo 'the guard condition made always true')"
      echo; echo "### RED: the guard removed, the migration job run against the populated database"
      out="$(dc run --rm --no-deps -v "$mut:/usr/local/bin/migrate.sh:ro" migrate 2>&1)"; rc=$?
      echo "$out" | grep -E "^==> seed|ERROR|DETAIL" | head -4; echo "exit=$rc"
      [[ $rc -ne 0 ]] && echo "RED: without the guard the seed collides with the existing tenant (exit $rc)" || echo "RED NOT REPRODUCED: the unguarded script succeeded"
      echo; echo "### GREEN: the real script against the same populated database"
      out="$(dc run --rm --no-deps migrate 2>&1)"; rc=$?
      echo "$out" | grep -E "^==> seed|ERROR|migrate ok" | head -4; echo "exit=$rc"
      t1="$(psql_db -c 'select count(*) from tenant')"; f1="$(psql_db -c 'select count(*) from form_definition')"
      echo "tenants=$t1 form_definitions=$f1"
      [[ $rc -eq 0 && "$t0/$f0" == "$t1/$f1" ]] && echo "GREEN: the seed was skipped and nothing changed" || echo "GREEN FAILED"
      echo; echo "### a seed that fails half way leaves nothing behind (a scratch database in the same server: portico_seedtest)"
      sdb=(-e PGDATABASE=portico_seedtest)
      out="$(dc run --rm --no-deps "${sdb[@]}" -e PORTICO_SEED_FILES=001_lakeforest.sql:seed-broken.sql -v "$ROOT/deploy/proof/seed-broken.sql:/seed/seed-broken.sql:ro" migrate 2>&1)"; rc=$?
      echo "$out" | grep -E "^==> seed|ERROR" | head -4; echo "exit=$rc (a failing seed must fail the job)"
      echo "tenants left behind: $(psql_db -d portico_seedtest -c 'select count(*) from tenant')"
      echo "-- the same database, the seed fixed:"
      out="$(dc run --rm --no-deps "${sdb[@]}" -e PORTICO_SEED_FILES=001_lakeforest.sql migrate 2>&1)"; echo "$out" | grep -E "^==> seed|ERROR|migrate ok"
      echo "tenants: $(psql_db -d portico_seedtest -c "select string_agg(slug, ',') from tenant")"
      echo "-- and once more (a re-run):"
      out="$(dc run --rm --no-deps "${sdb[@]}" -e PORTICO_SEED_FILES=001_lakeforest.sql migrate 2>&1)"; echo "$out" | grep -E "^==> seed|ERROR|migrate ok"
      echo "tenants: $(psql_db -d portico_seedtest -c "select string_agg(slug, ',') from tenant")"
      docker exec -e PGPASSWORD="$(envval POSTGRES_PASSWORD)" "${PROJECT}-db-1" psql -X -q -U postgres -d postgres -c 'drop database portico_seedtest' > /dev/null 2>&1
    } 2>&1 | sanitise > "$LOG"
    tail -30 "$LOG" ;;

  down) dc down -v --remove-orphans 2>&1 | tail -3 ;;

  *) sed -n '2,14p' "$0"; exit 64 ;;
esac
