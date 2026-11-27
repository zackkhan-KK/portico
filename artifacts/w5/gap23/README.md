# W5.1 gap 23 evidence: euid 0, owner uid, audited role denials

Branch `w5.1`. Order from the coordinator: gap 23 at a clean commit before W1.1e.1.

Every log is made by a committed script (`run-evidence.sh`, `run-mutants.sh`, `run-linux-check.sh`), its first line is the full `git rev-parse HEAD`, and the first two
refuse a dirty `src/`, `tests/` or `db/`. Run them OUTSIDE a restrictive sandbox (Docker socket for Testcontainers; the Linux check starts containers).

| Log | What |
| --- | --- |
| `red-focused.log` (HEAD c2435a8, 13 of 49 red) | the gap 23 tests over compile-only stubs |
| `green-focused.log`, `full-forward.log`, `full-reverse.log` (HEAD 8f71a2c) | focused 55 of 55, dotnet 490 of 490 forward and reverse |
| `mutants.log` (HEAD cca108e) | 16 mutants as sha256-checked patches, each killed by its named test |
| `linux-check.log` | the owner and euid lookups on LINUX: 16 of 16 as uid 1000 and 16 of 16 as root |

## What it does

1. **euid 0.** `RunAsRootGuard` (registered first in `Program.cs`) refuses to start as root outside Development and Testing. The real `Program` is asked for the
   registration (`ProcessIdentityWiringTests`), so deleting the line fails a named test (mutant `root-guard-registration-deleted`).
2. **Owner uid.** `UnixOwner` reads a directory's owner with libc (`stat` on macOS, `statx` on Linux) and compares it with `geteuid()`. The export store and the
   mail outbox call it BEFORE any chmod: a foreign directory is refused by name and uid ("owned by uid 0, but this service runs as uid 1000"), and an owner that cannot be
   determined is refused, not assumed. Windows has no uid model and is skipped.
3. **Role-denied audit.** A signed-in viewer or reviewer on `POST /api/staff/exports` or the download is audited (`export.request_refused` / `export.download_refused`,
   reason `insufficient_role`, the staff member's own id, the job on the download) with the same once-per-(staff, job, reason)-per-minute throttle as the other
   refusals, then refused 403. A caller who is not staff has no actor to name and is 401, not audited. The same-origin refusal is not audited either (the check
   runs on the request alone).

## Things to know

* **The libc offsets are hand-written** (`st_uid` at offset 16 of the macOS 64-bit-inode `stat`, `stx_uid` at offset 20 of Linux `statx`). They are tested on this
  macOS machine and in a Linux container (arm64 image on this host); an `amd64` Linux and `musl` were not run. `statx`'s layout is the same on every architecture.
  Any other Unix reports "cannot be determined", which refuses to start rather than guess.
* **First mutant run found a runner defect:** its filter matched `ProcessIdentityTests` but not `ProcessIdentityWiringTests`, so the registration pin never ran and its
  mutant survived. The filter was widened and the full 16 re-run.
* **PILOT-READINESS gap 23** can now record items 1 and 2 as implemented. The container image still has to run as uid 10001 (W6); nothing here checks that
  it does, it only refuses root.
