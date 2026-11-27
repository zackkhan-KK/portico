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

A listener that is not TCP (a Unix socket or pipe, asked for in `urls` or in a `Kestrel:Endpoints:*:Url`) refuses to start: no peer address, one
key for every client. Endpoints configured in code (`ListenUnixSocket`) are NOT visible to the guard (Kestrel does not list them as addresses).

## Merge-time check

`ConcurrencyCapPipelineTests.Every_route_the_host_serves_is_inside_a_capped_prefix_or_on_the_reviewed_list` enumerates the route table of the
real host and fails on any route outside the capped prefixes that is not on its (empty) reviewed list. When W2's `/register/*` routes arrive it
checks them too; a route outside `/api` and `/register` must either be capped or listed there with a reason.
