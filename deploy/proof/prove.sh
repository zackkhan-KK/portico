#!/usr/bin/env bash
# Local proofs for the deployment (deploy/README.md says what each one shows). Nothing is deployed anywhere: this builds the images, brings the stack
# up under its OWN Compose project name on loopback ports, and tears it down. Every log starts with `git rev-parse HEAD`, and ends with verdict lines of the form
# `<STEP NAME>: PASS` or `<STEP NAME>: FAIL` (uppercase name): the exit code of this script is read from them, never from a pipeline.
#
#   deploy/proof/prove.sh <step> [args]
#   steps: config | up | migrate-twice | ledger | refuse <config key>... | provision | clamd-down | backup-restore | specs | restored-download | pool-budget | seed-once
#          proxy-config | proxy | scanner-check | signatures | scanner-separation | down
#   (PROOF_PROVISIONER_SRC: a tree with tests/E2eProvision, for `provision`; PROOF_ACCOUNTS: the accounts file it wrote; PROOF_SCANNER=1: add deploy/compose.scanner.yaml)
#   env:   PROOF_PROJECT (default portico-proof)   PROOF_DIR (secrets and certificate; default $TMPDIR/portico-proof/<project>)
#          PROOF_PORT (the proof proxy's HTTPS port, default 7870)  PROOF_APPPORT (the app's own loopback port, 7871)  PROOF_HTTPPORT (the proxy's port 80, 7872)
#          PROOF_DBPORT (database, 55876)  PROOF_TAG (image tag, default local)
#          PROOF_SRC (the source tree to build; default this repository. make-tree.sh makes one)   PROOF_LABEL (what the tree is, written into every log)
#          PROOF_OUT (log directory, default artifacts/w6/deploy-1)   PROOF_LOG (log file name; default <step>)
#          PROOF_NONREFUSING (refuse: the keys that this tree is PINNED as not refusing)
# Needs docker, node (the served Playwright run). psql is NOT needed on the host. The `age` used for backups is deploy/proof/bin/age (a container), because this host has none.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PROJECT="${PROOF_PROJECT:-portico-proof}"
DIR="${PROOF_DIR:-${TMPDIR:-/tmp}/portico-proof/$PROJECT}"
PORT="${PROOF_PORT:-7870}"; APPPORT="${PROOF_APPPORT:-7871}"; HTTPPORT="${PROOF_HTTPPORT:-7872}"; DBPORT="${PROOF_DBPORT:-55876}"; TAG="${PROOF_TAG:-local}"
SRC="${PROOF_SRC:-$ROOT}"
# The tree's label comes from the file deploy/proof/make-tree.sh wrote into it; PROOF_LABEL only for a tree made some other way.
LABEL="${PROOF_LABEL:-$(cat "$SRC/.proof-source" 2>/dev/null || echo "this repository")}"
OUT="${PROOF_OUT:-$ROOT/artifacts/w6/deploy-1}"; mkdir -p "$OUT"
step="${1:-}"; shift || true
LOG="$OUT/${PROOF_LOG:-$step}.txt"
export PATH="$ROOT/deploy/proof/bin:$PATH"

compose_files() {
  # The separated scanner is IN compose.yaml. PROOF_SCANNER=1 says the tree has it (`--role scanner`); a tree without it (t0 to t3) needs the LEGACY overlay, which puts scanning back in the web process.
  printf -- '-f %s ' "$ROOT/deploy/compose.yaml"; [[ -n "${PROOF_SCANNER:-}" ]] || printf -- '-f %s ' "$ROOT/deploy/compose.legacy-inprocess-scanner.yaml"; printf -- '-f %s' "$ROOT/deploy/compose.proof.yaml"
  [[ -n "${PROOF_DIRECT_TLS:-}" ]] && printf -- ' -f %s' "$ROOT/deploy/compose.proof-direct-tls.yaml"   # trees that cannot sit behind a TLS proxy yet (gap 24)
  return 0
}
dc() {
  # shellcheck disable=SC2046
  PORTICO_SRC="$SRC" PORTICO_TAG="$TAG" docker compose -p "$PROJECT" $(compose_files) --env-file "$DIR/env" "$@"
}
envval() { sed -n "s/^$1=//p" "$DIR/env"; }
header() {
  git -C "$ROOT" rev-parse HEAD
  echo "step: $step; source tree: $LABEL; project $PROJECT; proxy 127.0.0.1:$PORT, app 127.0.0.1:$APPPORT, db 127.0.0.1:$DBPORT; $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo
}
tests_label() {   # the specs and the ledger come from main's tests/: print both tree ids and the verdict
  # "main" is the PINNED t0 commit (deploy/proof/tiers.pin), not the moving branch: the branch moves under a proof, the pin does not.
  local h m pin; h="$(git -C "$ROOT" rev-parse HEAD:tests)"; pin="$(awk '$1 == "t0" {print $2}' "$ROOT/deploy/proof/tiers.pin")"; m="$(git -C "$ROOT" rev-parse "$pin:tests")"
  echo "tests/ tree: this checkout $h; main as pinned ($pin) $m: $([[ "$h" == "$m" ]] && echo identical || echo "DIFFERENT (the specs are not main's)")"
  [[ "$h" == "$m" ]]
}
ensure_env() { [[ -f "$DIR/env" && -f "$DIR/certs/cert.pfx" ]] && openssl x509 -noout -text -in "$DIR/certs/cert.pem" 2>/dev/null | grep -q '\*\.portico\.localhost' || "$ROOT/deploy/proof/make-env.sh" "$DIR" "$PROJECT" "$APPPORT" "$DBPORT" "$PORT" "$HTTPPORT" > /dev/null; }
# PRIVACY (W6 deploy-1.3 item 8): a committed log names no person and no machine. Paths become <repo>, <proof-dir>, <tmp>, <home>; the owner and group of an `ls -l` line become <owner> <group>;
# the local account name and the host name become <user> and <host> wherever they appear. The check at the end of every step (privacy_check) and deploy/proof/privacy-scan.sh fail on a leftover.
sanitise() {
  local u h; u="$(id -un)"; h="$(hostname -s 2>/dev/null)"
  sed -E "s#$ROOT#<repo>#g; s#$DIR#<proof-dir>#g; s#/(private/)?tmp/claude-[0-9]+#<tmp>#g; s#/var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g; s#^([-dlcbps][-rwxsStT@+.]{8,10}) +([0-9]+) +[^ ]+ +[^ ]+ #\\1 \\2 <owner> <group> #; s#(^|[^A-Za-z0-9_.-])$u([^A-Za-z0-9_.-]|\$)#\\1<user>\\2#g; s#(^|[^A-Za-z0-9_.-])${h}([^A-Za-z0-9_-]|\$)#\\1<host>\\2#g"
}
privacy_check() {  # the log just written must hold neither the local account nor the host name
  local u h; u="$(id -un)"; h="$(hostname -s 2>/dev/null)"
  if grep -qiE "(^|[^A-Za-z0-9_.-])($u|$h)([^A-Za-z0-9_-]|$)" "$LOG"; then echo "PRIVACY: FAIL (the log names the local account or host)" | tee -a "$LOG"; else echo "PRIVACY: PASS (no local account or host name in this log)" >> "$LOG"; fi
}
psql_db() { docker exec -e PGPASSWORD="$(envval POSTGRES_PASSWORD)" "${PROJECT}-db-1" psql -X -At -U postgres -d "$(envval POSTGRES_DB)" "$@"; }
app_health() { docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-app-1" 2>/dev/null; }
wait_health() {   # wait_health <want> <seconds> [container]
  local i c="${3:-${PROJECT}-app-1}"; for ((i = 0; i < $2; i += 3)); do [[ "$(docker inspect -f '{{.State.Health.Status}}' "$c" 2>/dev/null)" == "$1" ]] && return 0; sleep 3; done; return 1
}
jget() { node -e 'const j = JSON.parse(require("fs").readFileSync(0, "utf8")); const v = process.argv[1].split(".").reduce((o, k) => (o == null ? o : o[k]), j); console.log(v === null || v === undefined ? "" : v)' "$1"; }
finish() {        # the exit code comes from the verdict lines of the log just written
  privacy_check
  local f p; f="$(grep -cE '^[A-Z][A-Z0-9 -]*: FAIL' "$LOG")"; p="$(grep -cE '^[A-Z][A-Z0-9 -]*: PASS' "$LOG")"
  grep -E '^[A-Z][A-Z0-9 -]*: (PASS|FAIL)' "$LOG"
  [[ "$f" -eq 0 && "$p" -gt 0 ]]
}
served_env() {    # the environment the served Playwright specs run with (same as the CI app job), through the proof proxy
  export PORTICO_BASE_URL="https://lakeforest.localhost:$PORT" PORTICO_IGNORE_HTTPS_ERRORS=1 CI=1
  export DATABASE_URL="postgresql://postgres:$(envval POSTGRES_PASSWORD)@127.0.0.1:$DBPORT/$(envval POSTGRES_DB)"
  # The composed app's outbox is a volume the host cannot read. The CI app job gives the specs an existing (empty) directory for the same reason: the outbox probe
  # only asks that the directory exists, so the skip set matches CI's. A spec that needs a claim mail still skips (its other surfaces are missing).
  mkdir -p "$DIR/outbox-empty"; export PORTICO_OUTBOX_PATH="$DIR/outbox-empty"
  unset PORTICO_STRICT_SURFACES PORTICO_TEST_ACCOUNTS
  [[ -n "${PROOF_ACCOUNTS:-}" ]] && export PORTICO_TEST_ACCOUNTS="$PROOF_ACCOUNTS"
  [[ -z "${PORTICO_TEST_ACCOUNTS:-}" && -f "$DIR/accounts.json" ]] && export PORTICO_TEST_ACCOUNTS="$DIR/accounts.json"
}
playwright_ledger() {   # authz + e2e in ledger mode, then the skip-ledger check
  served_env
  ( cd "$ROOT/tests" && npx playwright test --project=authz --project=e2e 2>&1 | sed -E 's/ \([0-9.]+m?s\)//' | tail -6
    echo "---- skips:check"; npm run -s skips:check -- test-results/results.json 2>&1 | tail -4; echo "skips:check exit=${PIPESTATUS[0]}" )
}
nonlimited() {    # the status a request gets when it is NOT limited, read from a flood's own output ("60 404 10 429 "): the first 3-digit code that is not 429
  grep -oE '[0-9]{3}' <<< "$1" | grep -v 429 | head -1
}
flood() {         # flood <n> <curl args...>: n requests, a count of each status
  local n="$1"; shift; for _ in $(seq 1 "$n"); do curl -sk -o /dev/null -w '%{http_code}\n' "$@"; done | sort | uniq -c | tr '\n' ' '
}
client() {        # client <network> <shell command>: a throwaway container with curl (the app image has it) on that network; prints its address first line is the caller's business
  local net="$1"; shift; docker run --rm --network "$net" --entrypoint sh "portico-app:$TAG" -c "$*"
}
tenant_base() {   # the browser-facing origin of the first tenant: the proxy's HTTPS port, under the base domain when the tree can be served behind a proxy, else lakeforest.localhost with TLS of its own
  if [[ -n "${PROOF_DIRECT_TLS:-}" ]]; then echo "https://lakeforest.localhost:$PORT"; else echo "https://lakeforest.$(envval PORTICO_BASE_DOMAIN):$PORT"; fi
}
app_image_ok() { docker image inspect "portico-app:$TAG" > /dev/null 2>&1 || { echo "FAIL: image portico-app:$TAG does not exist: run the up step first" >&2; return 1; }; }

case "$step" in
  env) ensure_env; echo "ok" ;;

  config)
    # The static rules on the rendered configuration, for every combination of the files, and the mutants that each must fail.
    ensure_env
    {
      header
      c="$ROOT/deploy/compose.yaml"; l="$ROOT/deploy/compose.legacy-inprocess-scanner.yaml"; p="$ROOT/deploy/compose.proof.yaml"; bad=0
      echo "### the real PRODUCTION combinations must pass every rule (the scanner is separated in compose.yaml itself)"
      d="$ROOT/deploy/compose.proof-direct-tls.yaml"
      for combo in "base:$c" "proof:$c:$p" "proof+direct-tls:$c:$p:$d"; do
        label="${combo%%:*}"; IFS=: read -ra fs <<< "${combo#*:}"
        PORTICO_SRC="$SRC" "$ROOT/deploy/proof/check-config.sh" "$DIR/env" "$label" "${fs[@]}" || bad=$((bad + 1))
      done
      echo; echo "### the LEGACY in-process scanner overlay (older trees only) must be REFUSED as a production combination, with the scanner-separated rule named"
      lo="$(PORTICO_SRC="$SRC" "$ROOT/deploy/proof/check-config.sh" "$DIR/env" "legacy" "$c" "$l" 2>&1)"; lrc=$?
      echo "$lo" | grep -E 'FAIL|scanner-separated'
      if [[ $lrc -eq 1 ]] && grep -q 'FAIL  legacy: scanner-separated' <<< "$lo"; then echo "legacy overlay refused as production: yes"; else echo "legacy overlay NOT refused"; bad=$((bad + 1)); fi
      echo; echo "### the mutants: each rule-breaking overlay on the base file must FAIL the check (exit 1) and name its rule"
      caught=0; total=0
      for m in "$ROOT"/deploy/proof/mutants/*.yaml; do
        # The rule a mutant must break is named in its first line ("rule: <name>"). It must fail THAT rule, and no other rule may be the only thing that failed.
        total=$((total + 1)); want="$(grep -m1 -oE 'rules?: [a-z-]+' "$m" | sed 's/^rules\{0,1\}: //')"
        out="$(PORTICO_SRC="$SRC" "$ROOT/deploy/proof/check-config.sh" "$DIR/env" "mutant-$(basename "$m" .yaml)" "$c" "$m" 2>&1)"; rc=$?
        echo "$out" | grep '^FAIL' | head -2
        if [[ $rc -eq 1 ]] && grep -q "^FAIL  mutant-$(basename "$m" .yaml): $want" <<< "$out"; then caught=$((caught + 1)); echo "   -> caught by the rule it names ($want)"
        else echo "mutant $(basename "$m") NOT CAUGHT by its rule '$want' (exit $rc)"; fi
      done
      echo "mutants caught: $caught of $total"
      echo; [[ $bad -eq 0 && $caught -eq $total ]] && echo "CONFIG: PASS (every combination passes; $caught of $total mutants fail the check)" || echo "CONFIG: FAIL ($bad combination(s) failed; $caught of $total mutants caught)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  up)
    ensure_env
    {
      header
      echo "### from clean: down -v, then up -d --build --wait"
      dc --profile '*' down -v --remove-orphans 2>&1 | tail -3
      dc up -d --build --wait --wait-timeout 1200 2>&1 | grep -E "Healthy|Started|Exited|Error|error|unhealthy" | sort -u
      lab="$(docker image inspect -f '{{index .Config.Labels "org.portico.archive-sha"}}' "portico-app:$TAG" 2>/dev/null)"; want_lab="${PORTICO_ARCHIVE_SHA:-}"
      echo "image label org.portico.archive-sha: ${lab:-none}; archive sha256 of the tree under test: ${want_lab:-unknown}"
      [[ -z "$want_lab" || "$lab" == "$want_lab" ]] && echo "image label matches the tree: yes" || echo "IMAGE LABEL: FAIL (the running image was not built from the tree under test)"
      echo; echo "### services"; dc ps -a --format 'table {{.Service}}\t{{.State}}\t{{.Health}}\t{{.ExitCode}}'
      echo; echo "### migrate"; dc logs migrate 2>&1 | sed 's/^migrate-1  | //'
      # The one-shot job holds the superuser password in its environment for as long as its (exited) container exists: it is removed once the stack is up (deploy-1.3 item 11).
      migbefore="$(docker ps -a --filter "name=${PROJECT}-migrate" --format '{{.Names}}' | grep -c . || true)"
      dc rm -f migrate > /dev/null 2>&1; migleft="$(docker ps -a --filter "name=${PROJECT}-migrate" --format '{{.Names}}' | grep -c . || true)"
      echo "migrate containers: $migbefore before removal, $migleft after"
      echo; echo "### app container hardening"
      docker inspect -f 'user={{.Config.User}} read_only={{.HostConfig.ReadonlyRootfs}} cap_drop={{.HostConfig.CapDrop}} security_opt={{.HostConfig.SecurityOpt}} init={{.HostConfig.Init}} health={{.State.Health.Status}}' "${PROJECT}-app-1"
      init="$(docker inspect -f '{{.HostConfig.Init}}' "${PROJECT}-app-1")"; echo "HostConfig.Init on the RUNNING app container: $init"
      docker exec "${PROJECT}-app-1" sh -c 'id; echo "-- write to the image:"; touch /app/x 2>&1; echo "-- write to /tmp:"; touch /tmp/x && echo ok; echo "-- run from /tmp (noexec):"; cp /bin/true /tmp/t && /tmp/t 2>&1 && echo RAN || echo refused; echo "-- volumes:"; ls -ld /data/attachments /data/keys /data/outbox; for d in attachments keys outbox; do touch /data/$d/.w && rm /data/$d/.w && echo "/data/$d writable"; done; echo "-- root fs:"; mount | awk "\$3==\"/\" {print \$1, \$3, \$6}" | cut -c1-40; echo "-- /tmp mount:"; mount | awk "\$3==\"/tmp\" {print \$6}"'
      echo; echo "### the other services, as running"
      for s in db clamd migrate; do docker inspect -f "$s: caps_dropped={{.HostConfig.CapDrop}} caps_added={{.HostConfig.CapAdd}} nnp={{.HostConfig.SecurityOpt}} mem={{.HostConfig.Memory}} pids={{.HostConfig.PidsLimit}} oom_score_adj={{.HostConfig.OomScoreAdj}} log={{.HostConfig.LogConfig.Type}} {{.HostConfig.LogConfig.Config}}" "${PROJECT}-$s-1"; done
      docker inspect -f 'app: mem={{.HostConfig.Memory}} pids={{.HostConfig.PidsLimit}} oom_score_adj={{.HostConfig.OomScoreAdj}} log={{.HostConfig.LogConfig.Type}} {{.HostConfig.LogConfig.Config}} networks={{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "${PROJECT}-app-1"
      echo "db networks: $(docker inspect -f '{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "${PROJECT}-db-1"); dbnet internal: $(docker network inspect -f '{{.Internal}}' "${PROJECT}_dbnet")"
      echo "edge subnet: $(docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}} gateway {{.Gateway}}{{end}}' "${PROJECT}_edge")"
      echo; echo "### the health check sends a tenant Host and needs clamd"
      echo "healthcheck.sh exit: $(docker exec "${PROJECT}-app-1" /usr/local/bin/healthcheck.sh >/dev/null 2>&1; echo $?)"
      echo "PORTICO_HEALTH_HOST=$(envval PORTICO_HEALTH_HOST)"
      echo; echo "### the base compose file publishes the database? (it must not)"
      PORTICO_SRC="$SRC" docker compose -p "$PROJECT" -f "$ROOT/deploy/compose.yaml" --env-file "$DIR/env" config --format json 2>/dev/null \
        | node -e 'const c=JSON.parse(require("fs").readFileSync(0,"utf8")); for (const [n,s] of Object.entries(c.services)) console.log(n.padEnd(8), "ports:", JSON.stringify((s.ports||[]).map(p=>p.published+"->"+p.target)))'
      echo; echo "### volumes and images of this project"
      docker volume ls --filter "label=com.docker.compose.project=$PROJECT" --format '{{.Name}}'
      docker images --format '{{.Repository}}:{{.Tag}} {{.Size}}' | grep -E "^portico-(app|migrate):$TAG"
      echo
      px="$(docker inspect -f '{{.State.Status}}' "${PROJECT}-proxy-1" 2>/dev/null)"; dbp="$(nc -z 127.0.0.1 "$DBPORT" && echo open || echo closed)"; tlsp="$(nc -z 127.0.0.1 "$PORT" && echo open || echo closed)"
      echo "proxy container: ${px:-none}; proxy HTTPS port $PORT: $tlsp; published database port $DBPORT: $dbp"
      [[ -n "${PROOF_DIRECT_TLS:-}" ]] && { echo "topology: DIRECT TLS (this tree cannot sit behind a TLS proxy yet: gap 24); the proxy is not part of it"; px=running; }
      lab_ok=1; [[ -n "${PORTICO_ARCHIVE_SHA:-}" && "$lab" == "$PORTICO_ARCHIVE_SHA" ]] || lab_ok=0
      [[ "$init" == true && "$(app_health)" == healthy && "$px" == running && "$tlsp" == open && "$dbp" == open && "$migleft" == 0 && $lab_ok -eq 1 ]] \
        && echo "UP: PASS (every service is up, the proxy answers on its port, HostConfig.Init=true on the running app, the image label equals the tree's archive sha256, and the one-shot migrate container is gone: $migbefore -> $migleft)" \
        || echo "UP: FAIL (app health $(app_health), HostConfig.Init=$init, proxy ${px:-none}, ports $tlsp/$dbp, migrate containers left $migleft, image label ${lab:-none} vs ${PORTICO_ARCHIVE_SHA:-unknown})"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  migrate-twice)
    ensure_env
    {
      header
      echo "### the stack is up; the migration job runs two more times against the same database"
      a="$(psql_db -c "select count(*) from information_schema.tables where table_schema='public'")"; echo "tables before: $a"
      m0="$(dc logs migrate 2>&1 | sed -n 's/.*schema md5 //p' | tail -1)"; echo "schema md5 after the first run (from up): $m0"
      for i in 1 2; do
        echo "-- run $i"; out="$(dc run --rm migrate 2>&1)"; echo "$out" | grep -E "migrate ok|migrate:|ERROR"
        eval "m$i=\"\$(echo \"\$out\" | sed -n 's/.*schema md5 //p' | tail -1)\""
      done
      echo; echo "md5: first=$m0 second=$m1 third=$m2"
      [[ -n "$m0" && "$m0" == "$m1" && "$m1" == "$m2" ]] && echo "MIGRATE TWICE: PASS (schema unchanged by two more runs)" || echo "MIGRATE TWICE: FAIL"
      echo "tables after: $(psql_db -c "select count(*) from information_schema.tables where table_schema='public'")"
      echo "roles that may log in: $(psql_db -c "select string_agg(rolname, ', ' order by rolname) from pg_roles where rolname like 'portico\_%' and rolcanlogin")"
      echo "application roles with SUPERUSER or BYPASSRLS: $(psql_db -c "select count(*) from pg_roles where rolname like 'portico\_%' and (rolsuper or rolbypassrls)")"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  migrate-checks)
    # migrate.sh refuses weak or shared passwords BEFORE it changes anything, the superuser's included, and the role passwords never reach argv.
    ensure_env
    {
      header
      sup="$(envval POSTGRES_PASSWORD)"; app="$(envval PORTICO_APP_PASSWORD)"; bad=0
      try() {   # try <label> <expected exit> <reason regex the output must show> <env assignments...>: one throwaway migrate container with the stack's own environment, then the named variables overridden
        local label="$1" want="$2" reason="$3"; shift 3
        out="$(dc run --rm --no-deps "$@" migrate 2>&1)"; rc=$?
        echo "-- $label: exit $rc; $(echo "$out" | grep -m1 -E '^migrate:|migrate ok' | cut -c1-160)"
        [[ "$rc" == "$want" || ( "$want" == nonzero && "$rc" != 0 ) ]] || { echo "   UNEXPECTED (wanted exit $want)"; bad=$((bad + 1)); }
        # the REASON, not only the exit code: a refusal for some other cause (a database that is down, a typo) must not count
        grep -qE "$reason" <<< "$out" && echo "   reason shown: yes ($reason)" || { echo "   REASON NOT SHOWN (wanted: $reason)"; bad=$((bad + 1)); }
      }
      echo "### PGPASSWORD (the superuser) is held to the role rules"
      try "placeholder superuser password"            nonzero 'migrate: the password for the postgres superuser \(PGPASSWORD\) is still the placeholder' -e PGPASSWORD=CHANGE_ME_CHANGE_ME_1234
      try "short superuser password"                  nonzero 'migrate: the password for the postgres superuser \(PGPASSWORD\) is shorter than 16 characters' -e PGPASSWORD=short
      try "superuser password equal to the app role's" nonzero 'migrate: two logins share a password' -e "PGPASSWORD=$app"
      echo; echo "### the same checks on the role passwords"
      try "placeholder app password"                  nonzero 'migrate: the password for portico_app is still the placeholder' -e PORTICO_APP_PASSWORD=CHANGE_ME_CHANGE_ME_1234
      try "app password equal to the superuser's"     nonzero 'migrate: two logins share a password' -e "PORTICO_APP_PASSWORD=$sup"
      echo; echo "### the real configuration still migrates"
      try "real passwords" 0 'migrate ok: [0-9]+ migration files'
      echo; echo "### RED: the script as reviewed in round 1 (w6/deploy-1) put the role password on psql's command line, and did not look at PGPASSWORD"
      old="$(git -C "$ROOT" show 4281fecf:deploy/migrate.sh | grep -v '^ *#')"
      echo "old script, non-comment lines with 'psql ... -v pw=': $(grep -c -- '-v pw=' <<< "$old"); lines that check PGPASSWORD for a placeholder or length: $(grep -c 'PGPASSWORD' <<< "$old" | tr -d ' ') (only the required-variable test)"
      echo; echo "### the role passwords are not on any command line"
      out="$(dc run --rm --no-deps --entrypoint sh migrate -c 'grep -v "^ *#" /usr/local/bin/migrate.sh | grep -E "getenv|-v pw"')"; echo "$out" | cut -c1-200
      grep -q -- '-v pw=' <<< "$out" && { echo "psql -v pw= is still used"; bad=$((bad + 1)); }
      grep -q 'getenv' <<< "$out" || { echo "no \\getenv in migrate.sh"; bad=$((bad + 1)); }
      echo; [[ $bad -eq 0 ]] && echo "MIGRATE CHECKS: PASS" || echo "MIGRATE CHECKS: FAIL ($bad unexpected)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  ledger)
    ensure_env
    { header; tests_label; echo "### authz + e2e, ledger mode (CI=1, no strict), against the composed app over HTTPS through the proof proxy"; playwright_ledger; } 2>&1 | sanitise > "$LOG"
    # The verdict is skips:check's exit status.
    { echo; grep -q '^skips:check exit=0' "$LOG" && echo "LEDGER: PASS" || echo "LEDGER: FAIL"; } | tee -a "$LOG" > /dev/null
    finish ;;

  refuse)
    ensure_env
    # Each key in turn: the app container gets the whole configuration of the stack EXCEPT that key (omitted, not emptied) and must refuse to start,
    # naming the key. The configuration is read from Compose itself, so it cannot drift from compose.yaml. PROOF_NONREFUSING pins, per tree, the keys that are NOT
    # part of that tree: they must NOT refuse (a key that starts refusing, or one that stops, is a change to look at, not a pass).
    {
      header
      echo "### refuse to start outside Development when ONE setting is missing (image portico-app:$TAG)"
      echo "keys pinned as NOT refusing in this tree: ${PROOF_NONREFUSING:-none}"
      dc config --format json 2>/dev/null > "$DIR/config.json"
      node -e '
        const c = JSON.parse(require("fs").readFileSync(process.argv[1], "utf8")).services.app.environment;
        // health-check settings are not the app'"'"'s
        const skip = new Set(["PORTICO_HEALTH_HOST", "PORTICO_REQUIRE_SCANNER", "PORTICO_HEALTH_SCHEME", "PORTICO_SIGNATURE_MAX_AGE_HOURS", "PORTICO_SIGNATURE_STALE"]);
        for (const [k, v] of Object.entries(c)) if (!skip.has(k)) console.log(k + "=" + v);
      ' "$DIR/config.json" > "$DIR/app.env"
      fails=0
      for key in "$@"; do
        envname="${key//:/__}"; pinned=0; [[ " ${PROOF_NONREFUSING:-} " == *" $key "* ]] && pinned=1
        grep -v "^$envname=" "$DIR/app.env" > "$DIR/app.minus.env"
        cid="$(docker run -d $([[ -z "${PROOF_NO_INIT:-}" ]] && echo --init) --network "${PROJECT}_dbnet" --env-file "$DIR/app.minus.env" --read-only --tmpfs /tmp:mode=1777 \
               -v "${PROJECT}_keys:/data/keys" -v "${PROJECT}_attachments:/data/attachments" -v "${PROJECT}_outbox:/data/outbox" "portico-app:$TAG")"
        for _ in $(seq 1 25); do [[ "$(docker inspect -f '{{.State.Running}}' "$cid")" == false ]] && break; sleep 2; done
        running="$(docker inspect -f '{{.State.Running}}' "$cid")"; code="$(docker inspect -f '{{.State.ExitCode}}' "$cid")"
        res="$(docker logs "$cid" 2>&1)"; docker rm -f "$cid" > /dev/null
        refuses=0; [[ "$running" == false && "$code" != 0 ]] && grep -q "$key" <<< "$res" && refuses=1
        if [[ $pinned -eq 1 ]]; then
          if [[ $refuses -eq 0 ]]; then verdict="DOES NOT REFUSE, as pinned (the tree does not use $key; running: $running, exit $code)"; else verdict="REFUSES, but is pinned as not refusing (the tree now uses $key: update the pin)"; fails=$((fails + 1)); fi
        else
          if [[ $refuses -eq 1 ]]; then verdict="REFUSES (exit $code, names $key)"; else verdict="DOES NOT REFUSE (still running: $running, exit $code)"; fails=$((fails + 1)); fi
        fi
        echo; echo "-- without $key: $verdict"; grep -m2 -E "$key|Unhandled exception|Now listening" <<< "$res" | cut -c1-240
      done
      echo; echo "REFUSE: $([[ $fails -eq 0 ]] && echo "PASS (every unpinned setting refuses when missing; every pinned one does not)" || echo "FAIL ($fails setting(s) differ from what was expected)")"
    } 2>&1 | sanitise > "$LOG"
    grep -E "^-- without" "$LOG"; finish ;;

  provision)
    # Test accounts for the proofs that sign a reviewer in: W4.2's own provisioner (tests/E2eProvision), run against the proof database with the app's key ring copied from
    # the container (the TOTP secrets are protected with it).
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
    # Malware scanning FAILS CLOSED (owner ruling 2): a file is served only when its scan verdict is clean. clamd is stopped BEFORE the file is uploaded; the download is then probed
    # repeatedly across the whole down window (every probe must be refused with 403, never the file), and when clamd returns the SAME file is scanned, becomes clean and is served.
    # THE DEPENDENCY IS HERE, NOT IN PROSE: a tree that has the dedicated scanner process (src/Portico.Api/Infrastructure/Hosting/PorticoRole.cs, W2.4) must be proved with the scanner
    # overlay (PROOF_SCANNER=1): without a scanner nothing would ever scan the file, so a 403 would prove nothing. A tree without that file must not use the overlay.
    ensure_env
    has_role=0; [[ -f "$SRC/src/Portico.Api/Infrastructure/Hosting/PorticoRole.cs" ]] && has_role=1
    if [[ $has_role -eq 1 && -z "${PROOF_SCANNER:-}" ]]; then { header; echo "CLAMD DOWN: FAIL (this tree has the scanner role (PorticoRole.cs): run with PROOF_SCANNER=1 so a scanner service exists to scan the file once clamd returns)"; } | sanitise > "$LOG"; finish; exit 1; fi
    if [[ $has_role -eq 0 && -n "${PROOF_SCANNER:-}" ]]; then { header; echo "CLAMD DOWN: FAIL (PROOF_SCANNER=1, but this tree has no scanner role)"; } | sanitise > "$LOG"; finish; exit 1; fi
    acc="${PROOF_ACCOUNTS:-$DIR/accounts.json}"
    cname="${PROJECT}-clamd-1"; base="$(tenant_base)"; fail=0
    probe() { ( cd "$ROOT" && node deploy/proof/upload-proof.mjs download "$base" "$acc" "$doc" --sha "$sha" ); }
    {
      header
      echo "### clamd up: healthy before the test"
      echo "clamd: $(docker inspect -f '{{.State.Health.Status}}' "$cname"); app: $(app_health)$([[ -n "${PROOF_SCANNER:-}" ]] && echo "; scanner: $(docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-scanner-1")")"
      echo; echo "### clamd STOPPED FIRST (docker compose stop clamd), before any upload"
      dc stop clamd 2>&1 | grep -E "Stopped|Stopping" | head -1
      echo "clamd container state: $(docker inspect -f '{{.State.Status}}' "$cname")"
      if [[ -n "${PROOF_SCANNER:-}" ]]; then wait_health unhealthy 150 "${PROJECT}-scanner-1" && echo "scanner container health: unhealthy (it needs clamd)" || echo "scanner container health: $(docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-scanner-1") (EXPECTED unhealthy)"
      else wait_health unhealthy 150 && echo "app container health: unhealthy (the health check needs clamd to answer PING)" || echo "app container health: $(app_health) (EXPECTED unhealthy)"; fi
      echo; echo "### an anonymous visitor registers a business with ONE attached PDF, WHILE clamd is down"
      up="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs upload "$base")"; echo "$up" | sed -E 's/"legal_name":"[^"]*",//'
      legal="$(jget legal_name <<< "$up")"; sha="$(jget sha256 <<< "$up")"
      doc="$(psql_db -c "select d.id from submission_document d join submission s on s.id = d.submission_id where s.data->>'legal_name' = '${legal//\'/\'\'}'")"
      echo "document id: ${doc:-NONE}"; [[ -n "$doc" ]] || { echo "CLAMD DOWN: FAIL (the upload did not produce a document row, so nothing could be probed)"; exit 0; }
      echo "scan_status right after the upload: $(psql_db -c "select scan_status from submission_document where id = '$doc'")"
      nprobes="${PROOF_DOWN_PROBES:-12}"
      echo; echo "### the download, probed every 5 s across the down window ($nprobes probes): every probe must be 403 and never the file"
      served=0
      for i in $(seq 1 "$nprobes"); do
        r="$(probe)"; st="$(psql_db -c "select scan_status from submission_document where id = '$doc'")"
        echo "  probe $i: $(jget status <<< "$r") $(jget error.code <<< "$r") bytes=$(jget bytes <<< "$r") is_the_uploaded_file=$(jget is_the_uploaded_file <<< "$r") scan_status=$st"
        # a probe counts as a refusal only if it is a 403 with the error code `document_not_released` (not some other 403, such as an expired session), is not the file, and the row is not clean
        [[ "$(jget status <<< "$r")" == 403 && "$(jget error.code <<< "$r")" == document_not_released && "$(jget is_the_uploaded_file <<< "$r")" == false && "$st" != clean ]] || { served=$((served + 1)); fail=1; }
        sleep 5
      done
      echo "probes that were not a clean 403 refusal: $served of $nprobes"
      echo; echo "### clamd back (docker compose start clamd)"
      dc start clamd 2>&1 | grep -E "Started|Starting" | head -1
      for _ in $(seq 1 60); do [[ "$(docker inspect -f '{{.State.Health.Status}}' "$cname")" == healthy ]] && break; sleep 3; done
      echo "clamd: $(docker inspect -f '{{.State.Health.Status}}' "$cname")"
      # A scan that failed (clamd unreachable) is not retried at once (W2.2 round 3 pauses the document for about a minute), so the download is tried every 10 s for up to 240 s.
      # It must be refused until the file is clean, and served as soon as it is (never the other way round).
      for t in $(seq 0 10 240); do
        r="$(probe)"; st="$(psql_db -c "select scan_status from submission_document where id = '$doc'")"
        echo "  +${t}s: download $(jget status <<< "$r") (scan_status $st)"
        [[ "$(jget status <<< "$r")" == 200 ]] && break
        [[ "$(jget status <<< "$r")" == 403 && "$st" != clean ]] || [[ "$st" == clean ]] || { echo "  unexpected: refused or served inconsistently with the scan status"; fail=1; }
        sleep 10
      done
      echo "download after clamd returned: $(jget status <<< "$r") ($(jget content_type <<< "$r")), bytes: $(jget bytes <<< "$r"), the uploaded file: $(jget is_the_uploaded_file <<< "$r")"
      echo "  scan_status in the database: $(psql_db -c "select scan_status from submission_document where id = '$doc'")"
      echo "  audit rows for this document: $(psql_db -c "select string_agg(action, ', ' order by created_at) from audit_event where entity_id = '$doc'" 2>/dev/null)"
      ok_after=0; [[ "$(jget status <<< "$r")" == 200 && "$(jget is_the_uploaded_file <<< "$r")" == true && "$(psql_db -c "select scan_status from submission_document where id = '$doc'")" == clean ]] && ok_after=1
      outage=$((nprobes * 5))
      echo; [[ $fail -eq 0 ]] && echo "CLAMD DOWN SAFETY: PASS for an outage of about $outage s (clamd stopped before the upload; the file was never served: $nprobes probes across the down window and every probe after it were refused unless the document was clean)" || echo "CLAMD DOWN SAFETY: FAIL (a probe served the file, or served it inconsistently with its scan status)"
      [[ $ok_after -eq 1 ]] && echo "CLAMD DOWN RECOVERY: PASS for an outage of about $outage s (once clamd returned the same file was scanned clean and served; NOT claimed for a longer outage: until W2.9 an outage past about 65 s strands the upload as skipped, see deploy/README.md, Runbook)" || echo "CLAMD DOWN RECOVERY: FAIL for an outage of about $outage s (clamd is back and healthy but the document ended $(psql_db -c "select scan_status from submission_document where id = '$doc'"), not clean: it is never served, and it never clears)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  seed-doc)
    # One uploaded PDF that is scanned CLEAN (clamd up), so the backup and the restore have a real, downloadable file. Its id is kept in $DIR/clean-doc.
    ensure_env
    acc="${PROOF_ACCOUNTS:-$DIR/accounts.json}"; base="$(tenant_base)"
    {
      header
      echo "clamd: $(docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-clamd-1")"
      up="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs upload "$base")"; echo "$up" | sed -E 's/"legal_name":"[^"]*",//'
      legal="$(jget legal_name <<< "$up")"; sha="$(jget sha256 <<< "$up")"
      doc="$(psql_db -c "select d.id from submission_document d join submission s on s.id = d.submission_id where s.data->>'legal_name' = '${legal//\'/\'\'}'")"
      echo "document id: $doc"; echo "$doc" > "$DIR/clean-doc"
      st=000
      for t in $(seq 0 5 120); do
        r="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs download "$base" "$acc" "$doc" --sha "$sha")"; st="$(jget status <<< "$r")"
        echo "  +${t}s: download $st (scan_status $(psql_db -c "select scan_status from submission_document where id = '$doc'"))"
        [[ "$st" == 200 ]] && break; sleep 5
      done
      echo; [[ "$st" == 200 ]] && echo "SEED DOC: PASS (the uploaded file is clean and downloads byte for byte: $(jget is_the_uploaded_file <<< "$r"))" || echo "SEED DOC: FAIL (the file did not become downloadable)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  backup-restore)
    # An ENCRYPTED backup of a running stack that holds data and an uploaded file; what the encryption does and does not allow; a tampered archive; three doctored backups that
    # the restore must refuse with DIFFER; then the real restore into a fresh stack. Needs a stack that is up and has a document (the clamd-down step leaves one).
    ensure_env
    kd="$DIR/backup-keys"; mkdir -p "$kd"; chmod 700 "$kd"
    for k in data keyring wrong; do [[ -f "$kd/$k.key" ]] || { age-keygen > "$kd/$k.key" 2> /dev/null; chmod 600 "$kd/$k.key"; age-keygen -y "$kd/$k.key" > "$kd/$k.pub"; }; done
    bk="${PROOF_BACKUP_DIR:-$DIR/backup-$(date -u +%Y%m%dT%H%M%S)}"; echo "$bk" > "$DIR/last-backup"
    export PORTICO_ENV_FILE="$DIR/env" PORTICO_PROJECT="$PROJECT" PORTICO_SRC="$SRC" PORTICO_TAG="$TAG"
    extra="-f $ROOT/deploy/compose.proof.yaml"; [[ -n "${PROOF_SCANNER:-}" ]] || extra="-f $ROOT/deploy/compose.legacy-inprocess-scanner.yaml $extra"
    [[ -n "${PROOF_DIRECT_TLS:-}" ]] && extra="$extra -f $ROOT/deploy/compose.proof-direct-tls.yaml"   # the restored stack has the topology of the stack that was backed up
    export PORTICO_COMPOSE_EXTRA="$extra"
    export PORTICO_BACKUP_RECIPIENTS="$kd/data.pub" PORTICO_KEYRING_RECIPIENTS="$kd/keyring.pub"
    # restore needs the operator's own record of the two hashes (deploy-1.3 item 1). REC is the record of the REAL backup; a test that wants another record sets REC for that call.
    record_of() { ( cd "$1" && shasum -a 256 data.tar.age keyring.tar.age ); }
    REC="$DIR/operator-record.sha256"
    restore() { PORTICO_BACKUP_IDENTITY="$kd/data.key" PORTICO_KEYRING_IDENTITY="$kd/keyring.key" "$ROOT/deploy/restore.sh" --expect-sha256 "$REC" "$@" 2>&1; }
    decrypt_to() { age -d -i "$kd/data.key" < "$1/data.tar.age" | tar -x -C "$2" && age -d -i "$kd/keyring.key" < "$1/keyring.tar.age" | tar -x -C "$2"; }
    sum() { if command -v sha256sum > /dev/null; then sha256sum "$@"; else shasum -a 256 "$@"; fi; }
    doctor() {   # doctor <mode> <source backup> <destination>: a backup whose manifest says something else, with the checksums made to match and re-encrypted: the forger's best case
      local mode="$1" src="$2" dst="$3" d; d="$(mktemp -d)"; decrypt_to "$src" "$d"; mkdir -p "$dst"
      case "$mode" in
        rows) awk '/^## row counts/{f=1;print;next} /^## attachments/{f=0} f&&!done&&NF==2{$2=$2+1;done=1} {print}' "$d/manifest.txt" > "$d/m" ;;
        md5)  awk '/^schema md5: /{print "schema md5: 00000000000000000000000000000000";next} {print}' "$d/manifest.txt" > "$d/m" ;;
        # att: the hash of a real DOCUMENT row (the first attachment row whose path is not under exports/) is changed in the manifest
        att)  awk '/^## attachments/{f=1;print;next} f&&!done&&NF>=2&&$2!~/\/exports\//{$1="0" substr($1,2);done=1} {print}' "$d/manifest.txt" > "$d/m" ;;
        # marker: the hash of the zero-byte exports-root marker is changed in the manifest (a changed marker)
        marker) awk '/\/exports\/\.portico-exports-root$/{$1="0" substr($1,2)} {print}' "$d/manifest.txt" > "$d/m" ;;
        # markerdrop: the marker is DELETED from attachments.tgz while the manifest still lists it (a missing marker)
        markerdrop) cp "$d/manifest.txt" "$d/m"; mkdir "$d/md" && tar -xzf "$d/attachments.tgz" -C "$d/md" && rm -f "$d/md/exports/.portico-exports-root" && tar -czf "$d/attachments.tgz" -C "$d/md" . ;;
        globals) cp "$d/manifest.txt" "$d/m"; printf '%s\n' '\! touch /tmp/portico-pwned' >> "$d/globals.sql" ;;                    # a psql metacommand in the superuser role script
        superuser) cp "$d/manifest.txt" "$d/m"; printf '%s\n' 'ALTER ROLE portico_app WITH SUPERUSER;' >> "$d/globals.sql" ;;     # a well-formed statement that grants superuser
        symlink) cp "$d/manifest.txt" "$d/m"; mkdir "$d/sl" && ln -s /etc/passwd "$d/sl/evil" && tar -xzf "$d/attachments.tgz" -C "$d/sl" && tar -czf "$d/attachments.tgz" -C "$d/sl" . ;;   # a link out of the volume
      esac
      mv "$d/m" "$d/manifest.txt"; ( cd "$d" && sum db.dump globals.sql attachments.tgz keys.tgz outbox.tgz manifest.txt > SHA256SUMS )
      tar -cf - -C "$d" db.dump globals.sql attachments.tgz outbox.tgz manifest.txt SHA256SUMS | age -R "$kd/data.pub" > "$dst/data.tar.age"
      tar -cf - -C "$d" keys.tgz | age -R "$kd/keyring.pub" > "$dst/keyring.tar.age"; rm -rf "$d"
    }
    {
      header
      echo "### PROOF SETUP: plant the exports-root marker the W5.4 export store writes (this build has no export store; the marker is a file in the attachments volume like any other)"
      docker run --rm --network none -v "${PROJECT}_attachments:/data" --entrypoint sh "postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5" -c 'mkdir -p /data/exports && : > /data/exports/.portico-exports-root && chown -R 10001:10001 /data/exports && ls -la /data/exports | tail -n +2'
      echo; echo "### backup of the running stack (age: data.tar.age for one holder, keyring.tar.age for another)"
      "$ROOT/deploy/backup.sh" "$bk" > "$DIR/backup.out" 2>&1; rc_backup=$?; cat "$DIR/backup.out"; echo "backup exit code: $rc_backup"
      # THE OPERATOR'S RECORD: the two hash lines backup.sh printed, as the operator copies them off the VM at backup time. Compared with a recomputation, so the record is an assertion and not a copy.
      grep -E '^[0-9a-f]{64}  (data|keyring)\.tar\.age$' "$DIR/backup.out" | sort -k2 > "$REC"; record_of "$bk" | sort -k2 > "$DIR/recomputed.sha256"
      cmp -s "$REC" "$DIR/recomputed.sha256" && echo "operator's record (what backup.sh printed) equals the files' sha256: yes" || { echo "operator's record DIFFERS from the files' sha256"; sec=$((${sec:-0} + 1)); }
      echo; echo "### the output directory, asserted: exactly the two .age names, each file mode 600, the directory mode 700, no SHA256SUMS outside the encryption"
      names="$(ls -A "$bk" | sort | tr '\n' ' ')"; echo "names: $names"; [[ "$names" == "data.tar.age keyring.tar.age " ]] && echo "exactly two .age files: yes" || { echo "exactly two .age files: NO"; sec=$((${sec:-0} + 1)); }
      dm="$(stat -f %Lp "$bk" 2>/dev/null || stat -c %a "$bk")"; echo "directory mode: $dm"; [[ "$dm" == 700 ]] || sec=$((${sec:-0} + 1))
      for f in data.tar.age keyring.tar.age; do fm="$(stat -f %Lp "$bk/$f" 2>/dev/null || stat -c %a "$bk/$f")"; echo "$f mode: $fm"; [[ "$fm" == 600 ]] || sec=$((${sec:-0} + 1)); done
      [[ -z "$(find "$bk" -name 'SHA256SUMS*' | head -1)" ]] && echo "no SHA256SUMS outside the encryption: yes" || { echo "SHA256SUMS found outside the encryption"; sec=$((${sec:-0} + 1)); }
      echo; echo "### backup.sh refuses (exit 64, reason named): a shared recipient, a private key in a recipient file, an existing output directory"
      rr="$DIR/refusals"; mkdir -p "$rr"; cp "$kd/data.pub" "$rr/same.pub"
      cat "$kd/data.key" > "$rr/withkey.pub"
      o1="$("$ROOT/deploy/backup.sh" "$rr/o1" 2>&1 | tail -1)"; PORTICO_KEYRING_RECIPIENTS="$rr/same.pub" "$ROOT/deploy/backup.sh" "$rr/o1" > "$rr/r1.out" 2>&1; c1=$?
      PORTICO_BACKUP_RECIPIENTS="$rr/withkey.pub" "$ROOT/deploy/backup.sh" "$rr/o2" > "$rr/r2.out" 2>&1; c2=$?
      "$ROOT/deploy/backup.sh" "$bk" > "$rr/r3.out" 2>&1; c3=$?
      echo "shared recipient: exit $c1: $(tail -1 "$rr/r1.out" | cut -c1-110)"; echo "private key in a recipient file: exit $c2: $(tail -1 "$rr/r2.out" | cut -c1-110)"; echo "existing output directory: exit $c3: $(tail -1 "$rr/r3.out" | cut -c1-110)"
      [[ $c1 -eq 64 && $c2 -eq 64 && $c3 -eq 64 ]] && grep -q 'share a recipient' "$rr/r1.out" && grep -q 'PRIVATE key' "$rr/r2.out" && grep -q 'exists' "$rr/r3.out" && echo "all three exit 64 and name their reason: yes" || { echo "backup refusals NOT as asserted"; sec=$((${sec:-0} + 1)); }
      d="$(mktemp -d)"; decrypt_to "$bk" "$d"
      cp "$d/manifest.txt" "$OUT/${PROOF_LOG:-backup-restore}-manifest.txt"
      echo; echo "### the manifest (committed as ${PROOF_LOG:-backup-restore}-manifest.txt): the row counts and the attachment checksums, in full"
      sed -n '1,$p' "$d/manifest.txt"
      echo; echo "### unreadable without the key"
      sec="${sec:-0}"
      for needle in PGDMP lakeforest "legal_name" "%PDF-"; do n="$(cat "$bk"/*.age | grep -c -a "$needle" || true)"; echo "occurrences of '$needle' in the .age files: $n"; [[ "$n" == 0 ]] || sec=$((sec + 1)); done
      for pair in "wrong:data.tar.age" "wrong:keyring.tar.age" "keyring:data.tar.age" "data:keyring.tar.age"; do
        k="${pair%%:*}"; f="${pair#*:}"; if age -d -i "$kd/$k.key" < "$bk/$f" > /dev/null 2>&1; then echo "identity '$k' OPENED $f   <-- WRONG"; sec=$((sec + 1)); else echo "identity '$k' cannot open $f: refused"; fi
      done
      age -d -i "$kd/data.key" < "$bk/data.tar.age" > /dev/null 2>&1 && echo "the data identity opens data.tar.age: yes" || { echo "the data identity does NOT open data.tar.age"; sec=$((sec + 1)); }
      echo "SHA256SUMS is inside the encryption: $(tar -tf <(age -d -i "$kd/data.key" < "$bk/data.tar.age") | grep -c '^SHA256SUMS$') copy in data.tar.age, none beside it ($(ls "$bk" | grep -c SHA256SUMS) outside)"
      echo; echo "### a tampered archive is refused before anything is touched (one byte of data.tar.age flipped)"
      t="$DIR/tampered"; rm -rf "$t"; cp -R "$bk" "$t"; sz="$(wc -c < "$t/data.tar.age")"; off=$((sz / 2))
      printf "$(printf '\\x%02x' $(( ($(dd if="$t/data.tar.age" bs=1 skip=$off count=1 2>/dev/null | od -An -tu1 | tr -d ' ') ^ 255) & 255 )))" | dd of="$t/data.tar.age" bs=1 seek=$off conv=notrunc 2>/dev/null
      out="$(restore "$t")"; rc=$?; echo "$out" | tail -2; echo "restore exit code: $rc"
      [[ $rc -ne 0 ]] && echo "TAMPER: refused (exit $rc, the stack was not touched: it is still up: $(app_health))" || { echo "TAMPER: ACCEPTED"; sec=$((sec + 1)); }
      rm -rf "$t" "$d"
      echo; [[ $rc_backup -eq 0 && $sec -eq 0 ]] && echo "BACKUP SECURITY: PASS (unreadable without the key, the two holders cannot read each other's file, SHA256SUMS inside, a changed byte refused)" || echo "BACKUP SECURITY: FAIL ($sec problem(s), backup exit $rc_backup)"

      echo; echo "### RED: three doctored backups (the manifest says something else, SHA256SUMS made to match, re-encrypted). Each is restored into a FRESH stack and must be refused with DIFFER"
      reds=0
      echo "(for these three the forger is assumed to control the operator's record too, so the record is made from the doctored files: they get past the pinned hashes and must be caught by the verification itself)"
      for mode in rows md5 att marker markerdrop; do
        dst="$DIR/doctored-$mode"; rm -rf "$dst"; doctor "$mode" "$bk" "$dst"; record_of "$dst" > "$DIR/doctored-$mode.sha256"
        echo; echo "-- doctored: $mode"; dc --profile '*' down -v --remove-orphans > /dev/null 2>&1
        out="$(REC="$DIR/doctored-$mode.sha256" restore "$dst")"; rc=$?
        # EVERY line that says DIFFER or why it stopped (no head cut: the reason must be the one the case is about)
        echo "$out" | grep -E "DIFFER|RESTORE (VERIFIED|FAILED)|straight after|stopped before|^[<>] " | cut -c1-200; echo "restore exit code: $rc"
        want="DIFFER"; case "$mode" in att|marker|markerdrop) want="attachments DIFFER" ;; esac
        if [[ $rc -ne 0 ]] && grep -q "$want" <<< "$out" && ! grep -q "==> database service" <<< "$out" || { [[ $rc -ne 0 ]] && [[ "$mode" == rows || "$mode" == md5 ]] && grep -q "DIFFER" <<< "$out"; }; then echo "refused, with '$want'$([[ "$mode" == att || "$mode" == marker* ]] && echo ', before any database or volume was touched')"; else echo "NOT REFUSED (wanted exit non-zero and '$want')"; reds=$((reds + 1)); fi
        rm -rf "$dst"
      done
      echo; [[ $reds -eq 0 ]] && echo "RESTORE RED: PASS (five doctored backups exit non-zero and say DIFFER: changed row count and schema md5 stop before the migration job; a changed DOCUMENT attachment hash, a changed zero-byte exports-root marker and a DELETED marker stop before any database or volume is written)" || echo "RESTORE RED: FAIL ($reds doctored backup(s) were not refused)"

      echo; echo "### RED: a CONSISTENT FORGERY (payload altered, SHA256SUMS regenerated, re-encrypted to the real recipient) with the OPERATOR'S REAL RECORD: refused before anything is decrypted"
      forg=0
      doctor rows "$bk" "$DIR/forged"; out="$(restore "$DIR/forged")"; rc=$?
      echo "$out" | grep -E "operator|does NOT match|Nothing was changed" | head -3 | cut -c1-200; echo "restore exit code: $rc"
      if [[ $rc -eq 1 ]] && grep -q "does NOT match the operator's record" <<< "$out" && ! grep -q "==> decrypt" <<< "$out"; then echo "refused by the pinned record, before any decryption: yes"; else echo "NOT REFUSED BY THE RECORD"; forg=$((forg + 1)); fi
      echo; echo "### RED: no record at all (the operator gives none): exit 64, nothing changed"
      out="$(PORTICO_BACKUP_IDENTITY="$kd/data.key" PORTICO_KEYRING_IDENTITY="$kd/keyring.key" "$ROOT/deploy/restore.sh" "$bk" 2>&1)"; rc=$?; echo "$out" | tail -1 | cut -c1-160; echo "restore exit code: $rc"
      [[ $rc -eq 64 ]] && echo "refused without a record: yes" || { echo "restore went on without a record"; forg=$((forg + 1)); }
      echo; echo "### RED: forged contents that get past the hashes (the forger also made the record): globals.sql with a psql metacommand, globals.sql with ALTER ROLE ... SUPERUSER, attachments.tgz with a symlink"
      for mode in globals superuser symlink; do
        dst="$DIR/forged-$mode"; rm -rf "$dst"; doctor "$mode" "$bk" "$dst"; record_of "$dst" > "$DIR/forged-$mode.sha256"
        out="$(REC="$DIR/forged-$mode.sha256" restore "$dst")"; rc=$?
        echo "-- $mode: exit $rc: $(echo "$out" | grep -E '^restore: ' | head -1 | cut -c1-170)"
        if [[ $rc -eq 1 ]] && grep -qE '^restore: (globals.sql holds a line outside the allow-list|attachments.tgz holds a member that is not a regular file)' <<< "$out" && ! grep -q "==> database service" <<< "$out"; then echo "   refused before any database or volume was touched: yes"; else echo "   NOT REFUSED"; forg=$((forg + 1)); fi
        rm -rf "$dst"
      done
      rm -rf "$DIR/forged"
      echo; [[ $forg -eq 0 ]] && echo "RESTORE FORGERY: PASS (a consistent forgery is refused by the pinned record; no record is exit 64; forged globals and a symlink are refused by the allow-list and the member check)" || echo "RESTORE FORGERY: FAIL ($forg)"

      echo; echo "### GREEN: the real backup, restored into a fresh stack (with the operator's real record)"
      dc --profile '*' down -v --remove-orphans > /dev/null 2>&1
      echo "volumes left in this project: $(docker volume ls --filter "label=com.docker.compose.project=$PROJECT" -q | wc -l | tr -d ' ')"
      restore "$bk" > "$DIR/restore.out"; rc=$?; cat "$DIR/restore.out"; echo "restore exit code: $rc"
      grep -q "^RESTORE VERIFIED" "$DIR/restore.out" && grep -q "^exports root marker: present in the backup and present after the restore" "$DIR/restore.out" && [[ $rc -eq 0 ]] && echo "RESTORE: PASS (verified, and the exports-root marker came back)" || echo "RESTORE: FAIL"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  restore-safety)
    # restore.sh refuses a target volume that is not empty (and says how to override), --force-volumes empties only the three file volumes, and files extracted from an archive
    # take the app's owner and a private mode whatever the archive said. Run against the stack the backup-restore step left up (its volumes are NOT empty).
    ensure_env
    kd="$DIR/backup-keys"; bk="$(cat "$DIR/last-backup")"
    export PORTICO_ENV_FILE="$DIR/env" PORTICO_PROJECT="$PROJECT" PORTICO_SRC="$SRC" PORTICO_TAG="$TAG" PORTICO_EXPECT_SHA256="$DIR/operator-record.sha256"
    export PORTICO_COMPOSE_EXTRA="-f $ROOT/deploy/compose.proof.yaml"; [[ -n "${PROOF_SCANNER:-}" ]] || export PORTICO_COMPOSE_EXTRA="-f $ROOT/deploy/compose.legacy-inprocess-scanner.yaml $PORTICO_COMPOSE_EXTRA"
    [[ -n "${PROOF_DIRECT_TLS:-}" ]] && export PORTICO_COMPOSE_EXTRA="$PORTICO_COMPOSE_EXTRA -f $ROOT/deploy/compose.proof-direct-tls.yaml"
    {
      header
      bad=0
      echo "### the database of the running stack has tables: refused (never drops)"
      out="$(PORTICO_BACKUP_IDENTITY="$kd/data.key" PORTICO_KEYRING_IDENTITY="$kd/keyring.key" "$ROOT/deploy/restore.sh" "$bk" 2>&1)"; rc=$?; echo "$out" | tail -2 | cut -c1-200; echo "exit $rc"; [[ $rc -ne 0 ]] || bad=$((bad + 1))
      echo; echo "### a stack with an EMPTY database but NON-EMPTY volumes: refused with the volume named, and nothing changed"
      dc --profile '*' down -v --remove-orphans > /dev/null 2>&1; dc up -d --wait db > /dev/null 2>&1; dc up --no-start app > /dev/null 2>&1
      docker run --rm --network none -v "${PROJECT}_attachments:/data" --entrypoint sh "postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5" -c 'echo leftover > /data/leftover.txt'
      out="$(PORTICO_BACKUP_IDENTITY="$kd/data.key" PORTICO_KEYRING_IDENTITY="$kd/keyring.key" "$ROOT/deploy/restore.sh" "$bk" 2>&1)"; rc=$?; echo "$out" | tail -2 | cut -c1-220; echo "exit $rc"
      [[ $rc -ne 0 ]] && grep -q "not empty" <<< "$out" && grep -q "force-volumes" <<< "$out" || bad=$((bad + 1))
      echo "tables in the database after the refusal: $(psql_db -c "select count(*) from information_schema.tables where table_schema='public'")"
      echo; echo "### with --force-volumes the volumes are emptied and the restore verifies"
      out="$(PORTICO_BACKUP_IDENTITY="$kd/data.key" PORTICO_KEYRING_IDENTITY="$kd/keyring.key" "$ROOT/deploy/restore.sh" --force-volumes "$bk" 2>&1)"; rc=$?; echo "$out" | grep -E "emptied|VERIFIED|FAILED|keys volume" | cut -c1-200; echo "exit $rc"
      [[ $rc -eq 0 ]] || bad=$((bad + 1))
      echo "leftover.txt still there: $(docker run --rm --network none -v "${PROJECT}_attachments:/data:ro" --entrypoint sh "postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5" -c 'ls /data/leftover.txt 2>/dev/null && echo yes || echo no' | tail -1)"
      echo; echo "### an archive that names another owner and a setuid file: extracted as the app (10001) and private (no setuid, mode 600/700), by --no-same-owner --no-same-permissions"
      docker run --rm --network none -v "${PROJECT}_outbox:/data" --entrypoint sh "postgres:16@sha256:e17e86066e5ef83e0952a9347f5c792b7ece00972e2aa787a6986f471b3dd3d5" -c 'cd /tmp && mkdir x && echo hi > x/f && chown 0:0 x/f && chmod 4777 x/f && tar -czf /tmp/evil.tgz -C /tmp/x . && tar -tvzf /tmp/evil.tgz | head -2 && mkdir -p /tmp/o && cd /tmp/o && umask 077 && tar -xzf /tmp/evil.tgz --no-same-owner --no-same-permissions && chown -R 10001:10001 /tmp/o && ls -ln /tmp/o'
      echo; [[ $bad -eq 0 ]] && echo "RESTORE SAFETY: PASS (a non-empty volume is refused and named, --force-volumes empties only the file volumes and the restore then verifies, extraction ignores the archive's owner and mode)" || echo "RESTORE SAFETY: FAIL ($bad)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  specs)
    # The public-intake specs (F1 with attachments, F6, the failed-submit page checks), STRICT, against the stack as it is now (after backup-restore: the RESTORED stack), through the proxy.
    ensure_env
    {
      header; tests_label || tests_bad=1
      served_env
      export PORTICO_STRICT_SURFACES=1
      for f in tests/e2e/flows/f1-public-registration.spec.ts tests/e2e/flows/f6-screen-reader.spec.ts tests/e2e/public-form-errors.spec.ts; do echo "sha256 $(shasum -a 256 "$ROOT/$f" | cut -d' ' -f1)  $f"; done
      ( cd "$ROOT/tests" && npx playwright test e2e/flows/f1-public-registration.spec.ts e2e/flows/f6-screen-reader.spec.ts e2e/public-form-errors.spec.ts --project=e2e --retries=0 2>&1 \
          | grep -E "^  [0-9]+ (passed|failed|skipped)|✘" | sed -E 's/ \([0-9.]+m?s\)//' | tail -8 ) | tee "$DIR/specs.out"
      echo; grep -qE '^  [0-9]+ passed' "$DIR/specs.out" && ! grep -qE '^  [0-9]+ failed' "$DIR/specs.out" && [[ -z "${tests_bad:-}" ]] && echo "SPECS: PASS" || echo "SPECS: FAIL"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  restored-download)
    # After backup-restore: the RESTORED stack serves the restored file to a restored staff account. That needs all three parts of the backup: the database (the document row and the
    # account), the attachments volume (the bytes) and the keys volume (the staff TOTP secret and the session cookies are protected with the restored key ring).
    ensure_env
    acc="${PROOF_ACCOUNTS:-$DIR/accounts.json}"; base="$(tenant_base)"
    {
      header
      doc="$(cat "$DIR/clean-doc" 2>/dev/null)"; [[ -n "$doc" ]] || doc="$(psql_db -c "select id from submission_document limit 1")"
      [[ -n "$doc" ]] || { echo "RESTORED DOWNLOAD: FAIL (no document row in the restored database)"; exit 0; }
      echo "document in the restored database: $doc (scan_status $(psql_db -c "select scan_status from submission_document where id = '$doc'"))"
      r="$(cd "$ROOT" && node deploy/proof/upload-proof.mjs download "$base" "$acc" "$doc")"
      got="$(jget sha256 <<< "$r")"
      echo "download as the restored reviewer: $(jget status <<< "$r") ($(jget content_type <<< "$r")), bytes: $(jget bytes <<< "$r"), sha256 $got"
      want="$(grep -c "$got" "$OUT/${PROOF_MANIFEST:-backup-restore}-manifest.txt" 2>/dev/null || true)"; want="${want:-0}"
      echo "that sha256 appears in the committed backup manifest's attachment list: $([[ "$want" -ge 1 ]] && echo yes || echo NO)"
      if [[ "$(jget status <<< "$r")" == 200 && "$want" -ge 1 ]]; then echo "RESTORED DOWNLOAD: PASS (the restored file, served to the restored account, byte for byte)"; else echo "RESTORED DOWNLOAD: FAIL"; fi
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  pool-budget)
    # PILOT-READINESS gap 22. This is a CONFIGURATION BUDGET: it reads the configured pool caps and max_connections from the RUNNING containers and checks the arithmetic. It does not
    # measure load: the live counts at the end are a floor (pool members open lazily), not evidence that the cap is enough for any traffic.
    ensure_env
    RESERVE=20   # superuser_reserved_connections (3), the migration job, pg_dump, an operator's psql, monitoring, slack
    {
      header
      echo "### CONFIGURATION BUDGET (not a load test): pools as the running app container has them (ConnectionStrings__*: Maximum Pool Size)"
      sum=0
      for k in App Auth Scanner; do
        n="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-app-1" | sed -n "s/^ConnectionStrings__$k=.*Maximum Pool Size=\([0-9]*\).*/\1/p")"
        [[ -z "$n" && "$k" == Scanner && -n "${PROOF_SCANNER:-}" ]] && n="$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-scanner-1" | sed -n "s/^ConnectionStrings__$k=.*Maximum Pool Size=\([0-9]*\).*/\1/p")"
        echo "$k pool: ${n:-none}"; sum=$((sum + ${n:-0}))
      done
      max="$(psql_db -c 'show max_connections')"; sup="$(psql_db -c 'show superuser_reserved_connections')"; idle="$(psql_db -c 'show idle_in_transaction_session_timeout')"
      echo; echo "### the database as it is running"
      echo "max_connections=$max superuser_reserved_connections=$sup idle_in_transaction_session_timeout=$idle"
      echo; echo "### the arithmetic"
      echo "pools total $sum; reserve $RESERVE; limit max_connections - reserve = $((max - RESERVE))"
      [[ $sum -gt 0 && $sum -le $((max - RESERVE)) ]] && echo "POOL BUDGET: PASS (a configuration budget: $sum <= $((max - RESERVE)), headroom $((max - RESERVE - sum)) beyond the reserve; no load was applied)" || echo "POOL BUDGET: FAIL"
      echo; echo "### live: connections held by each login right now (idle pool members open lazily, so this is a floor, not the cap)"
      psql_db -c "select usename, count(*) from pg_stat_activity where usename like 'portico\_%' group by 1 order by 1" | sed 's/^/  /'
    } 2>&1 | sanitise > "$LOG"
    finish ;;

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
      left="$(psql_db -d portico_seedtest -c 'select count(*) from tenant')"; echo "tenants left behind: $left"
      echo "-- the same database, the seed fixed:"
      out="$(dc run --rm --no-deps "${sdb[@]}" -e PORTICO_SEED_FILES=001_lakeforest.sql migrate 2>&1)"; echo "$out" | grep -E "^==> seed|ERROR|migrate ok"
      echo "tenants: $(psql_db -d portico_seedtest -c "select string_agg(slug, ',') from tenant")"
      echo "-- and once more (a re-run):"
      out="$(dc run --rm --no-deps "${sdb[@]}" -e PORTICO_SEED_FILES=001_lakeforest.sql migrate 2>&1)"; echo "$out" | grep -E "^==> seed|ERROR|migrate ok"
      echo "tenants: $(psql_db -d portico_seedtest -c "select string_agg(slug, ',') from tenant")"
      docker exec -e PGPASSWORD="$(envval POSTGRES_PASSWORD)" "${PROJECT}-db-1" psql -X -q -U postgres -d postgres -c 'drop database portico_seedtest' > /dev/null 2>&1
      echo; [[ "$left" == 0 ]] && echo "SEED ONCE: PASS" || echo "SEED ONCE: FAIL"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  scanner-check)
    # deploy/check-scanner.sh: RED with AlertEncrypted off, GREEN with it on. Two throwaway clamd containers of the compose file's own image and pins (portico-w6proof-clamd-red/-green),
    # started and removed here. The "off" configuration is deploy/clamd.conf with AlertEncrypted set to no, written to a temp file (the repository's file is not touched).
    {
      header
      img="clamav/clamav-debian:stable@sha256:cce3e1a43ae2bb40e11335c52c0e1e98273b12fa3d587e617f63a6907cc4b70b"
      sed 's/^AlertEncrypted yes/AlertEncrypted no/;s/^AlertEncryptedDoc yes/AlertEncryptedDoc no/;s/^AlertEncryptedArchive yes/AlertEncryptedArchive no/' "$ROOT/deploy/clamd.conf" > "$DIR/clamd-off.conf"
      echo "deploy/clamd.conf sha256 $(shasum -a 256 "$ROOT/deploy/clamd.conf" | cut -d' ' -f1); the off variant differs in: $(diff "$ROOT/deploy/clamd.conf" "$DIR/clamd-off.conf" | grep -c '^>') line(s), all AlertEncrypted*"
      up() { docker rm -f "$1" > /dev/null 2>&1; docker run -d --rm --name "$1" --cap-drop ALL --cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER --cap-add SETGID --cap-add SETUID --security-opt no-new-privileges:true -v "$2:/etc/clamav/clamd.conf:ro" "$img" > /dev/null
             for _ in $(seq 1 80); do docker exec "$1" clamdcheck.sh > /dev/null 2>&1 && return 0; sleep 3; done; return 1; }
      echo; echo "### RED: clamd running with AlertEncrypted no, checked against the configuration it was started with"
      up portico-w6proof-clamd-red "$DIR/clamd-off.conf" || echo "clamd did not start"
      PORTICO_CLAMD_CONF="$DIR/clamd-off.conf" PORTICO_CLAMD_CONTAINER=portico-w6proof-clamd-red "$ROOT/deploy/check-scanner.sh"; red=$?; echo "check-scanner.sh exit code: $red"
      echo; echo "### RED 2: the FILE says yes but the running clamd was started with no (a clamd not restarted after a change of the file)"
      PORTICO_CLAMD_CONF="$ROOT/deploy/clamd.conf" PORTICO_CLAMD_CONTAINER=portico-w6proof-clamd-red "$ROOT/deploy/check-scanner.sh"; red2=$?; echo "check-scanner.sh exit code: $red2"
      docker rm -f portico-w6proof-clamd-red > /dev/null 2>&1
      echo; echo "### GREEN: clamd running with deploy/clamd.conf"
      up portico-w6proof-clamd-green "$ROOT/deploy/clamd.conf" || echo "clamd did not start"
      PORTICO_CLAMD_CONTAINER=portico-w6proof-clamd-green "$ROOT/deploy/check-scanner.sh"; green=$?; echo "check-scanner.sh exit code: $green"
      docker rm -f portico-w6proof-clamd-green > /dev/null 2>&1
      echo; echo "### no clamd to ask: the check says so (exit 64), it does not pass"
      PORTICO_CLAMD_CONTAINER=portico-w6proof-no-such-clamd "$ROOT/deploy/check-scanner.sh" > "$DIR/none.out" 2>&1; none=$?; tail -2 "$DIR/none.out"; echo "exit code: $none"
      echo; [[ $red -eq 1 && $red2 -eq 1 && $green -eq 0 && $none -eq 64 ]] && echo "SCANNER CHECK: PASS (exit 1 with the option off in the config or in the running daemon, 0 with it on, 64 with nothing to ask)" || echo "SCANNER CHECK: FAIL (red $red, red2 $red2, green $green, none $none)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  signatures)
    # healthcheck.sh and the age of clamd's signature database: a stub clamd on the host answers PING and VERSION with a chosen build date; the app container's real health check
    # is run against it (docker exec, the Scanner__Clamd__Endpoint overridden for that one command). PORTICO_HEALTH_APP=0 so only the scanner part is exercised.
    ensure_env
    {
      header
      want() { :; }
      bad=0
      run() {   # run <label> <stub age> <expected exit> <env assignments...>
        local label="$1" age="$2" want="$3"; shift 3
        python3 "$ROOT/deploy/proof/clamd-stub.py" 55880 "$age" & local spid=$!; sleep 1
        out="$(docker exec -e PORTICO_HEALTH_APP=0 -e Scanner__Clamd__Endpoint=tcp://host.docker.internal:55880 "$@" "${PROJECT}-app-1" /usr/local/bin/healthcheck.sh 2>&1)"; rc=$?
        kill "$spid" 2>/dev/null; wait "$spid" 2>/dev/null
        echo "-- $label: exit $rc $(echo "$out" | head -1 | cut -c1-170)"; [[ $rc -eq $want ]] || { echo "   UNEXPECTED (wanted $want)"; bad=$((bad + 1)); }
      }
      echo "### the container's health check against a stub clamd (limit 72 hours, fail closed)"
      run "database built 1 hour ago"                      1   0 -e PORTICO_SIGNATURE_MAX_AGE_HOURS=72
      run "database built 100 hours ago (past 72)"         100 1 -e PORTICO_SIGNATURE_MAX_AGE_HOURS=72
      run "database built 100 hours ago, limit 120"        100 0 -e PORTICO_SIGNATURE_MAX_AGE_HOURS=120
      run "database built 100 hours ago, warn only"        100 0 -e PORTICO_SIGNATURE_MAX_AGE_HOURS=72 -e PORTICO_SIGNATURE_STALE=warn
      run "VERSION carries no date"                        garbage 1 -e PORTICO_SIGNATURE_MAX_AGE_HOURS=72
      run "nonsense limit"                                 1   1 -e PORTICO_SIGNATURE_MAX_AGE_HOURS=abc
      echo; echo "### the real clamd of this stack, with the default limit"
      echo "clamd VERSION: $(docker exec "${PROJECT}-app-1" bash -c 'exec 3<>/dev/tcp/clamd/3310; printf "zVERSION\0" >&3; head -c 100 <&3 | tr -d "\0"' 2>&1)"
      docker exec -e PORTICO_HEALTH_APP=0 "${PROJECT}-app-1" /usr/local/bin/healthcheck.sh > /dev/null 2>&1; echo "healthcheck.sh with the real clamd (scanner part only): exit $?"
      echo; [[ $bad -eq 0 ]] && echo "SIGNATURES: PASS (a stale or undatable database makes the check unhealthy unless the owner chose warn)" || echo "SIGNATURES: FAIL ($bad unexpected)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  proxy-config)
    # The reference Caddyfile, UNCHANGED, in front of an echo backend that prints the forwarded headers it received, on a scratch network (portico-w6proof-pxnet) of its own.
    ensure_env; app_image_ok || exit 1
    net=portico-w6proof-pxnet; px=portico-w6proof-px; echo_=portico-w6proof-echo; secs="$(envval INTAKE_BODY_DEADLINE_SECONDS)"
    printf '{\n\tauto_https off\n}\n:9999 {\n\trespond "xff={header.X-Forwarded-For} proto={header.X-Forwarded-Proto} host={header.X-Forwarded-Host} fwd={header.Forwarded}"\n}\n' > "$DIR/echo.Caddyfile"
    caddy_img="$(sed -n 's/^    image: \(caddy:2@sha256:[0-9a-f]*\)$/\1/p' "$ROOT/deploy/compose.proof.yaml")"
    {
      header
      echo "Caddyfile sha256 $(shasum -a 256 "$ROOT/deploy/proxy/Caddyfile" | cut -d' ' -f1); image $caddy_img"
      docker rm -f "$px" "$echo_" > /dev/null 2>&1; docker network rm "$net" > /dev/null 2>&1; docker network create "$net" > /dev/null
      docker run -d --rm --name "$echo_" --network "$net" -v "$DIR/echo.Caddyfile:/etc/caddy/Caddyfile:ro" "$caddy_img" > /dev/null
      docker run -d --rm --name "$px" --network "$net" -v "$ROOT/deploy/proxy/Caddyfile:/etc/caddy/Caddyfile:ro" -v "$DIR/certs:/certs:ro" \
        -e PORTICO_BASE_DOMAIN=localhost -e PORTICO_CERT_FILE=/certs/cert.pem -e PORTICO_KEY_FILE=/certs/key.pem -e PORTICO_UPSTREAM="$echo_:9999" -e PORTICO_BODY_SECONDS="$secs" -e PORTICO_BODY_MAX=56MiB "$caddy_img" > /dev/null
      sleep 3
      pxip="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$px")"
      R="--resolve lakeforest.localhost:443:$pxip"
      bad=0; ok() { echo "$1"; }; no() { echo "$1   <-- FAIL"; bad=$((bad + 1)); }
      echo; echo "### port 80 redirects, permanently, to https"
      r="$(client "$net" "curl -s -o /dev/null -w '%{http_code} %{redirect_url}' -H 'Host: lakeforest.localhost' 'http://$pxip/some/path?q=1'")"; echo "$r"; [[ "$r" == "308 https://lakeforest.localhost/some/path?q=1" || "$r" == "301 https://lakeforest.localhost/some/path?q=1" ]] && ok "redirect: ok" || no "redirect: wrong"
      echo; echo "### HSTS on every HTTPS response"
      h="$(client "$net" "curl -sk -D - -o /dev/null $R https://lakeforest.localhost/ | tr -d '\r'")"; echo "$h" | grep -i -E '^(HTTP|strict-transport)'; grep -qi '^strict-transport-security: max-age=31536000; includeSubDomains' <<< "$h" && ok "HSTS: ok" || no "HSTS: missing"
      echo; echo "### TLS 1.2 and up (TLS 1.0 and 1.1 refused, 1.2 and 1.3 accepted)"
      # POSITIVE CONTROL: the same client, with the same flags, handshakes with a server that DOES allow TLS 1.0 (a throwaway openssl s_server). Without it, a refusal below could be the client's own.
      ctl=portico-w6proof-tls10; docker rm -f "$ctl" > /dev/null 2>&1
      docker run -d --rm --name "$ctl" --network "$net" alpine:latest@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf sh -c 'apk add --no-cache openssl >/dev/null 2>&1; openssl req -x509 -newkey rsa:2048 -nodes -keyout /k.pem -out /c.pem -days 1 -subj /CN=x 2>/dev/null; exec openssl s_server -accept 4433 -cert /c.pem -key /k.pem -tls1 -cipher "ALL:@SECLEVEL=0" -www' > /dev/null
      for _ in $(seq 1 30); do client "$net" "curl -sk -m 3 -o /dev/null --ciphers 'DEFAULT:@SECLEVEL=0' --tlsv1.0 --tls-max 1.0 https://$ctl:4433/" > /dev/null 2>&1 && break; sleep 2; done
      cr="$(client "$net" "curl -sk -m 5 -o /dev/null -w '%{http_code}' --ciphers 'DEFAULT:@SECLEVEL=0' --tlsv1.0 --tls-max 1.0 https://$ctl:4433/ 2>&1; echo \" curl exit \$?\"")"; docker rm -f "$ctl" > /dev/null 2>&1
      echo "TLS 1.0 positive control (the same curl against a server that allows TLS 1.0): $cr"
      if grep -q 'curl exit 0' <<< "$cr"; then ok "TLS 1.0 positive control: the client CAN speak TLS 1.0, so a refusal below is the proxy's"; else no "TLS 1.0 positive control FAILED: the client cannot speak TLS 1.0 at all, so the refusals below mean nothing"; fi
      for v in 1.0 1.1; do
        o="$(client "$net" "curl -sk -o /dev/null -w '%{http_code}' --ciphers 'DEFAULT:@SECLEVEL=0' --tlsv$v --tls-max $v $R https://lakeforest.localhost/ 2>&1; echo \" curl exit \$?\"")"; echo "TLS $v: $o"
        grep -q 'curl exit 0' <<< "$o" && no "TLS $v: ACCEPTED" || ok "TLS $v: refused (the handshake failed)"
      done
      for v in 1.2 1.3; do o="$(client "$net" "curl -sk -o /dev/null -w '%{http_code}' --tlsv$v --tls-max $v $R https://lakeforest.localhost/ 2>&1")"; echo "TLS $v (the client is held to exactly that version): $o"; [[ "$o" == 200* ]] && ok "TLS $v: accepted" || no "TLS $v: refused"; done
      echo; echo "### the proxy OVERWRITES forwarded headers (the echo backend prints what it received; the client sent invented values)"
      # The client prints ITS OWN address first, in the same container that makes the request, so the address the backend received can be compared with the real one.
      both="$(client "$net" "echo ip=\$(hostname -i | awk '{print \$1}'); curl -sk $R -H 'X-Forwarded-For: 6.6.6.6, 7.7.7.7' -H 'X-Forwarded-Proto: http' -H 'X-Forwarded-Host: evil.example' -H 'Forwarded: for=6.6.6.6;proto=http' https://lakeforest.localhost/")"
      cip="$(sed -n 's/^ip=//p' <<< "$both" | head -1)"; o="$(grep -v '^ip=' <<< "$both")"
      echo "the client's own address: $cip"; echo "backend received: $o"
      grep -q '6\.6\.6\.6\|7\.7\.7\.7\|evil\.example' <<< "$o" && no "a client-supplied forwarded value survived" || ok "spoofed X-Forwarded-For, -Proto, -Host and Forwarded: all gone"
      [[ -n "$cip" && "$o" == "xff=$cip proto=https host=lakeforest.localhost fwd=" ]] && ok "forwarded headers are exactly: the REAL client address ($cip), https, the real host, no Forwarded header" || no "forwarded headers are not exactly the real client address, https, the host and nothing else"
      echo; echo "### the body cap: 1 MiB passes, 57 MiB (past 56 MiB) is refused 413"
      o1="$(client "$net" "head -c 1048576 /dev/zero > /tmp/b; curl -sk -o /dev/null -w '%{http_code}' $R -X POST --data-binary @/tmp/b https://lakeforest.localhost/")"; echo "1 MiB body: $o1"
      o2="$(client "$net" "head -c 59768832 /dev/zero > /tmp/b; curl -sk -o /dev/null -w '%{http_code}' $R -X POST --data-binary @/tmp/b https://lakeforest.localhost/")"; echo "57 MiB body: $o2"
      [[ "$o1" == 200 && "$o2" == 413 ]] && ok "body cap: ok" || no "body cap: wrong"
      echo; echo "### the config as Caddy loaded it: body timeout equals INTAKE_BODY_DEADLINE_SECONDS ($secs s)"
      adapted="$(docker exec "$px" caddy adapt --config /etc/caddy/Caddyfile --adapter caddyfile 2>/dev/null)"
      # Caddyfile `read_body` is the JSON server's read_timeout: how long the whole request, body included, may take to arrive.
      rb="$(node -e 'const j=JSON.parse(require("fs").readFileSync(0,"utf8")); const s=Object.values(j.apps.http.servers).find(x=>x.tls_connection_policies); console.log(s.read_timeout/1e9)' <<< "$adapted")"
      echo "read timeout (Caddyfile read_body) as loaded: $rb s; header timeout $(node -e 'const j=JSON.parse(require("fs").readFileSync(0,"utf8")); const s=Object.values(j.apps.http.servers).find(x=>x.tls_connection_policies); console.log(s.read_header_timeout/1e9)' <<< "$adapted") s"
      [[ "$rb" == "$secs" ]] && ok "read timeout $rb s = INTAKE_BODY_DEADLINE_SECONDS $secs: ok" || no "read timeout $rb s != $secs"
      pm="$(node -e 'const j=JSON.parse(require("fs").readFileSync(0,"utf8")); const s=Object.values(j.apps.http.servers).find(x=>x.tls_connection_policies); console.log(s.tls_connection_policies.map(p=>(p.protocol_min||"default")+"-"+(p.protocol_max||"default")).join(" "))' <<< "$adapted")"
      echo "TLS policies as loaded (min-max): $pm"; [[ "$pm" == tls1.2-tls1.3* ]] && ok "TLS policy: 1.2 to 1.3: ok" || no "TLS policy: not 1.2 to 1.3"
      docker rm -f "$px" "$echo_" > /dev/null 2>&1; docker network rm "$net" > /dev/null 2>&1
      echo; [[ $bad -eq 0 ]] && echo "PROXY CONFIG: PASS" || echo "PROXY CONFIG: FAIL ($bad)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  proxy)
    # PILOT-READINESS gap 18/security 2, through the stack: the per-client key follows X-Forwarded-For ONLY from the trusted proxy. Needs a tree with Http:TrustedProxies (w1.1e).
    # The key is the sign-in limiter's per-client budget (60 requests a minute under /api/auth): 70 requests as client A exhaust A's budget; B must still be served.
    ensure_env
    {
      header
      h="Host: lakeforest.$(envval PORTICO_BASE_DOMAIN)"; url="http://127.0.0.1:$APPPORT/api/auth/probe"; bad=0
      echo "trusted proxy setting on the running app: $(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-app-1" | grep -E '^Http__TrustedProxies__' | tr '\n' ' ')"
      echo "edge network: $(docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}} gateway {{.Gateway}}{{end}}' "${PROJECT}_edge")"
      echo
      echo "### RED: the trusted proxy is NOT the gateway (172.28.0.77): X-Forwarded-For must be ignored, so A and B share the one key (the gateway)"
      PORTICO_TRUSTED_PROXY=172.28.0.77 dc up -d --no-deps --force-recreate app > /dev/null 2>&1; wait_health healthy 150
      echo "app Http__TrustedProxies: $(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-app-1" | grep -E '^Http__TrustedProxies__' | tr '\n' ' ')"
      a="$(flood 70 -H "$h" -H 'X-Forwarded-For: 203.0.113.10' "$url")"; b="$(flood 1 -H "$h" -H 'X-Forwarded-For: 203.0.113.20' "$url")"
      echo "70 requests claiming to be A (203.0.113.10): $a"; echo "1 request claiming to be B (203.0.113.20): $b"
      grep -q 429 <<< "$a" && grep -q 429 <<< "$b" && echo "RED holds: B was refused too (X-Forwarded-For ignored: one shared key)" || { echo "RED did NOT hold (B was served, or A was never limited)"; bad=$((bad + 1)); }
      echo; echo "### GREEN: the trusted proxy is the gateway (172.28.0.1), as compose.yaml sets it: the key follows X-Forwarded-For through the published port"
      dc up -d --no-deps --force-recreate app > /dev/null 2>&1; wait_health healthy 150
      echo "app Http__TrustedProxies: $(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-app-1" | grep -E '^Http__TrustedProxies__' | tr '\n' ' ')"
      a="$(flood 70 -H "$h" -H 'X-Forwarded-For: 203.0.113.10' "$url")"; b="$(flood 1 -H "$h" -H 'X-Forwarded-For: 203.0.113.20' "$url")"
      echo "70 requests as A (203.0.113.10): $a"; echo "1 request as B (203.0.113.20): $b"
      nl="$(nonlimited "$a")"; bs="$(grep -oE '[0-9]{3}' <<< "$b" | head -1)"
      grep -q 429 <<< "$a" && [[ -n "$nl" && "$bs" == "$nl" ]] && echo "GREEN holds: A is limited, B got exactly the answer an unlimited request gets ($nl, not 429): the key follows X-Forwarded-For from the gateway" || { echo "GREEN did NOT hold"; bad=$((bad + 1)); }
      echo; echo "### THROUGH THE PROXY (the reference Caddyfile at 172.28.0.250): two client containers on the edge network; a spoofed X-Forwarded-For must change nothing"
      dc up -d --no-deps --force-recreate app > /dev/null 2>&1; wait_health healthy 150
      cb="$(docker run -d --rm --network "${PROJECT}_edge" --entrypoint sleep "portico-app:$TAG" 600)"
      cbip="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$cb")"
      th="lakeforest.$(envval PORTICO_BASE_DOMAIN)"; R="--resolve $th:443:172.28.0.250"
      ca="$(docker run --rm --network "${PROJECT}_edge" --entrypoint sh "portico-app:$TAG" -c "for i in \$(seq 1 70); do curl -sk -o /dev/null -w '%{http_code}\n' $R -H 'X-Forwarded-For: $cbip' https://$th/api/auth/probe; done | sort | uniq -c | tr '\n' ' '")"
      cbo="$(docker exec "$cb" sh -c "curl -sk -o /dev/null -w '%{http_code}' $R https://$th/api/auth/probe")"
      echo "client A, 70 requests, each claiming to be client B ($cbip): $ca"; echo "client B, 1 request, honest: $cbo"
      grep -q 429 <<< "$ca" && [[ -n "$(nonlimited "$ca")" && "$cbo" == "$(nonlimited "$ca")" ]] && echo "PROXY KEY holds: A exhausted ITS OWN budget despite claiming to be B; B got exactly the unlimited answer ($cbo, not 429) (the proxy overwrote the header, the app trusted the proxy)" || { echo "PROXY KEY did NOT hold"; bad=$((bad + 1)); }
      docker rm -f "$cb" > /dev/null 2>&1
      echo; echo "### a body that does not arrive within the deadline is cut by the proxy: one byte, then nothing, through the proxy (INTAKE_BODY_DEADLINE_SECONDS=$(envval INTAKE_BODY_DEADLINE_SECONDS))"
      t0=$(date +%s)
      # A raw client: it sends the headers and ONE chunk, then only LISTENS, so the time to the server's answer or close is the server's, not the client's (curl -T - sits in its own stdin read).
      o="$(python3 - "$PORT" "$th" <<'PY'
import socket, ssl, sys, time
port, host = int(sys.argv[1]), sys.argv[2]
ctx = ssl.create_default_context(); ctx.check_hostname = False; ctx.verify_mode = ssl.CERT_NONE
t = ctx.wrap_socket(socket.create_connection(("127.0.0.1", port)), server_hostname=host)
t.sendall(f"POST /api/auth/staff/login HTTP/1.1\r\nHost: {host}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n".encode())
t0 = time.time(); t.settimeout(60)
try: data = t.recv(300).split(b"\r\n")[0].decode(errors="replace") or "closed with no answer"
except Exception as e: data = "no answer: " + type(e).__name__
print(f"{data} after {time.time() - t0:.1f}s")
PY
)"; el=$(( $(date +%s) - t0 ))
      echo "slow body: $o (wall $el s)"
      [[ $el -ge 15 && $el -le 35 && "$o" == *" 408 "* ]] && echo "slow body answered 408 after about $el s, near the $(envval INTAKE_BODY_DEADLINE_SECONDS) s deadline: ok" || { echo "slow body NOT cut near the deadline"; bad=$((bad + 1)); }
      echo; [[ $bad -eq 0 ]] && echo "PROXY: PASS" || echo "PROXY: FAIL ($bad)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  scanner-separation)
    # W2.4 gap 21c: with the scanner overlay the web container holds neither the scanner login nor clamd's address, the scanner container does, they are separate containers
    # (separate PID namespaces), and a file is scanned by the scanner alone.
    ensure_env
    {
      header; bad=0
      web="${PROJECT}-app-1"; sc="${PROJECT}-scanner-1"
      envof() { docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$1"; }
      echo "### the web container's environment: no scanner connection string, no clamd endpoint, no scanner password"
      for k in ConnectionStrings__Scanner Scanner__Clamd__Endpoint PORTICO_SCANNER_PASSWORD; do n="$(envof "$web" | grep -c "^$k=")"; echo "$web has $k: $n"; [[ "$n" == 0 ]] || bad=$((bad + 1)); done
      echo "$web /proc/1/environ mentions portico_scanner: $(docker exec "$web" sh -c 'tr "\0" "\n" < /proc/1/environ | grep -c portico_scanner')"
      echo; echo "### the scanner container's environment: the scanner connection string and clamd's address, and no other login"
      for k in ConnectionStrings__Scanner Scanner__Clamd__Endpoint; do n="$(envof "$sc" | grep -c "^$k=")"; echo "$sc has $k: $n"; [[ "$n" == 1 ]] || bad=$((bad + 1)); done
      for k in ConnectionStrings__App ConnectionStrings__Auth; do n="$(envof "$sc" | grep -c "^$k=")"; echo "$sc has $k: $n"; [[ "$n" == 0 ]] || bad=$((bad + 1)); done
      echo "scanner command: $(docker inspect -f '{{json .Config.Cmd}}' "$sc"); user: $(docker inspect -f '{{.Config.User}}' "$sc"); read_only: $(docker inspect -f '{{.HostConfig.ReadonlyRootfs}}' "$sc")"
      echo "scanner attachments mount: $(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/data/attachments"}}{{.Mode}} rw={{.RW}}{{end}}{{end}}' "$sc")"
      echo; echo "### separate containers: different PID namespaces and no shared processes"
      echo "web PID 1: $(docker exec "$web" sh -c 'tr "\0" " " < /proc/1/cmdline')"; echo "scanner PID 1 is the init, its child: $(docker exec "$sc" sh -c 'for p in /proc/[0-9]*; do tr "\0" " " < $p/cmdline; echo; done | grep dotnet | head -1')"
      echo "networks: web $(docker inspect -f '{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "$web"); scanner $(docker inspect -f '{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "$sc")"
      echo; echo "### the scanner scans (its own log)"
      docker logs "$sc" 2>&1 | grep -iE 'scan pass|scanner' | tail -3 | cut -c1-200
      echo "scanner health: $(docker inspect -f '{{.State.Health.Status}}' "$sc"); web health: $(app_health)"
      echo; [[ $bad -eq 0 ]] && echo "SCANNER SEPARATION: PASS" || echo "SCANNER SEPARATION: FAIL ($bad)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  scanner-canary)
    # W2.8: the scanner runs a startup canary outside Development and Testing and exits 1 unless clamd answers `Heuristics.Encrypted.PDF FOUND` for a tiny encrypted PDF. It waits for a HEALTHY
    # clamd (compose.scanner.yaml) and is restarted by Compose. GREEN with deploy/clamd.conf; RED with AlertEncrypted off (a temporary overlay mounts the "off" file over clamd's config);
    # GREEN again once the real configuration is back. Needs the stack up with the scanner overlay (a tree with src/Portico.Api/Features/Scanning/ScanCanary.cs).
    ensure_env
    sc="${PROJECT}-scanner-1"
    {
      header
      [[ -n "${PROOF_SCANNER:-}" && -f "$SRC/src/Portico.Api/Features/Scanning/ScanCanary.cs" ]] || { echo "SCANNER CANARY: FAIL (this needs the scanner overlay and a tree with ScanCanary.cs)"; exit 0; }
      dep="$(PORTICO_SRC="$SRC" docker compose -p "$PROJECT" $(compose_files) --env-file "$DIR/env" config --format json 2>/dev/null | node -e 'const c=JSON.parse(require("fs").readFileSync(0,"utf8")).services.scanner; console.log("depends_on clamd:", c.depends_on.clamd.condition, "; restart:", c.restart)')"
      echo "compose: $dep"
      sed 's/^AlertEncrypted yes/AlertEncrypted no/;s/^AlertEncryptedDoc yes/AlertEncryptedDoc no/;s/^AlertEncryptedArchive yes/AlertEncryptedArchive no/' "$ROOT/deploy/clamd.conf" > "$DIR/clamd-off.conf"
      printf 'services:\n  clamd:\n    volumes:\n      - %s:/etc/clamav/clamd.conf:ro\n' "$DIR/clamd-off.conf" > "$DIR/clamd-off.compose.yaml"
      echo "clamd.conf settings the scanner relies on: $(grep -E '^(AlertEncrypted|ScanPDF|ScanArchive) ' "$ROOT/deploy/clamd.conf" | tr '\n' ';')"
      state() { echo "scanner: status=$(docker inspect -f '{{.State.Status}}' "$sc") exit=$(docker inspect -f '{{.State.ExitCode}}' "$sc") restarts=$(docker inspect -f '{{.RestartCount}}' "$sc") health=$(docker inspect -f '{{.State.Health.Status}}' "$sc" 2>/dev/null)"; }
      echo; echo "### GREEN: the stack as deployed (AlertEncrypted yes)"
      wait_health healthy 240 "$sc"; state; docker logs "$sc" 2>&1 | grep -iE 'canary|encrypted|scan pass' | tail -3 | cut -c1-220
      g1=0; [[ "$(docker inspect -f '{{.State.Status}}' "$sc")" == running ]] && g1=1
      echo; echo "### RED: clamd recreated with AlertEncrypted no; the scanner recreated against it"
      dc -f "$DIR/clamd-off.compose.yaml" up -d --no-deps --force-recreate clamd > /dev/null 2>&1; wait_health healthy 300 "${PROJECT}-clamd-1"; echo "clamd: $(docker inspect -f '{{.State.Health.Status}}' "${PROJECT}-clamd-1"), with: $(docker exec "${PROJECT}-clamd-1" grep -E '^AlertEncrypted ' /etc/clamav/clamd.conf | tr '\n' ';')"
      dc -f "$DIR/clamd-off.compose.yaml" up -d --no-deps --force-recreate scanner > /dev/null 2>&1
      for _ in $(seq 1 40); do [[ "$(docker inspect -f '{{.State.ExitCode}}' "$sc")" == 1 || "$(docker inspect -f '{{.RestartCount}}' "$sc")" -ge 1 ]] && break; sleep 3; done
      state; docker logs "$sc" 2>&1 | grep -iE 'canary|encrypted|refus' | tail -3 | cut -c1-260
      r=0; scl="$(docker logs "$sc" 2>&1)"   # captured first: `grep -q` on a pipe ends it early and pipefail would call that a failure
      [[ "$(docker inspect -f '{{.RestartCount}}' "$sc")" -ge 1 || "$(docker inspect -f '{{.State.ExitCode}}' "$sc")" == 1 ]] && grep -qiE 'canary failed' <<< "$scl" && r=1
      echo; echo "### GREEN again: the real clamd.conf back, the scanner recreated"
      dc up -d --no-deps --force-recreate clamd > /dev/null 2>&1; wait_health healthy 300 "${PROJECT}-clamd-1"
      dc up -d --no-deps --force-recreate scanner > /dev/null 2>&1; wait_health healthy 240 "$sc"; state
      g2=0; [[ "$(docker inspect -f '{{.State.Status}}' "$sc")" == running && "$(docker inspect -f '{{.RestartCount}}' "$sc")" == 0 ]] && g2=1
      echo; [[ $g1 -eq 1 && $r -eq 1 && $g2 -eq 1 ]] && echo "SCANNER CANARY: PASS (starts with AlertEncrypted yes; exits 1 with it off and says why; starts again once it is back)" || echo "SCANNER CANARY: FAIL (green $g1, red $r, green again $g2)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  proxy-host)
    # THE PRODUCTION PROXY PATH (deploy-1.3 item 4): the reference Caddy on the HOST network, in front of 127.0.0.1:APPPORT (the published port), trusting ONLY the edge gateway. In production
    # the proxy is a process on the VM; the app then sees the bridge gateway as its peer. Measured here: the peer the app really sees (read from the app's own /proc/net/tcp while a request is
    # in flight), then GREEN (trust = the gateway: two clients through the published port get separate budgets) and RED (trust removed: one shared budget).
    # On Docker Desktop (macOS) the "host" network is the Linux VM's, not the Mac's, and the published port is bound by Docker Desktop's own proxy: if the proxy cannot be started or cannot reach the
    # app, or the app does not see the gateway, the result is NOT MEASURED with the reason, never PASS. The operator's version of this step is deploy/proof/pilot-preflight.sh on the pilot VM.
    ensure_env
    {
      header
      th="lakeforest.$(envval PORTICO_BASE_DOMAIN)"; hp=portico-w6proof-hostproxy; nm=0
      echo "docker: $(docker version --format '{{.Server.Os}}, server {{.Server.Version}}'); $(docker info --format '{{.OperatingSystem}}' 2>/dev/null)"
      caddy_img="$(sed -n 's/^    image: \(caddy:2@sha256:[0-9a-f]*\)$/\1/p' "$ROOT/deploy/compose.proof.yaml")"
      gw="$(docker network inspect -f '{{range .IPAM.Config}}{{.Gateway}}{{end}}' "${PROJECT}_edge" 2>/dev/null)"; echo "edge gateway: ${gw:-unknown}; trusted proxy (app env): $(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${PROJECT}-app-1" 2>/dev/null | grep '^Http__TrustedProxies__0=' | cut -d= -f2)"
      docker rm -f "$hp" > /dev/null 2>&1
      docker run -d --rm --name "$hp" --network host -v "$ROOT/deploy/proxy/Caddyfile:/etc/caddy/Caddyfile:ro" -v "$DIR/certs:/certs:ro" \
        -e PORTICO_BASE_DOMAIN="$(envval PORTICO_BASE_DOMAIN)" -e PORTICO_CERT_FILE=/certs/cert.pem -e PORTICO_KEY_FILE=/certs/key.pem -e PORTICO_UPSTREAM="127.0.0.1:$APPPORT" \
        -e PORTICO_BODY_SECONDS="$(envval INTAKE_BODY_DEADLINE_SECONDS)" -e PORTICO_BODY_MAX=56MiB "$caddy_img" > "$DIR/hostproxy.id" 2> "$DIR/hostproxy.err"; sleep 4
      if [[ "$(docker inspect -f '{{.State.Running}}' "$hp" 2>/dev/null)" != true ]]; then
        echo "PROXY HOST: NOT MEASURED (the host-network proxy did not start: $(head -c 200 "$DIR/hostproxy.err" | tr '\n' ' ')$(docker logs "$hp" 2>&1 | tail -2 | tr '\n' ' '))"; exit 0
      fi
      HC=(docker run --rm --network host curlimages/curl:8.10.1)
      code="$("${HC[@]}" -sk -m 8 -o /dev/null -w '%{http_code}' --resolve "$th:443:127.0.0.1" "https://$th/api/auth/probe" 2>&1 || true)"
      echo "a host-network client through the host-network proxy: status $code"
      if [[ "$code" == 000 || -z "$code" ]]; then docker rm -f "$hp" > /dev/null 2>&1; echo "PROXY HOST: NOT MEASURED (the host-network proxy answered nothing: on Docker Desktop its network is the VM's and the published port is not reachable from it as 127.0.0.1:$APPPORT, or host networking is off; the Linux behaviour is only measurable on a Linux host: run deploy/proof/pilot-preflight.sh there)"; exit 0; fi
      echo; echo "### the peer the app sees: a request held open through the proxy, the app's own established connections read from /proc/net/tcp"
      ( (printf 'a'; sleep 14) | "${HC[@]}" -sk -m 20 -o /dev/null --resolve "$th:443:127.0.0.1" -X POST -H 'Transfer-Encoding: chunked' -H 'Content-Type: application/json' -T - "https://$th/api/auth/staff/login" > /dev/null 2>&1 ) &
      held=$!; sleep 5
      peers="$(docker exec "${PROJECT}-app-1" bash -c 'while read -r sl local remote st rest; do [[ "$st" == 01 && "${local##*:}" == 1F90 ]] && { h="${remote%%:*}"; printf "%d.%d.%d.%d\n" 0x${h:6:2} 0x${h:4:2} 0x${h:2:2} 0x${h:0:2}; }; done < /proc/net/tcp' 2>&1 | sort -u | tr '\n' ' ')"
      wait "$held" 2> /dev/null
      echo "peers of the app's port 8080 while the request was in flight: ${peers:-none}"
      if grep -qw -- "$gw" <<< "$peers"; then echo "the app sees the edge GATEWAY ($gw) as its peer: yes (so Http__TrustedProxies__0 = the gateway is the right and only entry)"; else echo "the app does NOT see the gateway as its peer (saw: ${peers:-none})"; nm=$((nm + 1)); fi
      udirect() { "${HC[@]}" sh -c "for i in \$(seq 1 70); do curl -s -o /dev/null -w '%{http_code}\n' -H 'Host: $th' -H 'X-Forwarded-For: $1' http://127.0.0.1:$APPPORT/api/auth/probe; done | sort | uniq -c | tr '\n' ' '"; }
      bad=0
      echo; echo "### GREEN: trust = the gateway only. Two clients through the published port (the way the host proxy reaches it): separate budgets"
      a="$(udirect 203.0.113.10)"; b="$("${HC[@]}" -s -o /dev/null -w '%{http_code}' -H "Host: $th" -H 'X-Forwarded-For: 203.0.113.20' "http://127.0.0.1:$APPPORT/api/auth/probe")"
      echo "70 requests as A: $a"; echo "1 request as B: $b"; nl="$(nonlimited "$a")"
      grep -q 429 <<< "$a" && [[ -n "$nl" && "$b" == "$nl" ]] && echo "GREEN holds: A limited, B got exactly the unlimited answer ($nl)" || { echo "GREEN did NOT hold"; bad=$((bad + 1)); }
      echo; echo "### RED: the gateway is not trusted (Http__TrustedProxies__0 = 172.28.0.77): one shared budget"
      PORTICO_TRUSTED_PROXY=172.28.0.77 dc up -d --no-deps --force-recreate app > /dev/null 2>&1; wait_health healthy 150
      a="$(udirect 203.0.113.10)"; b="$("${HC[@]}" -s -o /dev/null -w '%{http_code}' -H "Host: $th" -H 'X-Forwarded-For: 203.0.113.20' "http://127.0.0.1:$APPPORT/api/auth/probe")"
      echo "70 requests as A: $a"; echo "1 request as B: $b"
      grep -q 429 <<< "$a" && [[ "$b" == 429 ]] && echo "RED holds: B refused too (the claimed address was ignored)" || { echo "RED did NOT hold"; bad=$((bad + 1)); }
      dc up -d --no-deps --force-recreate app > /dev/null 2>&1; wait_health healthy 150
      docker rm -f "$hp" > /dev/null 2>&1
      echo; if [[ $nm -ne 0 ]]; then echo "PROXY HOST: NOT MEASURED (the app did not see the edge gateway as its peer on this host: on Docker Desktop the peer is the VM's; Linux is measured by pilot-preflight.sh)"
      elif [[ $bad -eq 0 ]]; then echo "PROXY HOST: PASS (on this host: the app sees the gateway; green separate budgets; red one shared budget). Linux is NOT claimed: run pilot-preflight.sh on the pilot VM"
      else echo "PROXY HOST: FAIL ($bad)"; fi
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  proxy-form)
    # PILOT-READINESS gap 24, measured: the public form and a browser-style write, through the reference proxy (plain HTTP to the app, X-Forwarded-Proto: https). Run on a stack served
    # through the proxy (run-tier with PROOF_PROXIED=1, or t3/t4). PASS only when the form is served; FAIL is the gap, with the app's own reason.
    ensure_env
    {
      header
      [[ -n "${PROOF_DIRECT_TLS:-}" ]] && { echo "PROXY FORM: FAIL (this stack is served with TLS of its own, not through the proxy: nothing was measured)"; exit 0; }
      th="lakeforest.$(envval PORTICO_BASE_DOMAIN)"; h="https://$th:$PORT"; R="--resolve $th:$PORT:127.0.0.1"
      # A PASS needs a page that EXISTS answering 200 through the proxy. A 404 means the page is not in this tree: that measures nothing and is printed NOT MEASURED, never PASS (deploy-1.3 item 5).
      echo "### GET the public form page through the proxy (the first of these that exists)"
      g=000; page=""
      for page in /register/commercial_registration /register/home_occupancy /register /; do
        g="$(curl -sk -o /dev/null -w '%{http_code}' $R "$h$page")"; echo "GET $page: $g"; [[ "$g" == 200 || "$g" == 5* ]] && break
      done
      echo "the app's own log says: $(docker logs "${PROJECT}-app-1" 2>&1 | grep -m1 -E 'antiforgery|SecurePolicy|not an SSL' | sed 's/^ *//' | cut -c1-240)"
      echo; echo "### a browser-style write (Origin: $h) through the proxy"
      w="$(curl -sk -o /dev/null -w '%{http_code}' $R -X POST -H "Origin: $h" -H 'Content-Type: application/json' -d '{}' "$h/api/staff/submissions")"; echo "status: $w (SameOriginWrites guards /api/staff/**: a same-origin write answers 401, 404 or 405 here, a refused one 403 cross_site_request)"
      echo
      if [[ "$g" != 200 && "$g" != 5* ]]; then echo "PROXY FORM: NOT MEASURED (no public form page answered 200 or 5xx through the proxy: last status $g; a 404 is not a pass, and nothing here says gap 24 is closed)"; exit 0; fi
      [[ "$g" == 200 && "$w" != 403 && "$w" != 5* ]] && echo "PROXY FORM: PASS (a page that exists answers 200 behind the proxy and a same-origin write is not refused as cross-origin: form $page $g, write $w)" || echo "PROXY FORM: FAIL (gap 24 is open in this tree: form $g, write $w; the app does not honour X-Forwarded-Proto behind a TLS proxy)"
    } 2>&1 | sanitise > "$LOG"
    finish ;;

  down) dc --profile '*' down -v --remove-orphans 2>&1 | tail -3 ;;

  *) sed -n '2,16p' "$0"; exit 64 ;;
esac
