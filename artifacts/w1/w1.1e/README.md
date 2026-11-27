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

# W1.1e.1 (the one blocker of the round 2 closure; small and nothing else)

`e1-red-focused.log` (HEAD 8fba581, 7 of 152 red), then `e1-green-focused.log`, `e1-full-forward.log`, `e1-full-reverse.log`, `e1-mutants.log` (34 mutants) and
`e1-mutants-lock-removed-x5.log`, made by the committed scripts at the HEAD on their first line.

The blocker: deleting `KestrelTcpOnly.Apply(o)` or the `TrustedProxiesAdvisory` registration from `Program.cs` left every test green, and on net10
`ConfigureEndpointDefaults` replaces the previous default instead of chaining to it, so a later call, or a `ListenUnixSocket` made before the guard, was not refused.

* The refusal is now `TcpOnlyListenerFactory`, an `IConnectionListenerFactory` registered in `Program.cs` (`AddTcpOnlyListeners`): Kestrel asks every registered
  factory whether it `CanBind` an endpoint (the latest registration first), and this one takes everything that is not an IP endpoint and refuses to bind it.
  Nothing the options do afterwards can remove a registration, so "wrap the previous default" is not needed: there is no default to replace. `KestrelTcpOnly` is gone.
* Pinned by the real host: `fx.Factory.Services` must contain the factory and the proxy advisory; a text pin fails any source file that calls
  `ConfigureEndpointDefaults`. A code-configured Unix socket, `ListenHandle` (which also covers systemd-activated sockets), a named pipe, and a socket asked for
  BEFORE a later `ConfigureEndpointDefaults` are all refused on real Kestrel.
* Mutants with named killers: both `Program.cs` registrations deleted, a second `ConfigureEndpointDefaults` added, and the factory letting a handle, a pipe, or
  anything through.

Everything else in the round 2 closure list (items 2 to 7) is NOT in this diff: it is parked, already built and verified, on the branch `w1.1e.2-prepared`
(HEAD 29a0917), to be dispatched as W1.1e.2 after W1.1e lands.

---

# W1.1e.2 (gap 24, the upload rate of gap 18, the F3 prefixes, the listener items)

Branch `w1.1e.2`, from the approved W1.1e.1 head (041f368f). Its evidence is in `artifacts/w1/w1.1e.2/` (its own committed scripts: `run-evidence.sh`,
`run-mutants.sh`, `mutants/make-patches.py` and `mutants/mutants.tsv`), every log with the full `git rev-parse HEAD` on its first line. Red first
(`red-focused.log`, 48 of 231 focused tests red at b250ecb), then green, `full-forward.log`, `full-reverse.log`, `mutants.log` and `old-mutants.log` (the 34 W1.1e mutants,
re-run over this head with their own runner; three of their patches no longer applied after this slice moved the lines they anchor on, so all 34 were regenerated by
their committed generator, `artifacts/w1/w1.1e/mutants/make-patches.py`). Green: 231 of 231 focused, 656 of 656 forward and reverse, 30 of 30 new mutants and 34 of 34
old ones each killed by their named test. `green-focused.log`, `full-forward.log`, `full-reverse.log` and `mutants.log` are stamped 0824aa0 and `old-mutants.log` 181aa48: the
`src/`, `tests/` and `db/` of the two heads are identical (only mutant patches differ). Run the focused set with `artifacts/w1/w1.1e.2/run-evidence.sh <name> focused`; the same sandbox rule as above applies.
The parked branch `w1.1e.2-prepared` is NOT merged here and not used.

## What it does

1. **Gap 24: `X-Forwarded-Proto`.** `UsePorticoForwardedHeaders` now reads `X-Forwarded-Proto` as well as `X-Forwarded-For`, from the same trusted proxies
   (`Http:TrustedProxies`) and the same right-most hop(s) (`Http:ForwardedHeaders:ForwardLimit`), so behind a TLS-terminating proxy `Request.Scheme` is `https`
   and `SameOriginWrites` (`Origin` must equal `{scheme}://{host}`) compares the Origin the browser really sent. An untrusted peer's header is ignored; with no
   header, or no trusted proxy, nothing changes; a list takes the right-most hop (`"http, https"` is https, `"https, http"` is http); with two trusted hops the
   proto and the client address come from the same hop; and only `http` or `https` is believed (the framework would take any scheme-shaped token, `ftp` or
   `javascript`, from a trusted proxy: that is now put back to the scheme the connection had; `HTTPS` and `Https` are accepted and become lower case). **The proxy must OVERWRITE
   `X-Forwarded-Proto` or APPEND to it** (the application reads the right-most value, so an appended value cannot be beaten by what the client put first; a trusted
   proxy that forwards the client's own header untouched passes it on, and the application believes it: a test pins that). Caddy sets it; **nginx does not** unless told:
   `proxy_set_header X-Forwarded-Proto $scheme;` (and `proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;` for the client address). The proxy also has to be named
   in `Http:TrustedProxies`. When the proto and the address come in unequal numbers (one value for two hops, a proto with no address, an address with no proto, the header on
   two separate lines) each is read on its own from the right, a hop at a time, as the framework does; every such case is pinned in `ForwardedProtoKestrelTests`.
   **`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`** (config key `ForwardedHeaders_Enabled`) installs the framework's forwarded-headers middleware FIRST with
   `KnownIPNetworks.Clear()` and `KnownProxies.Clear()` (dotnet/aspnetcore `src/DefaultBuilder/src/ForwardedHeadersOptionsSetup.cs` and `ForwardedHeadersStartupFilter.cs`), which
   believes the headers of EVERY peer and so bypasses `Http:TrustedProxies`; a test proves it on a real host, and the host now REFUSES TO START with it set to true outside
   Development and Testing (`FrameworkForwardedHeaders.Check`, called in `Program.cs` before the host is built). **`SameOriginWrites` itself is not on this branch** (it arrives with W4's staff API): the tests make its exact
   comparison on a probe endpoint and prove the SCHEME the application sees, on real Kestrel and in the real `Program`; W6's plain-HTTP-proxy proof is the end-to-end check.
2. **Gap 18 / decision 3: a per-minute upload rate.** `UploadRateLimitMiddleware`, in `Program.cs` right AFTER the cap: at most `Http:RateLimits:UploadsPerMinute`
   (default 6, 1 to 1000, a malformed value refuses to start) write requests to `/api/public/submissions` per client in any 60 seconds, a sliding window of the uploads
   that were admitted (a refused attempt does not extend the wait), the cap's own client key (IPv4 address, IPv6 /64, IPv4-mapped is IPv4), the cap's path canonicalisation.
   Over it: 429 `retry_later` in plain words ("... Nothing was saved. Wait a minute and try again."), `Retry-After` in seconds, `Connection: close` on HTTP/1.x, the body
   unread, no database connection and no row. **The table is bounded** (round 2): a sweep drops idle clients (newest upload a minute old) at most once per 10 seconds and
   only when more than 1024 are tracked, and it keeps every client whose window is not over; at most 10 000 clients are tracked by their own key, and past that a new client
   shares one of 64 hashed overflow windows (the design `AuthRateLimiter` uses), so the table cannot grow without limit. **What a flood costs:** memory for a bounded table, and,
   to honest clients who arrive while it lasts, possible 429s for up to a minute (64 shards of 6 uploads admit at most 384 uploads a minute from everyone past the ceiling). **The ceiling's memory scales with `UploadsPerMinute`:** each tracked client keeps at most
   `UploadsPerMinute` timestamps of 8 bytes, so the worst case is about 10 000 clients x limit x 8 bytes, which is under 1 MB at the default 6 and about 80 MB at the maximum 1000
   (plus the queues' own overhead): a deployment that raises the limit for a large office accepts that bound.
   **The key is the client the application sees:** the limiter runs after `UsePorticoForwardedHeaders`, so behind a proxy named in `Http:TrustedProxies` two forwarded clients
   have separate budgets and an untrusted peer's spoofed `X-Forwarded-For` does not rotate its key (both pinned in the real pipeline); behind a proxy that is NOT named there,
   everyone is the proxy and shares ONE 6-per-minute budget, which the Production warning at start now says. The default is what a person cannot reach by hand, so the F1 demo
   (one registration, perhaps retried) cannot hit it. Single instance, like the cap (gap 9a).
3. **F3: `/account` and `/staff` are capped** with the `/api` budget (a quarter of the pool, `Http:Concurrency:PerClient`); configured prefixes still only add.
4. **The listener items.** The real host's `IConnectionListenerFactory` list must END with `TcpOnlyListenerFactory`; the source pin is now a regex over the
   comment-stripped file that sees `ConfigureEndpointDefaults`, `UseSockets`, `UseNamedPipes` and `UseQuic` however they are spaced (the old per-line `Contains("...(")`
   missed `ConfigureEndpointDefaults (`), and its stripper is unit-tested; the `ListenHandle` test uses a descriptor number this process just opened and closed (known
   invalid), not 1234. **HTTP/3 is off:** Portico never sets a protocol list that includes it and `UseQuic` is forbidden by the pin; one test asks for a Unix socket with
   `Http1AndHttp2AndHttp3` and requires the host not to start and no socket file to be bound.

## Configuration added

| Setting | Default | Meaning |
| --- | --- | --- |
| `Http:RateLimits:UploadsPerMinute` | 6 | uploads a client may start per minute (1 to 1000) |

## Not done, said plainly

* The upload POST route is W2's; on this branch the rate limit is proved in the real pipeline against the path (the router answers 404 for what is admitted) and by unit tests.
* A deployment behind a proxy that does NOT send `X-Forwarded-Proto` keeps today's behaviour (every browser write refused); the proxy must send it (nginx needs the
  `proxy_set_header` line above).
* One test was corrected after its red commit (the cap-before-rate test names the upload POST's own per-client limit, which is a fixed 2 and not a share of `PerClient`).
* The HTTP/3-with-a-Unix-socket test accepts either our refusal or Kestrel's own (the exact failure differs by platform), and checks that no socket file was bound.

## W1.1e.3 (small, on top of round 2)

Pins only: every behaviour below already held, so there is no red run; each test is killed by a named mutant (`artifacts/w1/w1.1e.2/mutants/`).

* The REAL environment variables `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` and `ASPNETCORE_ENVIRONMENT=Production`, set for the process and read by `WebApplication.CreateBuilder` as `Program.cs`
  reads them, make `FrameworkForwardedHeaders.Check` refuse to start (the test runs alone, in a collection that disables parallelism, and restores the variables).
* A Unix socket with `Http1AndHttp2` must be refused by OUR listener factory with "not TCP" (nothing else can refuse it); the HTTP/3 case may be refused by Kestrel first.
* `KnownProxies.Clear()` and `KnownIPNetworks.Clear()` each have a named mutant: with the first removed the framework trusts the IPv6 loopback `::1` by default, with the second
  the IPv4 loopback networks, so a loopback peer would be believed without being named in `Http:TrustedProxies`. Two tests (an IPv4 and an IPv6 loopback peer that is not named)
  kill them; the IPv6 one needs `::1` like the cap's two-client tests (`PORTICO_ALLOW_NO_IPV6=1` skips it with a ledger line).
* The ceiling's memory scales with `UploadsPerMinute` (stated in the round 2 notes above: about 80 MB at 1000).
