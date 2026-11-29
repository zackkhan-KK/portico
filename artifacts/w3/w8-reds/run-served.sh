#!/usr/bin/env bash
# One served-suite evidence log for w3/w8-reds: the CI app job (bin/ci-local.sh, ledger mode), then every failed test's
# assertion text taken from Playwright's tests/test-results/results.json (ci-local.sh records only the ✘ lines).
#
#   PGHOST=127.0.0.1 PGPORT=<own throwaway container> PGUSER=postgres PGPASSWORD=... artifacts/w3/w8-reds/run-served.sh <log name> [port]
#
# The log is artifacts/w3/w8-reds/<log name>.log; its FIRST line is `git rev-parse HEAD` (written by ci-local.sh). REFUSES to run when
# src/, tests/ or db/ differ from HEAD, so the stamp names the tree that was served. Run outside a restrictive sandbox (Postgres, Kestrel).
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
name="${1:?usage: run-served.sh <log name> [port]}"
port="${2:-7461}"
if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first)." >&2; exit 3
fi
out="artifacts/w3/w8-reds/${name}.log"
rm -f tests/test-results/results.json
bin/ci-local.sh --port "$port" --log "$out"
rc=$?
{
  echo
  echo "### failed tests, assertion text (tests/test-results/results.json)"
  node -e '
    const fs = require("fs"); const f = "tests/test-results/results.json";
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
  ' | sed -E "s#$PWD#<repo>#g"
} >> "$out"
tail -25 "$out"
exit "$rc"
