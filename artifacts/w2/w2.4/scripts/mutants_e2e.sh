#!/bin/bash
# The e2e mutants, each served through main's bin/serve-app.sh (taken from the commit MAIN_SCRIPTS_REF names, see artifacts/w2/w2.2/round3/scripts/run.sh; rebuilt with the mutant) and run
# against the real Kestrel, at the CURRENT HEAD (the tree must be clean). env: PGHOST PGPORT PGUSER PGPASSWORD. Logs go to artifacts/w2/w2.4/final/mutants/.
cd "$(dirname "$0")/../../../.." || exit 1
M=artifacts/w2/w2.4/scripts/mutate.py
O=artifacts/w2/w2.4/final/mutants
P=src/Portico.Api/Web/PublicIntakePipeline.cs

SPEC=request-limits.spec.ts python3 $M $P 'if (feature.MaxRequestBodySize is null || feature.MaxRequestBodySize > NonMultipartLimit) feature.MaxRequestBodySize = NonMultipartLimit;' '/* MUTANT: no server cap on every body */' $O/e2e-every-body-cap-removed.txt "the 256 KB server cap on every request is removed (chunked non-multipart and /api bodies are unlimited)" e2e "chunked|JSON|urlencoded"
SPEC=request-limits.spec.ts python3 $M $P 'context.Request.Body = new LimitWatchingStream(context.Request.Body, context, DateTime.UtcNow + (bodyDeadline ?? TimeSpan.FromSeconds(DefaultBodyDeadlineSeconds)));' '{ /* MUTANT: no wrapper */ }' $O/e2e-pipeline-wrapper-removed.txt "the LimitWatchingStream wrapper is removed (antiforgery turns a 413/408 into a bare 400; no body deadline)" e2e "57 MB|dripped|NO declared"
SPEC=public-attachments.spec.ts python3 $M src/Portico.Api/Web/Assets/portico.css '.field--error input[type="file"]:focus-visible { outline: 3px solid var(--color-accent); outline-offset: 3px; }' '/* MUTANT: no heavier ring on an errored file input */' $O/e2e-focus-ring-removed.txt "the heavier focus ring on an errored file input is removed" e2e "heavier ring"
