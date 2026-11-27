# W1.2: a prefetch is refused on reads

`SameOriginWrites.CheckOrigin` (src/Portico.Api/Infrastructure/Http/SameOriginWrites.cs) refuses a READ (GET, HEAD, OPTIONS) whose `Sec-Purpose`, `Purpose` or `X-Moz`
header carries the token `prefetch` (values split on `;` and `,`, trimmed, matched whole, ignoring case) with the existing 403 `cross_site_request`. It runs before the
per-staff ceiling counts the request and before anything is read, opened or audited. Writes are never refused for this.

## Evidence (logs in this directory; the first line of each is the full `git rev-parse HEAD`)

| Log | Result | Stamped |
|---|---|---|
| red-focused-2.log | 5 of 65 fail (Purpose and X-Moz rows, the whole-token row) | 84c19e5 |
| green-focused-2.log | 65 of 65 pass (StaffRateLimitTests, StaffDocumentDownloadTests, StaffLogoutTests) | 1a417ab |
| mutants.log | 10 of 10 mutants killed, each by its named test | 1a417ab |
| full-forward-2.log | 599 of 599 pass, class order recorded | 1a417ab |
| full-reverse-2.log | 599 of 599 pass, class order recorded (mirror image of the forward order) | 1a417ab |

`red-focused.log`, `green-focused.log`, `full-forward.log` and `full-reverse.log` are the first pass (586 of 586, four mutants) and stay valid for that tree.

## Regenerate

Run OUTSIDE a restrictive sandbox: the suite needs the Docker socket (Testcontainers) and real Kestrel on loopback. Both scripts refuse to run unless src/, tests/ and db/ equal HEAD.

- `artifacts/w1/w1.2/run-evidence.sh <log name> [filter] [forward|reverse]` writes `<log name>.log`; the last line records the class order used (`PORTICO_TEST_CLASS_ORDER_LOG`).
- `artifacts/w1/w1.2/run-mutants.sh [mutant name ...]` applies each sha256-checked patch from `mutants/mutants.tsv`, requires the NAMED test to fail, and restores the tree.
- `python3 -I artifacts/w1/w1.2/mutants/make-patches.py` regenerates the patches and the table from the current source (clean tree).
