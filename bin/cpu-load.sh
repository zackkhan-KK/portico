#!/usr/bin/env bash
# Runs a command while N busy loops hold the CPUs: a stand-in for a loaded machine (a shared agent box, or a 2 vCPU runner). It starts the loops itself, and stops exactly those
# PIDs when the command ends (never by name).   bin/cpu-load.sh <N loops> <command> [args...]
set -u
n="${1:?number of busy loops}"; shift
pids=()
for _ in $(seq 1 "$n"); do ( while :; do :; done ) & pids+=($!); done
trap 'kill "${pids[@]}" 2>/dev/null; wait "${pids[@]}" 2>/dev/null' EXIT
echo "load: $n busy loops (pids ${pids[0]}..${pids[$((n - 1))]}) on $(sysctl -n hw.ncpu 2>/dev/null || nproc) cpus"
"$@"
