# totp-replay.2 (29 Nov, w4/totp-replay-on-010 26fbc12c; base w1.1e.2 e3a7b8e2; migration 015)

| Reviewer | Verdict |
| --- | --- |
| sme-security | **APPROVE** (2 low) |
| sme-database | **APPROVE**, narrow. The diff is correct; the integration conditions are below. |

## Proven
- **No session without a spent step.** The spend, the promotion and session_create commit as one transaction.
- **A timed-out lock (55P03) answers 401 and spends nothing.** The fresh transaction writes only the audit row.
- **No cross-tenant route.** The function calls assert_session_tenant and filters on (id, tenant).
- **Only one new grant:** `update (mfa_last_used_step)` to portico_definer. The function is pinned to portico_auth only.
- **Lock order:** the advisory lock, then the staff row. No inversion.
- **Rollback is exact.** Counts are 23 in setup.sh, CI and status.sh.

## totp-replay.2.1 (W4, before totp-replay.1, on the same branch)
1. **(security low) Make the switch on the step outcome exhaustive.** Use `case Spent: break; default: throw new UnreachableException();` (StaffAuthEndpoints.cs:282-289).
2. **(security low) The timing oracle on 55P03 (≥3 s versus fast).** Accept it and document it in NOTES.md, because it only confirms a code the attacker already holds.
3. **(database low) Fix the [S5] message** at definer_008_test.sql:239: "fifteen … one from 015".
4. **(database low) Run rollback_015_deficient_check.sh in setup.sh** too, or document that it runs in CI only, as 010's does.
5. **(nit) The header at 990_before_015.sql:1** must say w1.1e.2, not W1.1e.3.

## Integration conditions (the supervisor's; recorded in integration-plan.md)
- **T1 (database HIGH).** Every older rollback check (011, 012, 013 and 014) runs `015_down` first. Each `990_before_N` also leaves out the consume pin. Each freshness grep leaves out the pins of every later migration.
- **T2.** The pins are merged by hand:

  | Pin | With 014 | On top of w5.3's 46 |
  | --- | --- | --- |
  | [S1a] | 26 | 47 |
  | [S5] | 17 columns | |
  | [E3] | 16 | |

  The down chain in rollback_010_check is 015, 014, 013, 012, 990, 011, 010. After the hand-merge, every suite is re-run.
- **T3.** The guard on main (98bd305a, the direct table write) is replaced by the function version when w1.1e.2 integrates.
