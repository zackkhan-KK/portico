# Surface specs

One file per surface, `surface-<name>.md`, written by W9 before the owning
workstream builds it. `ux-designer` writes the structural half, `ui-designer` the
visual half, `design-lead` merges them and takes the result to the supervisor.

A spec is ready when it answers all six:

1. Its job in one sentence, and the flow (F1 to F6) it serves.
2. Information architecture, including the named entry point from the previous
   screen.
3. Every state: empty, loading, error, partial, over-length, duplicate
   submission, success.
4. The shared components it uses, by name, from `frontend-architect`'s inventory.
5. The exact words: labels, help text, errors, buttons.
6. Keyboard order, focus after submit, and what a screen reader announces.

`docs/DESIGN-DIRECTION.md` governs. §3 bounds what is shippable, §7 the shell,
§8 states.
