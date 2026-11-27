# Agents

Drop this `.claude/` folder at the root of the repo. Every window and every
worktree picks it up.

## Supervisor

`supervisor` runs a multi-workstream phase. It owns main, the gates, dispatch
and rejection. It does not write production code.

Start a supervisor session in the main checkout, not a worktree:

```
Act as the supervisor agent. Read .claude/agents/supervisor.md and
docs/BUILD-CONTRACT.md. Six workstreams are running in worktrees. Establish
the current state, compute the real review ceiling, and run the program to
the next gate.
```

## SME reviewers

Six read-only specialists the supervisor dispatches in parallel on a diff.
They report, they never edit.

| Agent | Runs on |
| --- | --- |
| `sme-security` | auth, sessions, uploads, RLS, secrets, any public write path |
| `sme-accessibility` | every surface a human sees |
| `sme-database` | migrations, queries, indexes, policies |
| `sme-api` | endpoints and contracts |
| `sme-frontend` | UI structure, state, forms, lists |
| `sme-qa` | everything |

Dispatch several at once on the same diff; they are cheap and independent. The
supervisor arbitrates when they disagree.

## Audit stream (W8)

Independent of the slice-review loop. It hunts the systemic defects that a
slice-level review structurally cannot see, and it reports to the supervisor
only. It never dispatches work and never approaches a workstream directly.

| Agent | Looks at |
| --- | --- |
| `audit-lead` | Owns the stream. Cross-flow defects, and whether `docs/STATUS.md` is true |
| `sdet` | Writes the failing test that proves a finding, with its red log |
| `inspector-code` | Duplicated rules drifting apart, dead paths, boundary violations, error taxonomy |
| `inspector-ux` | Every surface against `docs/DESIGN-DIRECTION.md`, and whether a person can finish each flow |

`sdet` is the only agent in this folder that may write, and only under `tests/`
and `db/tests/`. The rest are read-only like the SMEs.

It exists because two defects got past every slice review here: a CI job that
reported success while skipping all 185 of its specs, and a mutation gate that
had never mutated a grant or an EXECUTE privilege.

## The point

These are deliberately hard to satisfy, and deliberately read-only. A reviewer
that can edit starts negotiating with itself. One that can only report either
finds something real or says the diff is clean.

The five things none of them will pass on trust: tenant isolation,
authorization enforcement, server-side validation, audit completeness,
accessibility.
