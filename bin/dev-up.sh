#!/usr/bin/env bash
# Portico local bring-up. One command from a clean machine to a served page.
#
#   bin/dev-up.sh              database, setup.sh, then the app
#   bin/dev-up.sh --no-app     stop after setup.sh
#   bin/dev-up.sh --reset      destroy the database volume first (compose only)
#
# A Postgres already listening on PGPORT is used as it is; the compose one is started only when nothing answers there.
#
# Overridable: PGPORT, PGPASSWORD (superuser), PORTICO_APP_PASSWORD,
# PORTICO_AUTH_PASSWORD, DB. Defaults are local-only development values.
#
# MARKING. setup.sh (run below) refuses a Postgres that was not marked as a throwaway (bin/throwaway-guard.sh), and this script never marks one itself: a marker set by the script that is
# pointed at the server marks nothing. On the FRESH volume this script makes (bin/dev-up.sh --reset, then --no-app, or just let setup.sh refuse once), mark it yourself, once:
#   PGHOST=localhost PGPORT=5432 PGUSER=postgres PGPASSWORD=postgres bin/mark-throwaway-cluster.sh
# The helper refuses a volume that already holds anything (a database, a user object, schema, function, extension or role): `bin/dev-up.sh --reset` first.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

RUN_APP=1
RESET=0
for a in "$@"; do
  case "$a" in
    --no-app) RUN_APP=0 ;;
    --reset)  RESET=1 ;;
    -h|--help) sed -n '2,14p' "$0"; exit 0 ;;
    *) echo "unknown argument: $a" >&2; exit 2 ;;
  esac
done

# psql defaults to a unix socket, which a port-published container does not have.
# Forcing PGHOST to a TCP address is the whole reason this script exists.
export PGHOST="${PGHOST:-localhost}"
export PGPORT="${PGPORT:-5432}"
export PGUSER="${PGUSER:-postgres}"
export PGPASSWORD="${PGPASSWORD:-postgres}"
export DB="${DB:-portico}"
export PORTICO_APP_PASSWORD="${PORTICO_APP_PASSWORD:-portico-app-dev}"
# setup.sh refuses equal app and auth passwords once migration 010 lands.
export PORTICO_AUTH_PASSWORD="${PORTICO_AUTH_PASSWORD:-portico-auth-dev}"

# Loopback guard. This script sets role passwords and runs setup.sh, which drops
# and recreates databases. Two reviewers found the same defect in bin/serve-app.sh
# independently: it did that against whatever PG* happened to point at. Refuse
# anything but loopback unless the caller says so out loud.
case "$PGHOST" in
  localhost|127.0.0.1|::1|*.localhost) ;;
  *)
    if [[ "${PORTICO_DEV_UP_ALLOW_REMOTE:-}" != "1" ]]; then
      echo "REFUSED: PGHOST is '$PGHOST', which is not loopback." >&2
      echo "  This script sets role passwords and setup.sh drops and recreates databases." >&2
      echo "  If you really mean a non-loopback host, set PORTICO_DEV_UP_ALLOW_REMOTE=1." >&2
      exit 1
    fi
    echo "WARNING: running against non-loopback host '$PGHOST' because PORTICO_DEV_UP_ALLOW_REMOTE=1" >&2
    ;;
esac

# A Postgres already listening on PGPORT (a native Homebrew postgresql@16, another window's container) is USED, not fought: starting the compose one
# beside it either dies on the bind (Linux) or, on Docker Desktop, starts a SECOND server on 0.0.0.0:PGPORT next to a native one on 127.0.0.1:PGPORT,
# after which 127.0.0.1 and ::1 reach different databases. pg_isready needs no password: 0 accepting, 1 rejecting (starting up), 2 no answer.
command -v pg_isready >/dev/null || { echo "pg_isready is not on PATH (it ships with psql: brew install postgresql@16)." >&2; exit 1; }
set +e; pg_isready -q -h "$PGHOST" -p "$PGPORT" -t 3; ready=$?; set -e
case "$ready" in
  0)
    if [[ "$RESET" == 1 ]]; then
      echo "REFUSED: --reset destroys the compose database volume, but the Postgres on ${PGHOST}:${PGPORT} is already running and is not that volume." >&2
      echo "  Stop it first, or run without --reset to use it." >&2
      exit 1
    fi
    echo "==> using the Postgres already listening on ${PGHOST}:${PGPORT} (not starting the compose one)"
    echo "    $(psql -X -At -d postgres -c 'select version()' 2>&1 | head -1)"
    ;;
  1)
    echo "a Postgres on ${PGHOST}:${PGPORT} is rejecting connections (starting up or shutting down). Wait for it, or stop it, then re-run." >&2
    exit 1 ;;
  2)
    command -v docker >/dev/null || { echo "nothing is listening on ${PGHOST}:${PGPORT} and docker is not on PATH. Start Docker Desktop, or a native postgresql@16 on that port." >&2; exit 1; }
    docker info >/dev/null 2>&1 || { echo "nothing is listening on ${PGHOST}:${PGPORT} and the docker daemon is not responding. Start Docker Desktop." >&2; exit 1; }

    if [[ "$RESET" == 1 ]]; then
      echo "==> destroying the database volume"
      docker compose down -v
    fi

    echo "==> starting postgres 16 on ${PGHOST}:${PGPORT}"
    if ! docker compose up -d --wait db 2>/dev/null; then
      # --wait needs a recent Compose; fall back to polling.
      docker compose up -d db
      for _ in $(seq 1 40); do
        docker compose exec -T db pg_isready -U postgres -d postgres >/dev/null 2>&1 && break
        sleep 2
      done
    fi
    docker compose exec -T db pg_isready -U postgres -d postgres >/dev/null \
      || { echo "postgres did not become ready. 'docker compose logs db' has the reason." >&2; exit 1; }
    ;;
  *)
    echo "pg_isready could not check ${PGHOST}:${PGPORT} (exit $ready: bad parameters)." >&2
    exit 1 ;;
esac

echo "==> confirming the migration role is a true superuser (migration 008 requires it)"
if [[ "$(psql -tAX -d postgres -c "select rolsuper from pg_roles where rolname = current_user")" != "t" ]]; then
  echo "FATAL: ${PGUSER} is not a superuser, so migration 008 will refuse to run." >&2
  exit 1
fi

echo "==> setup.sh: migrations, Lake Forest seed, every db suite"
./setup.sh

echo
echo "==> preflight for the browser"
if ! grep -qE '^[^#]*[[:space:]]lakeforest\.localhost([[:space:]]|$)' /etc/hosts 2>/dev/null; then
  echo "  NOTE  the tenant is the first label of the host, and macOS does not reliably"
  echo "        resolve *.localhost. If the browser cannot find the host, run:"
  echo "          echo '127.0.0.1 lakeforest.localhost' | sudo tee -a /etc/hosts"
else
  echo "  ok    lakeforest.localhost is in /etc/hosts"
fi
if command -v dotnet >/dev/null && ! dotnet dev-certs https --check >/dev/null 2>&1; then
  echo "  NOTE  session cookies are __Host- prefixed, so HTTPS is required. Run:"
  echo "          dotnet dev-certs https --trust"
else
  echo "  ok    https development certificate is trusted"
fi

CONN="Host=${PGHOST};Port=${PGPORT};Database=${DB};Username=portico_app;Password=${PORTICO_APP_PASSWORD}"
echo
if [[ "$RUN_APP" == 0 ]]; then
  echo "Database ready. Start the app with:"
  echo "  ConnectionStrings__App=\"${CONN}\" dotnet run --project src/Portico.Api"
  exit 0
fi

echo "==> starting the app. Open https://lakeforest.localhost:7030/register"
echo
exec env ConnectionStrings__App="$CONN" dotnet run --project src/Portico.Api
