# Portico build status

Appended every cycle by the supervisor, under `docs/SUPERVISOR-CHARTER.md`. Newest entries at the bottom.
Every number below comes from machine output (`.trx`, Playwright `--reporter=json`, psql pass counts, or the
mutation gate) committed under `artifacts/`.

Flow numbering follows the charter's verbatim list in §2:
1. registration with an attachment
2. claim and update
3. staff review with MFA and audit
4. the second form type
5. full export
6. the public form under a screen reader

`tests/e2e/flows.ts` still uses the older numbering, and W6 reconciles it.

---

```
Cycle:          26 Nov, charter adopted (cycle 1)
Gate:           W1.1a — not yet submitted (round 3 under the mutation gate, A1-A7)
Merged:         1268144 mutation gate, da75c60 gate reproduction, 1c27323 debt note (NOTES §6) to main since last cycle
Open:           W1.1a round 3 (008 definer hardening, A1-A7) · W7 control coverage round 1 (12 mutants) ·
                W6 gate follow-up round 1 (coin-flip proof j, proofs g/i, interrupt proof, --require-full)
At risk:        (1) the proposal is not in the repo, so escalation 3 (proposal §5/§9/§14) cannot be checked.
                (2) tests/e2e/flows.ts F1-F6 differ from the charter's six flows. The content is the same,
                    so this is not a scope change; W6 reconciles it next.
Build:          main green (dotnet 52/52, harness 88 expected / 1 skipped / 0 unexpected, DB 70/70) — mutants
                17/50 killed, 22 survived, 11 inert, 0 infra
Demo flows:     0 of 6 passing end to end (no UI surface exists yet)
Blocked:        W2 and W4 on W1.1a merge (charter §3); W1.1b on W1.1a
Confidence:     medium that W1.1a lands by 28 Nov — round 3 is judged by the gate first, size of rework unknown
Dispatched:     W7 (control coverage, 12 mutants) last cycle; W1.1a round 3 with scope split from W7;
                W6 coin-flip red proof measured over 40 runs per mode
```
