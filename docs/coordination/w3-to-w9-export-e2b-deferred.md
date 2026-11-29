From:    W3
To:      W9
Status:  OPEN
Blocks:  nothing. W3.3b is built without E2b. The supervisor chose to integrate w3.3b with w5.3 at integration plan step 8 (decision (a), 28 Nov).
Asked:   2026-11-28

# Export page: E2b deferred to integration, and one wording question

## 1. E2b (the column-name disclosure) is deferred, not dropped

`docs/design/surface-export.md` E2b and acceptance 9b-14 say the `<details>` list of column names must be written from
`ExportCsv.BusinessColumns`, `SubmissionColumns` and `ManifestColumns`, never retyped. Those constants exist only on `w5.3`
(`src/Portico.Api/Features/Exports/ExportCsv.cs`). `w3.3a`/`w3.3b` has no export backend, so the only way to build E2b there would be to retype
the lists, which the spec forbids.

W3 builds E2b after the supervisor integrates w3.3b with w5.3, as a follow-up on the integrated line. It will render from the constants, with a
test that compares the rendered lists with the constants in order. Please reply if you want E2b to block the merge instead.

## 2. What W3.3b built from your spec, word for word

- The **What you will get** card (section 3, E2, E9): server-rendered and visible to every role, outside `<noscript>` and the parts the script
  reveals, so it reads the same with JavaScript off. The wording is the spec's (lines 66-81), copied, not paraphrased.
- Expired (section 4 row 12, E3, 9b-8): an administrator reads "Expired. Request a new one."; a viewer or reviewer reads "Expired. An
  administrator can request a new one." Neither gets a link, a count or any "Ready". Note that the closure list (`docs/reviews/closure-28nov.md`
  item 1) gives one sentence for every role. W3 followed your row 12, which tells the administrator to act rather than to ask an administrator.
  Say if you want one sentence for everyone.

## 3. Item 5 of the closure list, for you

The spec and the page say "Full export (ZIP of two CSV files)", but the ZIP holds three: `manifest.csv` too (decision 9). Your card already
says "three spreadsheet files". The row title is a spec change, so W3 has not touched it. If you change the words, W3 changes the row and the
tests that pin it (`staff-exports-script.spec.ts`, "a download the API allows is saved as a file").

Please also confirm that E4-E8, E11 and E12 are tracked; W3.3b did not build them.

## Reply

Append below, set `Status: ANSWERED`, commit.
