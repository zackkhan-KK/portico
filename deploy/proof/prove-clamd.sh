#!/usr/bin/env bash
# What the sidecar's clamd configuration detects: deploy/proof/clamd-pdf-probe.py against (1) the configuration this branch had BEFORE the scanning options were written out
# (git show a970a95:deploy/clamd.conf) and (2) deploy/clamd.conf as it is now. Two throwaway containers of the same image the compose file uses, named portico-w6proof-clamd-old/-new,
# started and removed by this script.
#   deploy/proof/prove-clamd.sh <out file>
set -u
cd "$(dirname "$0")/../.." || exit 1
OUT="${1:?out file}"; IMAGE="${CLAMD_IMAGE:-clamav/clamav-debian:stable}"; T="$(mktemp -d "${TMPDIR:-/tmp}/clamd-probe.XXXXXX")"
git show a970a95:deploy/clamd.conf > "$T/old.conf"
up() {   # name port conf
  docker rm -f "$1" > /dev/null 2>&1
  docker run -d --name "$1" -p "127.0.0.1:$2:3310" -v "$3:/etc/clamav/clamd.conf:ro" "$IMAGE" > /dev/null || return 1
  for _ in $(seq 1 90); do
    python3 -c "
import socket,sys
try:
    s=socket.create_connection(('127.0.0.1',$2),2); s.sendall(b'zPING\0'); sys.exit(0 if s.recv(10).startswith(b'PONG') else 1)
except OSError: sys.exit(1)" && return 0
    sleep 3
  done
  return 1
}
{
  git rev-parse HEAD
  echo "sha256 $(shasum -a 256 deploy/clamd.conf | cut -d' ' -f1)  deploy/clamd.conf"
  echo "sha256 $(shasum -a 256 "$T/old.conf" | cut -d' ' -f1)  deploy/clamd.conf at a970a95 (before)"
  echo "sha256 $(shasum -a 256 deploy/proof/clamd-pdf-probe.py | cut -d' ' -f1)  deploy/proof/clamd-pdf-probe.py"
  echo "image $IMAGE, $(docker run --rm --entrypoint clamd "$IMAGE" --version)"
  for which in old new; do
    conf="$T/old.conf"; port=55312
    if [[ $which == new ]]; then conf="$PWD/deploy/clamd.conf"; port=55313; fi
    echo; echo "### $which configuration"
    if up "portico-w6proof-clamd-$which" "$port" "$conf"; then
      CLAMD_PORT=$port python3 deploy/proof/clamd-pdf-probe.py; echo "exit=$?"
    else
      echo "clamd did not answer"
    fi
    docker rm -f "portico-w6proof-clamd-$which" > /dev/null 2>&1
  done
} 2>&1 | tee "$OUT"
