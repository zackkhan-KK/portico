#!/usr/bin/env bash
# A Postgres 16 cluster made for one CI job (or one local proof) and thrown away after it. It replaces `services: postgres` on the self-hosted runner
# (docs/SELF-HOSTED-RUNNER.md), and it is what keeps every job on a clean server now that there is no container to throw away.
#
#   bin/pg16-throwaway.sh start DIR     initdb a NEW cluster in DIR (must not exist), start it on 127.0.0.1 only, mark it a throwaway, print its PG* env
#   bin/pg16-throwaway.sh stop DIR      stop it and delete DIR (harmless if it is already gone)
#
# Local use:  eval "$(bin/pg16-throwaway.sh start "$TMPDIR/pg")"; ./setup.sh; bin/pg16-throwaway.sh stop "$TMPDIR/pg"
# In Actions the env also goes to $GITHUB_ENV, the binaries to $GITHUB_PATH, and the password is masked.
#
# WHY A NEW CLUSTER PER JOB, NOT THE LONG-LIVED ONE ON 5432. On the build Mac, 127.0.0.1:5432 is not the Homebrew server: another process holds it, and the Homebrew
# server's own log says "could not bind IPv4 address 127.0.0.1: Address already in use" and serves ::1 and the /tmp socket only. Every other window and project on this
# machine also uses 5432, and setup.sh drops databases by fixed name (portico_t_<suite>), so a CI job and a local run on one shared server destroy each other's work.
# A new cluster on its own port is the same contract the container gave: created for this run, fresh, marked by its creator, gone afterwards.
#
# THE IDENTITY CHECK. After start, the server that answers on 127.0.0.1:PORT must report the system identifier of THIS data directory (pg_controldata). If anything else
# answers on that port, the script stops before the cluster is marked or used.
#
# PORTICO_PG16_BIN overrides the binaries (default: Homebrew's postgresql@16, pinned: the project is verified against 16 and an unpinned install gets 17 or 18).
# PORTICO_PG16_PORT asks for one port; otherwise a free one is picked in 20000-29999.
# Superuser: `postgres`, the bootstrap superuser (oid 10), with a random password made here. Migration 008 requires a true superuser.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
PGBIN="${PORTICO_PG16_BIN:-/opt/homebrew/opt/postgresql@16/bin}"

die() { echo "pg16-throwaway: $*" >&2; exit 1; }
usage() { sed -n '5,7p' "$0" >&2; exit 64; }

[[ $# -eq 2 ]] || usage
cmd="$1"; dir="$2"
[[ "$dir" == /* ]] || die "DIR must be an absolute path (got '$dir')"

case "$cmd" in
stop)
  if [[ -f "$dir/data/postmaster.pid" ]]; then "$PGBIN/pg_ctl" -D "$dir/data" -m fast -w -t 30 stop >/dev/null 2>&1 || "$PGBIN/pg_ctl" -D "$dir/data" -m immediate stop >/dev/null 2>&1 || true; fi
  # Only a directory this script made is deleted: it holds the stamp written at start.
  if [[ -d "$dir" ]]; then
    [[ -f "$dir/.pg16-throwaway" ]] || die "$dir was not made by this script (no .pg16-throwaway stamp); not deleting it"
    rm -rf "$dir"
  fi
  echo "stopped and removed $dir"
  exit 0 ;;
start) ;;
*) usage ;;
esac

[[ -x "$PGBIN/postgres" ]] || die "no postgres binary at $PGBIN (brew install postgresql@16, or set PORTICO_PG16_BIN)"
ver="$("$PGBIN/postgres" --version)"
[[ "$ver" =~ \(PostgreSQL\)\ 16\. ]] || die "$PGBIN/postgres is '$ver', not 16. The project is verified against 16 only."
[[ ! -e "$dir" ]] || die "$dir already exists: start makes a NEW cluster, so the directory must not exist (stop it first)"

# A locale for the server itself. Under launchd (the runner's LaunchAgent) there is no LANG or LC_ALL, and postgres on macOS then dies at start with
# "postmaster became multithreaded during startup" (the first run on the runner, 28 Nov). The same locale initdb is given below.
export LC_ALL=en_US.UTF-8 LANG=en_US.UTF-8

mkdir -p "$dir"
touch "$dir/.pg16-throwaway"
pw="$(openssl rand -hex 24)"
( umask 077; printf '%s\n' "$pw" > "$dir/pwfile" )
"$PGBIN/initdb" -D "$dir/data" -U postgres -A scram-sha-256 --pwfile="$dir/pwfile" -E UTF8 --locale=en_US.UTF-8 --no-instructions > "$dir/initdb.log" 2>&1 \
  || { tail -20 "$dir/initdb.log" >&2; die "initdb failed"; }
rm -f "$dir/pwfile"
sysid="$("$PGBIN/pg_controldata" -D "$dir/data" | sed -n 's/^Database system identifier:[[:space:]]*//p')"
[[ -n "$sysid" ]] || die "could not read the system identifier of $dir/data"

# TCP on 127.0.0.1 only, no unix socket (nothing can reach it by a socket default). max_connections and shared_buffers are the postgres:16 image's defaults, set
# explicitly because initdb sizes them from the host (the mutation gate runs copies in parallel). fsync is off: the cluster is deleted after the job. A port that is taken fails the bind, and with one listen address postgres exits, so
# the next port is tried.
if [[ -n "${PORTICO_PG16_PORT:-}" ]]; then ports=("$PORTICO_PG16_PORT"); else ports=(); for _ in $(seq 1 20); do ports+=($((20000 + RANDOM % 10000))); done; fi
port=""
for p in "${ports[@]}"; do
  rm -f "$dir/server.log"
  if "$PGBIN/pg_ctl" -D "$dir/data" -l "$dir/server.log" -w -t 30 \
       -o "-p $p -c listen_addresses=127.0.0.1 -c unix_socket_directories='' -c max_connections=100 -c shared_buffers=128MB -c fsync=off -c full_page_writes=off -c synchronous_commit=off" start >/dev/null 2>&1; then
    port="$p"; break
  fi
  # Only a taken port is worth another try. Any other start failure is the same on every port: stop now, with the server's reason.
  grep -qE 'could not bind|Address already in use' "$dir/server.log" 2>/dev/null || { tail -8 "$dir/server.log" >&2 2>/dev/null || true; die "postgres did not start on 127.0.0.1:$p (reason above)"; }
done
[[ -n "$port" ]] || { tail -20 "$dir/server.log" >&2 || true; die "could not start on any of: ${ports[*]}"; }

export PGHOST=127.0.0.1 PGPORT="$port" PGUSER=postgres PGPASSWORD="$pw"
unset PGHOSTADDR PGSERVICE PGSERVICEFILE PGDATABASE
got="$("$PGBIN/psql" -X -At -d postgres -c "select system_identifier from pg_control_system()" 2>&1)" || die "cannot connect to 127.0.0.1:$port ($got)"
[[ "$got" == "$sysid" ]] || { "$PGBIN/pg_ctl" -D "$dir/data" -m immediate stop >/dev/null 2>&1 || true; die "127.0.0.1:$port answers with system identifier $got, not $sysid of $dir/data: another server holds this port. Nothing was marked."; }
super="$("$PGBIN/psql" -X -At -d postgres -c "select rolsuper::text || ' ' || oid from pg_roles where rolname = current_user")"
[[ "$super" == "true 10" ]] || die "postgres is not the bootstrap superuser here ($super)"

PATH="$PGBIN:$PATH" bin/mark-throwaway-cluster.sh >&2

if [[ -n "${GITHUB_ENV:-}" ]]; then
  echo "::add-mask::$pw"
  { echo "PGHOST=127.0.0.1"; echo "PGPORT=$port"; echo "PGUSER=postgres"; echo "PGPASSWORD=$pw"; echo "PORTICO_PG16_DIR=$dir"; } >> "$GITHUB_ENV"
  echo "$PGBIN" >> "$GITHUB_PATH"
  echo "postgres 16 on 127.0.0.1:$port ($ver, system identifier $sysid), marked throwaway, data in $dir" >&2
else
  printf 'export PATH=%q:"$PATH" PGHOST=127.0.0.1 PGPORT=%q PGUSER=postgres PGPASSWORD=%q PORTICO_PG16_DIR=%q\n' "$PGBIN" "$port" "$pw" "$dir"
  printf 'unset PGHOSTADDR PGSERVICE PGSERVICEFILE PGDATABASE\n'
  echo "# postgres 16 on 127.0.0.1:$port, system identifier $sysid, marked throwaway" >&2
fi
