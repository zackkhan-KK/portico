# Pending Docker: pre-merge fixes to W1.1a (second commit on 9684c6a)

Written and compiled (`dotnet build Portico.slnx`: 0 errors) while Docker was down. NOT RUN. Nothing here
is claimed green. To verify, with Docker up:

1. `./setup.sh` (or the suites by hand): `definer_008` must report 105 (101 + S4b x2 + S4c + the orphan-token claim case).
2. RED first for the new SQL checks, against 9684c6a's 008: S4b (no member-of / no CREATE on public), S4c (policy set), and the
   orphan-token claim_business case (before the `if not found` it consumes the token and returns a NULL business).
   S4c red: apply 008, then `drop policy definer_update_account_in_tenant on business; create policy definer_update_account_in_tenant on business for update to portico_definer using (true) with check (true);` (a permissive draft) and run the suite.
3. `dotnet test Portico.Api.Tests`: RED first on 9684c6a for
   - `Mfa_verify_for_a_locked_account_...` (was `unauthenticated` plus a cleared cookie; now `invalid_code`, no Set-Cookie),
   - `Mfa_verify_for_a_suspended_account_...` (new),
   - `Verify_that_times_out_..._no_audit_row` (new; the old test used `CookieHeader`, which cannot see a cleared cookie).
   Then green on this commit.
4. `db/tests/rollback_008_check.sh` and `db/tests/mutation_gate.sh` (gate v2) on the final tree.

Decision left open: the requested policy SWEEP (drop every policy whose only role is portico_definer, then recreate) was refused by the
permission layer. 008 instead stops with an error naming any definer policy that exists with a different command or kind.
