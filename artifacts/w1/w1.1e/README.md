# W1.1e evidence: the per-client concurrency cap (PILOT-READINESS gap 18)

Branch `w1.1e`, on w1.1c ce6bcd2. Round 1 review: `docs/reviews/W1.1e-round1.md`.

## How every log here was made

Every log is written by a committed script. Its **first line is the full `git rev-parse HEAD`**, and the script **refuses to run unless
`src/`, `tests/` and `db/` are exactly what HEAD has** (no tracked change, no untracked file), so the stamp names the tree that was tested.
Nothing is typed by hand and no script reads a file outside the repository.

| Log | Made by | Commands (exact) |
| --- | --- | --- |
| `round1-red-focused.log` | `run-evidence.sh round1-red-focused "FullyQualifiedName~ConcurrencyCap"` | `dotnet build tests/Portico.Api.Tests -v q` then `dotnet test tests/Portico.Api.Tests --no-build --blame-hang-timeout 300s --filter "FullyQualifiedName~ConcurrencyCap"` |
| `round1-green-focused.log` | the same script, same filter | the same commands |
| `round1-full-forward.log` | `run-evidence.sh round1-full-forward` | the same, without `--filter`: the whole suite |
| `round1-full-reverse.log` | `run-evidence.sh round1-full-reverse "" reverse` | the same, with `PORTICO_TEST_ORDER=reverse` (the suite runs its classes in reverse order in the same process) |
| `mutants.log` | `run-mutants.sh` | one mutant at a time over HEAD (below) |
| `mutants-lock-removed-x5.log` | `MUTANT_RUNS=5 MUTANT_LOG=... run-mutants.sh lock-removed` | the race-dependent mutant, five times, killed every time |

**Red then green.** The red log is at the commit that holds the round 1 tests and compile-only stubs of the new surfaces (`LimitFor`,
`TcpListenerGuard`, `DefaultForwardLimit`); the green logs are at the commit that holds the implementation. Three test files were corrected
at green (listed in that commit's message: the defaults test, the pipeline test, the Unix-socket test) and one test (`Hammered_by_dedicated_threads_...`) was added after it: that test has no red log of
its own, its red is the `lock-removed` mutant, killed five times out of five.
`git diff <green commit> HEAD -- src tests db` shows only the hammering test; every commit after the last test commit changes `artifacts/` only.

## Run it OUTSIDE a restrictive sandbox, and why

These suites need two things a macOS Seatbelt sandbox takes away:

* **Docker socket.** `PorticoFixture` starts PostgreSQL with Testcontainers; under the sandbox the socket answers `Permission denied` and the
  database-backed classes fail with `DockerUnavailableException`.
* **Real Kestrel on loopback.** The cap tests start a real Kestrel (`ListenAnyIP`) and talk to it over 127.0.0.1 and ::1. Under the sandbox
  the host starts but the tests stall until the hang timeout; the same test passes in about 300 ms outside it. The cause was not chased: the
  behaviour is reproducible and it is the sandbox, not the code.

No log here was produced under a sandbox. Run the scripts directly from a normal shell with Docker running.

## The mutants

`mutants/mutants.tsv` lists 15 mutants. Each is a `.patch` against the final source (`git apply`), with the sha256 of the patch and the name
of the test that must fail; `run-mutants.sh` checks the sha256 first (a patch edited after review is refused), applies the patch, builds, runs the
cap tests, requires the NAMED test among the failures (a different failure does not count), reverts the patch and finally checks the tree equals
HEAD again. Exit status 0 only when every mutant was killed by its named test.

The `cap-behind-the-body-guard` mutant (the cap moved after the body guard in `Program.cs`) is run by the same script. **The order test
`The_cap_runs_after_the_exception_handler_...` is proven by that mutant and by nothing else**: it reads `Program.cs` as text. The real-pipeline
test `A_refused_oversized_POST_never_meets_the_body_guard_and_opens_no_database_connection` kills the same mutant by behaviour.

## What the cap does not do (read before relying on it)

* **A handler that ignores `RequestAborted` keeps its slot.** The cap bounds requests IN FLIGHT. A client that disconnects frees its slot only
  when its handler returns; a handler that never looks at the abort token holds the slot until it finishes on its own. The slow test endpoints
  honour the token, like any real endpoint should.
* **A NAT'd office shares one budget.** The key is the client's address (IPv4) or /64 (IPv6). Everyone behind one NAT address, one carrier-grade
  NAT or one proxy that is not in `Http:TrustedProxies` is ONE client. The default is deliberately small (a quarter of the app pool: 10 of 40);
  a deployment with such users raises `Http:Concurrency:PerClient`, and the pool, together.
* **Memory, single instance (gap 9a).** The counts are in process memory: with N instances the real cap is N times the configured one. The
  table holds only clients that currently have a request in flight (an entry is removed when its count returns to zero), so memory is bounded
  by the number of concurrent clients, not by the number of clients ever seen.
* **HTTP/2 over TLS and HTTP/3 are not tested.** The h2c test (cleartext HTTP/2, prior knowledge, one connection, N+1 streams) proves the
  N+1st stream is refused and the connection and the other streams survive; ALPN and QUIC were not exercised.
* **The 1 s bound in the Kestrel test is a smoke bound.** The primary assertions are the status, `Retry-After: 1`, `Connection: close` and the
  `retry_later` body, after one untimed refusal has warmed the path.
* **The pg_stat_activity check is relative.** It asserts that refused requests add no backend (`after <= before`), not an absolute number.

## Configuration (all validated at start; a malformed value refuses to start)

| Setting | Default | Meaning |
| --- | --- | --- |
| `Http:Concurrency:PerClient` | a quarter of the app pool (10) | budget of every capped prefix without its own limit |
| `Http:Concurrency:Limits:<prefix>` | `/register`: twice `PerClient` (20) when the prefixes are not configured | limit for one prefix; the longest matching prefix decides |
| `Http:Concurrency:Prefixes` | `/api`, `/register` | capped prefixes, whole path segments, case-insensitive; `/` and a missing leading slash are refused |
| `Http:TrustedProxies` | none | proxies (address or CIDR) whose `X-Forwarded-For` is believed; `*`, empty, IPv4 shorter than /8 and IPv6 shorter than /32 (including via the IPv4-mapped space) are refused |
| `Http:ForwardedHeaders:ForwardLimit` | 1 (1 to 10) | trusted hops: set to the number of trusted proxies in the chain, or an inner proxy is taken for the client |

The in-flight count of a client is shared across all prefixes; each prefix admits a request only while the count is below its own limit, so the
most one client can hold is the largest limit (20 of the 40-connection pool with the defaults).

A listener that is not TCP (a Unix socket or pipe, however it is asked for: `urls`, `Kestrel:Endpoints:*:Url` or `ListenUnixSocket` in code) refuses to
start: no peer address, one key for every client. Round 1 did this with a startup guard that could not see code-configured endpoints; round 2 replaced it
with a `ConfigureEndpointDefaults` check that runs at bind time for every endpoint (see below).

## Merge-time check

`ConcurrencyCapPipelineTests.Every_route_the_host_serves_is_inside_a_capped_prefix_or_on_the_reviewed_list` enumerates the route table of the
real host and fails on any route outside the capped prefixes that is not on its (empty) reviewed list. When W2's `/register/*` routes arrive it
checks them too; a route outside `/api` and `/register` must either be capped or listed there with a reason.

---

# Round 2 (docs/reviews/integration-plan.md step 3, and QA's three)

Everything above still holds except where this section says otherwise. Same pattern: red first, every log made by a committed script whose first
line is the full HEAD, and a script that refuses a dirty `src/`, `tests/` or `db/`.

| Log | Made by |
| --- | --- |
| `round2-red-focused.log` (HEAD 399bae1: the round 2 tests over compile-only stubs) | `run-evidence.sh round2-red-focused "FullyQualifiedName~ConcurrencyCap"` |
| `round2-green-focused.log`, `round2-full-forward.log`, `round2-full-reverse.log` (HEAD 2de48cd) | `run-evidence.sh <name> [filter] [reverse]` |
| `round2-mutants.log` (29 mutants, each killed by its named test) | `MUTANT_LOG=artifacts/w1/w1.1e/round2-mutants.log run-mutants.sh` |
| `round2-mutants-lock-removed-x5.log` | `MUTANT_RUNS=5 MUTANT_LOG=... run-mutants.sh lock-removed` |

`run-evidence.sh` now has `set -uo pipefail`, runs the build FIRST and stops with exit 7 and a log that says "BUILD FAILED: nothing was tested" when it
does not build (QA 3: a failed build used to leave the previous binary to be tested). It exports `PORTICO_SKIP_LEDGER` and copies the skip ledger into the
END of the log: `# skips: none` means the tests that need `::1` really ran.

## What round 2 changed

* `/register` is a FIXED 4 per client and the upload POST (`/api/public/submissions`) a FIXED 2, whatever `PerClient` is. `Limits` may name any path under a
  capped prefix; the longest wins. `/api` stays a quarter of the pool (10).
* A GLOBAL in-flight ceiling on uploads (default 16, `Http:Concurrency:GlobalLimits:<path>`), shed with 503 `temporarily_unavailable` and Retry-After: the
  service is full, the client did nothing wrong. The per-client check comes first, and a shed request takes no per-client slot.
* A limit above the app pool (the connection string's `Maximum Pool Size`, else 40) refuses to start unless `Http:Concurrency:AllowAbovePool=true`. The test
  fixture sets it (its one peer must never be capped); a deployment that sets it is saying so on purpose.
* Configured `Prefixes` only ADD to `/api` and `/register`. A list that replaced them would un-cap the API by omission. (The route-table test from round 1
  stays: it is the other half, for a route outside both.) The path is canonicalised before matching, so `//api/x` is `/api/x`: proven on real Kestrel with
  absolute URIs (a relative `//api/x` is a network-path reference to a host named `api`, which is what the first draft of that test sent).
* The CIDR guard refuses every form of the four IPv6 transition ranges (2001::/32 Teredo, 2002::/16 6to4, 64:ff9b::/96 and 64:ff9b:1::/48 NAT64), including a
  single address or a wider range that overlaps them, and PUBLIC ranges broader than /16 (IPv4) or /48 (IPv6). Private, CGNAT, loopback, link-local and
  unique-local space may be as broad as that space. The IPv4-mapped spelling of an IPv4 range is judged as the IPv4 range it spells.
* `KestrelTcpOnly` (a `ConfigureEndpointDefaults` check) refuses any endpoint that is not an IP endpoint at BIND time. It replaced `TcpListenerGuard`, which
  was removed: both Unix-socket tests (configured, and in code) pass without it, so it was dead code.
* Production logs a WARNING at start when `Http:TrustedProxies` is empty (`TrustedProxiesAdvisory`). It is a log line, not a refusal: a deployment that is
  not behind a proxy is legitimate.
* The IPv6 precondition: `PORTICO_ALLOW_NO_IPV6=1` turns its failure into a ledgered skip (`Ipv6Precondition`, tested). Only the value `1` opts out.
  **CI image:** this repository does not describe the CI image, so I could not confirm it has `::1`; the integration step that owns CI must confirm that and
  either leave the opt-out unset (the tests then run and fail loudly if `::1` is missing) or set it and read the ledger line in the log.
* The "opens no database connection" check clears the pools first: `NpgsqlConnection.ClearAllPools()` does not touch data-source pools, so this host's and the
  shared host's app and sign-in data sources are cleared too (`NpgsqlDataSource.Clear()`), the same two lines `StaffAuthConcurrencyTests` already uses.

## Found by the evidence run itself

* The pipeline control request (`A_refused_oversized_POST_...`) saw 429 in 2 of 3 runs: the server gives the slot back just after the held response is
  written, so the client can be a moment ahead. It now asks again for up to a second, as the round 1 slot-release tests do. A first full run of the round 2
  evidence caught this, and a mutant (`register-default-follows-perclient`) that did not compile (a trailing comment swallowed the rest of its line) and one that
  survived because `TcpListenerGuard` was dead code; those logs were removed and everything was regenerated at the final head.

## Not done, said plainly

* The route-table test runs on THIS tree (no W2 routes); the plan runs it once on the merged tree, where any W2 route it flags is a decision.
* Upload-path default limits assume W2's `/api/public/submissions` is the upload POST. W2's upload route name is not in this tree (w2.4-scanner has
  `POST /api/public/submissions` and `/api/staff/documents/{id}/...`); if W2's upload prefix differs, `Limits` and `GlobalLimits` take its name, and the
  route-table test will say if one is uncapped.
* HTTP/2 over TLS and HTTP/3 remain untested (round 1 limit, unchanged).

---

# Round 2 closure (docs/reviews/W1.1e-round2.md, security)

Same pattern. Red: `round2c-red-focused.log` (HEAD f864d4a, 25 of 182). Green and full runs: `round2c-green-focused.log`, `round2c-full-forward.log`,
`round2c-full-reverse.log` and `round2c-mutants.log` (43 mutants), `round2c-mutants-lock-removed-x5.log`, all made by the committed scripts at the HEAD on their
first line. `round2c-mutants-recheck.log` re-runs the two mutants whose named killer was wrong in the first run (see the last section).

## The blocker: the wiring is pinned, and the guard cannot be lifted

* **`ConfigureEndpointDefaults` is gone.** On net10 it REPLACES the previous default instead of chaining to it, so a guard written as one is lifted by any
  later call, and a `ListenUnixSocket` made before it is never seen by it. The refusal is now `TcpOnlyListenerFactory`, an `IConnectionListenerFactory`
  registered in `Program.cs` (`AddTcpOnlyListeners`). Kestrel asks each registered factory whether it `CanBind` an endpoint, the latest registration first: this one
  says yes to everything that is not an IP endpoint and throws, and no to IP endpoints, which the socket transport then takes as before. Nothing the options do
  afterwards can remove a registration.
* **Proven both ways.** On real Kestrel: a Unix socket in code, a named pipe, `ListenHandle`, and a socket asked for BEFORE a later `ConfigureEndpointDefaults`
  are all refused (`A_later_ConfigureEndpointDefaults_does_not_lift_the_refusal_...`). Against the real `Program`: `fx.Factory.Services` must contain exactly one
  `TcpOnlyListenerFactory` and one `TrustedProxiesAdvisory`, so deleting either line in `Program.cs` fails a named test, and a text pin fails any
  source file that calls `ConfigureEndpointDefaults`. Mutants: `program-listener-registration-deleted`, `program-advisory-registration-deleted`,
  `second-endpoint-defaults-call`, each killed by its named test.
* **`ListenHandle` and systemd-activated sockets are refused** (a file-handle endpoint has no peer address either). There is a test row for `ListenHandle`
  and one for a named pipe. A deployment that wants socket activation puts a TCP-listening proxy in front and names it in `Http:TrustedProxies`.

## Same pass

* **Pool check.** A limit AT or above the pool is refused unless `AllowAbovePool`: a limit equal to the pool lets one client hold every connection. It covers
  `PerClient`, every `Limits` value and every `GlobalLimits` value (a million is refused; so is 40; 39 is allowed). The connection string's pool counts: with
  `Maximum Pool Size=100`, 99 is allowed and 100 is not.
* **`GlobalLimits`** is pool-checked and must sit under a capped prefix, like `Limits`.
* **The two weak tests**, with the exact scenarios asked for: upload limit 1 and global ceiling 1; client A fills the ceiling, client B is shed once, A finishes, and B
  must now be ADMITTED (mutant: the slot taken before the shed check). And both limits full by the same client must answer 429 (mutant: the global check first).
* **CIDR residue.** Everything in `0::/8` except `::1/128` is refused (`::/96`, `::8.8.8.8/128`, `::/128`, `::2`), SIIT (`::ffff:0:0:0/96`, `::ffff:0:8.8.8.8`) is
  named in the transition list and its refusal, and any entry with a `%` zone id is refused (`fe80::1%eth0` and the others). `::1` stays allowed, and a mutant checks it.
* **Path spellings on real Kestrel**, written on the wire by hand (HttpClient and `System.Uri` normalise on the client, so a client-built URL cannot test this):
  `/./api/fast`, `/api/./fast`, `/api/%2e%2e/api/fast`, `/%2e%2e/api/fast`, `/%2e/api/fast`, `//api/fast`, `/api%2Ffast`, `/api%5Cfast` and `/%61pi/fast`. Each must be
  429 (the cap recognised it) or 400/404 (no endpoint serves it, so there is nothing to cap); NEVER 200 while the client's budget is full.

## Recorded for the owner, NOT accepted

* **Upload starvation.** Eight addresses or /64s, each holding two slow uploads, fill the global ceiling of 16 for about 10 s per reconnect. It is bounded by the body
  deadline, the 240 B/s floor and the `finally` that gives slots back. Follow-ups: W2's upload handler honours `RequestAborted` and has a total deadline; consider a
  per-IP-per-minute upload rate later. This is an OPEN RISK for the owner to accept or reject; nothing here accepts it.
* An empty `Http:TrustedProxies` behind a balancer fails safe but turns the whole site into one client: a W6 deploy check that the list is non-empty in any proxied
  environment is the follow-up. There is still no catch-all route; re-check at the W2 merge.

## Found by the evidence run

* Two mutants named the wrong killer and survived the first full run: the second occurrence of the prefix check is the `GlobalLimits` one (the generator mutated the
  `Limits` one), and with the new `0::/8` rule the wide IPv4-mapped ranges are refused anyway, so the IPv4-mapped branch is what lets `::ffff:10.0.0.0/104` through
  (its killer is the accepted-ranges test). Both were corrected and re-run: `round2c-mutants-recheck.log`.
