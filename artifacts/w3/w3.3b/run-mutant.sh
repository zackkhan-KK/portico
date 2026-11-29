#!/usr/bin/env bash
# Applies ONE mutant (artifacts/w3/w3.3b/mutants/<name>.patch) to an export of HEAD and runs what must catch it there. This checkout is not touched.
#
#   artifacts/w3/w3.3b/run-mutant.sh <name> served <port> "<target test title>"    the served ledger run (artifacts/w3/w3.2/scripts/ledger-run.sh,
#                                                                                  its own docker --rm Postgres) on the mutated export
#   artifacts/w3/w3.3b/run-mutant.sh <name> dotnet "<dotnet test --filter expr>"  the dotnet suite (Testcontainers) on the mutated export
#
# Log: artifacts/w3/w3.3b/mutant-<name>.log. First line `git rev-parse HEAD` of this checkout; then the patch's sha256 and text; then the result.
# served: CAUGHT only when the target test fails and NOTHING else does; any other failure (an environment fault, e.g. a database timeout)
# makes the run NOT CLEAN, which is not evidence either way. dotnet: caught when the filtered run fails. REFUSES when src/, tests/ or db/ differ from HEAD. Run outside a restrictive sandbox.
set -uo pipefail
cd "$(git rev-parse --show-toplevel)"
REPO="$PWD"
name="${1:?usage: run-mutant.sh <name> served|dotnet <port|filter>}"; kind="${2:?served or dotnet}"; arg="${3:?port or filter}"
patch="artifacts/w3/w3.3b/mutants/$name.patch"
[ -f "$patch" ] || { echo "no such mutant: $patch" >&2; exit 64; }
if ! git diff --quiet HEAD -- src tests db || [ -n "$(git ls-files --others --exclude-standard -- src tests db)" ]; then
  echo "REFUSING: src/, tests/ or db/ differ from HEAD (commit first)." >&2; exit 3
fi
out="$REPO/artifacts/w3/w3.3b/mutant-$name.log"
X="$(mktemp -d "${TMPDIR:-/tmp}/w33b-mutant.XXXXXX")"
git archive HEAD | tar -x -C "$X/"
(cd "$X" && patch -p1 -s < "$REPO/$patch") || { { git rev-parse HEAD; echo "mutant $name: PATCH FAILED, nothing was tested"; } > "$out"; exit 7; }
scrub() { sed -E "s#$X#<mutant>#g; s#$REPO#<repo>#g; s#/(private/)?var/folders/[A-Za-z0-9_/.-]*#<tmp>#g"; }
{
  git rev-parse HEAD
  echo "mutant $name ($kind); sha256 $(shasum -a 256 "$patch" | cut -d' ' -f1)  $patch"
  echo "the patch:"; sed 's/^/    /' "$patch"; echo
} > "$out"
if [ "$kind" = served ]; then
  ln -s "$REPO/tests/node_modules" "$X/tests/node_modules"
  W="$(mktemp -d "${TMPDIR:-/tmp}/w33b-mutant-work.XXXXXX")"
  "$REPO/artifacts/w3/w3.2/scripts/ledger-run.sh" "$X" mutant-out "$arg" "$W" > /dev/null 2>&1
  { echo "### served ledger run on the mutated export (the export has no git, so its own logs carry no SHA: the first line above is the one)"
    grep -E "^\s+[0-9]+ (passed|failed|skipped|flaky|did not run)" "$X/mutant-out/run.log"
    echo; echo "### failed tests and their first lines"
    awk '/^  [0-9]+\) \[/ { n = 14 } n > 0 { print; n-- }' "$X/mutant-out/run.log"; } | scrub >> "$out"
  target="${4:?served needs the target test title}"
  others=$(grep -E "^  [0-9]+\) \[" "$X/mutant-out/run.log" | grep -vF "$target" | wc -l | tr -d ' ')
  if ! grep -E "^  [0-9]+\) \[" "$X/mutant-out/run.log" | grep -qF "$target"; then caught=1
  elif [ "$others" -gt 0 ]; then echo "RUN NOT CLEAN: $others other test(s) failed; this run is not evidence" >> "$out"; caught=2
  else caught=0; fi
elif [ "$kind" = dotnet ]; then
  { echo "# command: dotnet test tests/Portico.Api.Tests --filter \"$arg\""
    ( cd "$X" && dotnet test tests/Portico.Api.Tests --filter "$arg" --logger "console;verbosity=normal" 2>&1 ) | grep -vE '^\s+Passed ' | scrub
    echo "exit=${PIPESTATUS[0]}"; } >> "$out"
  ! grep -q '^exit=0$' "$out"; caught=$?
else
  echo "kind must be served or dotnet" >&2; exit 64
fi
case "$caught" in 0) echo "CAUGHT" >> "$out" ;; 1) echo "NOT CAUGHT" >> "$out" ;; *) echo "NOT EVIDENCE" >> "$out" ;; esac
echo "the mutant export is left at $X (under \$TMPDIR) for inspection" >&2
tail -12 "$out"
[ "$caught" -eq 0 ]
