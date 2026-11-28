#!/usr/bin/env bash
# The FULL mutation gate of a tree, as the CI mutation job runs it (the norm_line self-test, then db/tests/mutation_gate.sh --require-full --survivor-ledger db/tests/mutation-survivors.json), against a
# throwaway Postgres this script starts (docker run --rm, named portico-w6gate31-<pid>, published on 127.0.0.1 ONLY, random password) and removes at the end. No other container is touched.
#   artifacts/w6/serve-guard/scripts/run-gate-31.sh <prev:<ref> | new> <out file>
#   prev:<ref> = the tree of <ref>;  new = this checkout's HEAD (committed)
# The tree is extracted with `git archive` into a temp directory (a throwaway git repository). The cluster is marked by that tree's own helper. The first line of the record is `git rev-parse HEAD`; paths, the port
# and process ids are normalised as the record is written, never afterwards. The gate's own checks decide the result: the survivor set must EQUAL the committed ledger, with no inert mutant and no infra error.
set -u
cd "$(dirname "$0")/../../../.." || exit 1
mode="${1:?prev:<ref> | new}"; OUT="${2:?out file}"
case "$mode" in
  prev:*) TREE_REF="$(git rev-parse "${mode#prev:}")" ;;
  new)    TREE_REF="$(git rev-parse HEAD)"; [[ -z "$(git status --porcelain -- bin setup.sh db .github)" ]] || { echo "commit first: the tree under test is HEAD" >&2; exit 2; } ;;
  *) echo "usage: prev:<ref> | new" >&2; exit 64 ;;
esac
T="$(mktemp -d "${TMPDIR:-/tmp}/run-gate-31.XXXXXX")"; TREE="$T/tree"; mkdir -p "$TREE"
git archive "$TREE_REF" | tar -x -C "$TREE"
( cd "$TREE" && git init -q && git add -A && git -c user.name=proof -c user.email=proof@localhost commit -qm "tree of $TREE_REF" )
NAME="portico-w6gate31-$$"; PW="$(openssl rand -hex 16)"
PORT="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
docker run -d --rm --name "$NAME" -p "127.0.0.1:$PORT:5432" -e POSTGRES_PASSWORD="$PW" postgres:16 > /dev/null || exit 3
trap 'docker stop "$NAME" > /dev/null 2>&1; rm -rf "$T"' EXIT
for _ in $(seq 1 60); do docker exec "$NAME" pg_isready -q -U postgres 2>/dev/null && break; sleep 1; done
sleep 2
norm() { sed -E "s#$(printf '%s' "$T" | sed 's/[.[\*^$]/\\&/g')#<tmp>#g; s#$(printf '%s' "$PWD" | sed 's/[.[\*^$]/\\&/g')#<repo>#g; s#/(private/)?var/folders/[A-Za-z0-9_/.-]*#<tmp>#g; s#/Users/[A-Za-z0-9._-]+#<home>#g; s#:$PORT#:<port>#g; s#mg_[0-9]{10}_[0-9]+#mg_<epoch>_<pid>#g"; }
{
  git rev-parse HEAD
  echo "tree under test: $mode = $TREE_REF; gate sha256 $(shasum -a 256 "$TREE/db/tests/mutation_gate.sh" | cut -d' ' -f1); guard sha256 $(shasum -a 256 "$TREE/bin/throwaway-guard.sh" | cut -d' ' -f1)"
  echo "server: docker run --rm postgres:16, published on 127.0.0.1:$PORT only, random password"
  cd "$TREE" || exit 3
  export PGHOST=127.0.0.1 PGPORT="$PORT" PGUSER=postgres PGPASSWORD="$PW"
  echo "### mark the cluster (the tree's own helper)"
  bin/mark-throwaway-cluster.sh; echo "mark exit=$?"
  echo "### gate self-test (norm_line)"
  db/tests/mutation_gate_selftest.sh; echo "selftest exit=$?"
  echo "### the gate, as CI runs it"
  db/tests/mutation_gate.sh --require-full --survivor-ledger db/tests/mutation-survivors.json --out-root "$T/mutation"; echo "gate exit=$?"
} 2>&1 | norm | tee "$OUT"
