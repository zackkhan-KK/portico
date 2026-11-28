#!/bin/bash
# The e2e mutants, each served through main's bin/serve-app.sh (taken from the commit MAIN_SCRIPTS_REF names, see artifacts/w2/w2.2/round3/scripts/run.sh; rebuilt with the mutant) and run
# against the real Kestrel, at the CURRENT HEAD (the tree must be clean). env: PGHOST PGPORT PGUSER PGPASSWORD. Logs go to artifacts/w2/w2.4/final/mutants/.
cd "$(dirname "$0")/../../../.." || exit 1
M=artifacts/w2/w2.4/scripts/mutate.py
O=artifacts/w2/w2.4/final/mutants
P=src/Portico.Api/Web/PublicIntakePipeline.cs

SPEC=request-limits.spec.ts python3 $M $P 'if (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > NonMultipartLimit) feature.MaxRequestBodySize = NonMultipartLimit;' '/* MUTANT: no server cap on every body */' $O/e2e-every-body-cap-removed.txt "the 256 KB server cap on every request is removed (chunked non-multipart and /api bodies are unlimited)" e2e "chunked|JSON|urlencoded"
SPEC=request-limits.spec.ts python3 $M $P 'context.Request.Body = new LimitWatchingStream(context.Request.Body, context, deadline);' '{ /* MUTANT: no wrapper */ }' $O/e2e-pipeline-wrapper-removed.txt "the LimitWatchingStream wrapper is removed (antiforgery turns a 413/408 into a bare 400; no body deadline)" e2e "57 MB|dripped|NO declared"
SPEC=public-attachments.spec.ts python3 $M src/Portico.Api/Web/Assets/portico.css '.field--error input[type="file"]:focus-visible { outline: 3px solid var(--color-accent); outline-offset: 3px; }' '/* MUTANT: no heavier ring on an errored file input */' $O/e2e-focus-ring-removed.txt "the heavier focus ring on an errored file input is removed" e2e "heavier ring"
# ---- W2.10 (gap 27): the pre-check in a real browser (public-precheck.spec.ts). The drain itself cannot be killed by ONE e2e pass (the race shows in a fraction of runs), so its proof is
# the loaded loop: green/w210-413-no-expect-60x-six-burners.txt (120 of 120) against red/w210-413-no-expect-red.txt (37 of 80 at the head before the drain), and BodyDrainTests' mutants.
J=src/Portico.Api/Web/Assets/portico.js
PC=public-precheck.spec.ts
SPEC=$PC python3 $M $J '      event.preventDefault();
      showSummary(report, true);
      return;' '      showSummary(report, true);
      return;' $O/e2e-w210-blocked-submit-still-posts.txt "W2.10: a submit with a problem is not stopped (the files are posted anyway)" e2e "Submit"
SPEC=$PC python3 $M $J 'var up = limit !== undefined && bytes > limit;' 'var up = false;' $O/e2e-w210-size-rounds-to-nearest.txt "W2.10: the script rounds a size over its limit to the nearest (10.04 MB reads 10 MB)" e2e "10.04 MB|check 1\)|same words"
SPEC=$PC python3 $M $J 'if (focus) fresh.focus();' '{ }' $O/e2e-w210-summary-does-not-take-focus.txt "W2.10: a blocked submit does not move focus to the summary" e2e "Submit with a too-large file"
SPEC=$PC python3 $M $J "document.title = 'Error: ' + baseTitle;" '{ }' $O/e2e-w210-title-not-prefixed.txt "W2.10: a blocked submit leaves the page title without Error:" e2e "Submit with a too-large file"
SPEC=$PC python3 $M $J 'var over = cap > 0 && sum > room;' 'var over = cap > 0 && sum > cap;' $O/e2e-w210-headroom-ignored.txt "W2.10: the total check ignores the headroom (a pass could still be a server 413)" e2e "headroom"
SPEC=$PC python3 $M $J "if (over && st.files.length > 0) { st.total = true; st.problems.push({ kind: 'total', sentence: totalSentence }); }" '{ }' $O/e2e-w210-total-not-checked.txt "W2.10: the total across files is never checked" e2e "add up|two file fields"
SPEC=$PC python3 $M $J "describe(input, box.id, true);" '{ }' $O/e2e-w210-input-not-described-by-the-error.txt "W2.10: the input's aria-describedby does not point at the error container" e2e "check 1\)"
SPEC=$PC python3 $M $J "if (it.bad) {
        item.className = 'file-bad';" "if (false) {
        item.className = 'file-bad';" $O/e2e-w210-bad-files-not-marked.txt "W2.10: the list does not mark the bad files" e2e "every bad file|check 1\)"
