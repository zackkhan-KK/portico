# W6 flows-contract round 1 (4671c30): sme-qa REJECT

The renumber and merge lose nothing. Fix 1, 2, 3 and 5 before merge, and 4, 6, 7 and 8 in the same pass.

1. **F1 .exe test proves too little.**
   - Assert the error-summary LINK (`#error-summary` role link, name matching `tool.exe … not a type we accept`), not text that the hint also matches.
   - Capture the POST and expect 400.
   - `queryRows` for the run's unique `legal_name` gives 0 submissions, 0 businesses and 0 documents.
2. **Renamed exe.** Add `lease.pdf`, MIME `application/pdf`, body beginning `MZ\x90\x00`. Expect the same refusal (`#field-documents` aria-invalid, 0 rows). This is the only end-to-end proof of the magic-byte sniff.
3. **F6 live regions.**
   - Two files chosen: the polite region contains "2 files chosen."
   - An empty or oversized file gives the "Fix the problems" status.
   - The summary is `getByRole('group', { name: 'There is a problem' })`.
   - There is no `[role=alert]` on a failed submit.
4. **F6 keyboard.**
   - Collect `document.activeElement.id` over Tab and assert every `field-<key>` in schema order.
   - Include checkboxes in the aria-required and summary-link loops. Summary link count = error count.
5. **Stale upload endpoint.**
   - Rewrite the `tests/authz/matrix.ts` row to `POST /register/{key}`, anonymous, multipart, with the expectation stated and reasoned.
   - Remove the stale OPEN-ISSUES item 3 and flows.ts:14.
   - `api/openapi.yaml`: W6 removes `POST /api/public/uploads` here, by supervisor ruling. The contract is multipart on the form, unverified against the proposal (ruling 7). Re-run the authz matrix and state the new row count.
6. **F1 exactly one POST.**
   - Use `page.on('request')` before the click.
   - Exactly 1 POST to `/register/` and 0 requests to `/api/public/uploads`.
   - `name="f.documents"` appears twice in the body.
7. **F2 requires per describe block**, so self-service tests don't skip for a missing mail sink.
8. **`bin/status.sh` F4.** Check both seeded form keys, or label F4 and F6 honestly as sharing F1's endpoint.

Verification:
- These specs are proven only against a served app.
- Run F1 and F6 strict over HTTPS against W2.2 (`w2.2-attachments`, d6d916b) on your own container, as W2 did.
- Commit the Playwright JSON.
- Do this before or alongside the CI-gate slice; it is not optional.
