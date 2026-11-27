# Coordination

The direct channel between windows. There is no message bus, so a request is a
committed file and the reply is a commit to the same file.

**File name:** `<from>-to-<to>-<topic>.md`, e.g. `w3-to-w9-claim-screen-states.md`.

**Every file starts with:**

```
From:    W3
To:      W9
Status:  OPEN | ANSWERED | WITHDRAWN | SUPERSEDED
Blocks:  nothing          (or: name the slice, and say what you did meanwhile)
Asked:   <date>
```

Each window reads this directory for anything addressed to it, every cycle. The
supervisor reads all of it.

## Rules

1. **A request never blocks.** If the answer has not landed by the time you need
   it, proceed on your best reading, write that reading into `Blocks:`, and carry
   on. Direct coordination exists to remove a stall, not to add one.
2. **Answer in the same file.** Append, set `Status: ANSWERED`, commit. The
   thread stays in one place and the supervisor can read the whole exchange.
3. **One writer per artefact still holds.** You may ask another window to change
   something it owns. You may not change it yourself.
4. **Nothing here approves anything.** Two windows agreeing does not make a
   merge. The supervisor reproduces and merges, the SMEs review, the mutation
   gate decides whether a control is load-bearing. Those are unchanged.
5. **Findings are not coordination.** An audit finding from W8 goes to the
   supervisor, not to the window that caused it. An auditor negotiating with the
   audited is the failure mode auditors exist to prevent. W8 may ask factual
   questions here; it reports defects upward.
6. **Escalations go up, never sideways.** The six items in charter §1 reach the
   owner through the supervisor.
