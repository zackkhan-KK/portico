#!/usr/bin/env bash
# Applies ONE mutant (artifacts/w3/w8-reds/mutants/<name>.patch) to an export of HEAD and runs the suite that must catch it there,
# leaving this checkout untouched. A mutant is caught when the named test fails.
#
#   PGHOST=127.0.0.1 PGPORT=<own throwaway container> PGUSER=postgres PGPASSWORD=... artifacts/w3/w8-reds/run-mutant.sh <name> served [port]
#   artifacts/w3/w8-reds/run-mutant.sh <name> dotnet "<dotnet test --filter expression>"
#
# served: the CI app job (bin/ci-local.sh, ledger mode) in the export, then the failed tests' assertion text from results.json.
# Log: artifacts/w3/w8-reds/mutant-<name>.log. First line `git rev-parse HEAD` of this checkout, then the sha256 of the patch.
# REFUSES when src/, tests/ or db/ differ from HEAD. Run outside a restrictive sandbox (Docker socket, Postgres, Kestrel).
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
REPO="$PWD"
name="${1:?usage: run-mutant.sh <name> served|dotnet [port|filter]}"
kind="${2:?served or dotnet}"
arg="${3:-}"
patch="artifacts/w3/w8-reds/mutants/$name.patch"
[ -f "$patch" ] || { echo "no such mutant: $patch" >&2; exit 64; }
if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first)." >&2; exit 3
fi
out="$REPO/artifacts/w3/w8-reds/mutant-$name.log"
X="$(mktemp -d "${TMPDIR:-/tmp}/w3-mutant.XXXXXX")"
git archive HEAD | tar -x -C "$X"
(cd "$X" && patch -p1 -s < "$REPO/$patch") || { { git rev-parse HEAD; echo "mutant $name: PATCH FAILED, nothing was tested"; } > "$out"; exit 7; }
ln -s "$REPO/tests/node_modules" "$X/tests/node_modules"
scrub() { sed -E "s#$X#<mutant>#g; s#$REPO#<repo>#g"; }
{
  git rev-parse HEAD
  echo "mutant $name ($kind); sha256 $(shasum -a 256 "$patch" | cut -d' ' -f1)  $patch"
  echo "the patch:"; sed 's/^/    /' "$patch"
  echo
} > "$out"
rc=0
if [ "$kind" = served ]; then
  ( cd "$X" && bin/ci-local.sh --port "${arg:-7471}" --log "$X/ci.log" >/dev/null 2>&1 ); rc=$?
  { sed 1d "$X/ci.log"; echo; echo "### failed tests, assertion text (tests/test-results/results.json)"
    node -e '
      const fs = require("fs"); const f = process.argv[1];
      if (!fs.existsSync(f)) { console.log("no results.json: the specs did not run"); process.exit(0); }
      const strip = s => String(s || "").replace(/\x1b\[[0-9;]*m/g, "");
      const out = [];
      const walk = (suite, path) => {
        for (const s of suite.suites || []) walk(s, path.concat(s.title));
        for (const spec of suite.specs || []) for (const t of spec.tests || []) for (const r of t.results || [])
          if (r.status === "failed" || r.status === "timedOut")
            out.push(`--- ${path.concat(spec.title).filter(Boolean).join(" › ")} (retry ${r.retry}, ${r.status})\n` +
                     strip((r.error && (r.error.message || r.error.value)) || "").split("\n").slice(0, 14).join("\n"));
      };
      walk(JSON.parse(fs.readFileSync(f, "utf8")), []);
      console.log(out.length ? out.join("\n") : "none");
    ' "$X/tests/test-results/results.json"; } | scrub >> "$out"
elif [ "$kind" = dotnet ]; then
  [ -n "$arg" ] || { echo "dotnet needs a filter" >&2; exit 64; }
  { echo "# command: dotnet test tests/Portico.Api.Tests --filter \"$arg\""
    ( cd "$X" && dotnet test tests/Portico.Api.Tests --filter "$arg" --logger "console;verbosity=normal" 2>&1 ) | grep -vE '^\s+Passed ' | scrub
    echo "exit=${PIPESTATUS[0]}"; } >> "$out"
  rc=$(sed -n 's/^exit=//p' "$out" | tail -1)
else
  echo "kind must be served or dotnet" >&2; exit 64
fi
echo "the mutant export is left at $X (under \$TMPDIR) for inspection" >&2
tail -20 "$out"
exit "${rc:-0}"
