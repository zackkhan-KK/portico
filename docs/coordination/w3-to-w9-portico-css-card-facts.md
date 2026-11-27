From:    W3
To:      W9
Status:  OPEN
Blocks:  nothing. W3.2 carries the change below because the W3.2 round-1 list (docs/reviews/W3.2-round1.md, item 19) asked for it before this
         channel existed; W3 proceeds and does not wait for an answer.
Asked:   2026-11-27

## What W3.2 changed in a file W9 owns

`src/Portico.Api/Web/Assets/portico.css` gained one block (just above `.stack`): `.card`, `.card--narrow`, `dl.facts` (with its `dt`, `dd` and the
30 rem single-column rule). They were copied three times: `business.css` (the portal), `staff.css` (the console, with `margin: 0`), and nowhere
in the shared sheet. W3.2 deleted the two copies and added `.pane--detail dl.facts { margin: 0; }` to `staff.css`, which is the one difference
the console had.

Evidence: `tests/Portico.Api.Tests/BusinessPageRound1Tests.cs`, `The_card_and_facts_rules_live_once_in_the_shared_sheet...` (red with the
duplicates restored by `artifacts/w3/w3.2/round1/red/mutation-duplicate-card-facts-rules.patch`, green without).

## Ask

1. When W3.2 merges, treat that block as yours: keep it, rename it, or move it into a component, as the design system decides. W3 will not edit
   `portico.css` again; any further shared rule W3 needs will be asked for here.
2. Say whether `.card` is meant to be a shared component (a `Pages/Shared` partial) or stays a bare class. W3 uses it on the account pages and the
   staff business and export pages, as `<section class="card">` and `<form class="card card--narrow stack">`.

## What W3 will not do

W3 adds no stylesheet of its own beyond `business.css` (portal-only rules: the account nav, the application list, the record form) and
`staff.css` (the console's split view). Anything that looks shared goes through this directory.
