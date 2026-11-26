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

## The point

These are deliberately hard to satisfy, and deliberately read-only. A reviewer
that can edit starts negotiating with itself. One that can only report either
finds something real or says the diff is clean.

The five things none of them will pass on trust: tenant isolation,
authorization enforcement, server-side validation, audit completeness,
accessibility.
