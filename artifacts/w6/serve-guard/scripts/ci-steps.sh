#!/usr/bin/env bash
# Runs the `run:` steps of ONE job of a tree's .github/workflows/portico-tests.yml, in the workflow's order, each in its own `bash -e` (GitHub's default shell on Linux) from the directory the
# workflow gives it (defaults.run.working-directory, or the step's own). It is "CI-shaped": the step text is the workflow's own, read from the tree, never retyped here, so a workflow edit that breaks
# a step breaks it here.
#   artifacts/w6/serve-guard/scripts/ci-steps.sh <tree dir> <job id>
# env (from the caller): PGPORT and PGPASSWORD of the server to run against. The job's own env: block supplies the rest (PGHOST, PGUSER, PSQL); PGHOST stays whatever the workflow says.
# Stops at the first failing step, as a job does. Steps that need `npm` (a registry and node_modules) are SKIPPED, and said so by name: this check is about the database steps.
# Exit: 0 every step that ran passed; 1 a step failed; 2 usage.
set -u
tree="${1:?tree dir}"; job="${2:?job id}"
[[ -d "$tree/.github/workflows" ]] || { echo "no workflow in $tree" >&2; exit 2; }
W="$(mktemp -d "${TMPDIR:-/tmp}/ci-steps.XXXXXX")"; trap 'rm -rf "$W"' EXIT
mkdir -p "$W/runner-temp"
python3 - "$tree" "$job" "$W" <<'PY' || exit 2
import sys, yaml, os
tree, job, out = sys.argv[1:4]
wf = yaml.safe_load(open(os.path.join(tree, ".github/workflows/portico-tests.yml")))
j = wf["jobs"][job]
wd = (wf.get("defaults", {}).get("run", {}) or {}).get("working-directory", ".")
wd = ((j.get("defaults", {}) or {}).get("run", {}) or {}).get("working-directory", wd)
with open(os.path.join(out, "env"), "w") as f:
    for k, v in (j.get("env") or {}).items():
        v = str(v)
        if "${{" in v: continue
        f.write(f"{k}={v}\n")
n = 0
for s in j.get("steps", []):
    if "run" not in s: continue
    n += 1
    open(os.path.join(out, f"{n:02d}.sh"), "w").write(s["run"])
    open(os.path.join(out, f"{n:02d}.name"), "w").write(s.get("name", s["run"].splitlines()[0]))
    open(os.path.join(out, f"{n:02d}.wd"), "w").write(s.get("working-directory", wd))
print(n)
PY
envargs=(); while IFS= read -r l; do [[ -n "$l" ]] && envargs+=("$l"); done < "$W/env"
envargs+=("RUNNER_TEMP=$W/runner-temp" "GITHUB_WORKSPACE=$tree" "CI=true")
[[ -n "${PGPORT:-}" ]] && envargs+=("PGPORT=$PGPORT"); [[ -n "${PGPASSWORD:-}" ]] && envargs+=("PGPASSWORD=$PGPASSWORD")
echo "job $job of $(git -C "$tree" rev-parse --short HEAD 2>/dev/null || echo tree): job env $(grep -v PASSWORD "$W/env" | tr '\n' ' ')+ PGPORT, PGPASSWORD from the server"
ran=0; skipped=0
for f in "$W"/[0-9][0-9].sh; do
  id="$(basename "$f" .sh)"; name="$(cat "$W/$id.name")"; wd="$(cat "$W/$id.wd")"
  if grep -qE '^[[:space:]]*npm ' "$f" || [[ "$name" == "Load twice and reconcile counts" ]]; then
    echo "STEP $id [$name]: SKIPPED (needs npm and the generated dataset; not a database-guard step)"; skipped=$((skipped + 1)); continue
  fi
  ( cd "$tree/$wd" && env "${envargs[@]}" bash -e "$f" > "$W/$id.out" 2>&1 )
  rc=$?; ran=$((ran + 1))
  echo "STEP $id [$name] (in $wd): exit $rc"
  if [[ $rc -ne 0 ]]; then
    grep -v '^[[:space:]]*$' "$W/$id.out" | tail -6 | sed 's/^/    | /'
    echo "JOB RESULT: FAILED at step $id [$name] ($ran ran, $skipped skipped)"; exit 1
  fi
  grep -E '^(SUITE |registration ok|marked |already marked|8000 businesses|rollback_00)' "$W/$id.out" | sed 's/^/    | /'
done
echo "JOB RESULT: success ($ran steps ran, $skipped skipped)"
