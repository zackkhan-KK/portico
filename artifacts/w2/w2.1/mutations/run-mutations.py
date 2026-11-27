#!/usr/bin/env python3
"""Mutation check for the public-intake unit tests (W2.1).

For each mutation: apply it to a CLEAN source file, save the diff as a single-hunk patch against HEAD,
run the unit tests (PublicIntake*), record the .trx, and put the file back. A mutation that leaves the suite
green is an untested control. After all mutants, `git apply --check` runs on every saved patch against the
clean tree, so each patch is proven to apply to exactly this HEAD; its output goes to apply-check.txt.

Usage, from the repo root, with the validator and token files committed and unmodified:
    python3 artifacts/w2/w2.1/mutations/run-mutations.py
Writes <name>.patch, trx/<name>.trx, apply-check.txt and mutations-summary.txt next to this script.
Exit status 1 if any mutant survived or a patch does not apply.
"""
import pathlib
import subprocess
import sys

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[3]

VALIDATOR = "src/Portico.Api/Features/Public/FormValidator.cs"
TOKENS = "src/Portico.Api/Web/DesignTokens.cs"
# DB-backed mutants need Docker (Testcontainers). They run the named tests instead of the unit filter.
FORM_SERVICE = "src/Portico.Api/Features/Public/PublicFormService.cs"
WEB_SERVICES = "src/Portico.Api/Web/WebServices.cs"
DB_FILTER = "FullyQualifiedName~PublicRegistrationRound3Tests|FullyQualifiedName~PublicIntakeRound2QUnitTests"

MUTATIONS = {
    "m1-unknown-fields-stripped": (VALIDATOR,
        "errors.Add(new FieldError(null, UnknownFieldMessage(name)));\n                continue;", "continue;"),
    "m2-select-options-ignored": (VALIDATOR,
        "return f.Options.Contains(text, StringComparer.Ordinal)", "return true || f.Options.Contains(text, StringComparer.Ordinal)"),
    "m3-required-check-off": (VALIDATOR,
        "if (!f.Required) return (null, null);", "if (true) return (null, null);"),
    "m4-max-length-ignored": (VALIDATOR,
        "var maxLength = Math.Min(f.MaxLength ?? (f.Type", "var maxLength = Math.Min((int?)null ?? (f.Type"),
    "m5-contrast-gate-off": (TOKENS,
        "bool Reads(string hex, params string[] on) => on.All(s => Wcag.Contrast(hex, c[s]) >= Wcag.TextRatio);",
        "bool Reads(string hex, params string[] on) => true;"),
    # Review Q8: the unpaired-surrogate check off. The two cases that go red are
    # Item16_an_unpaired_surrogate_is_refused_outside_a_textarea(0xD800) and (0xDC00).
    "m6-unpaired-surrogate-check-off": (VALIDATOR,
        "!= System.Buffers.OperationStatus.Done)", "!= System.Buffers.OperationStatus.Done && false)"),
    # Round 3 item 1: the page path's form lookup drops the TENANT: a cache keyed by form key alone, so the first
    # tenant to load a key serves every other tenant that has the same key. Needs the DB-backed cross-tenant tests.
    "m7-form-lookup-ignores-tenant": (FORM_SERVICE,
        """    public async Task<FormLookup> GetActiveAsync(string key, CancellationToken ct)
    {
        if (key.Length is 0 or > MaxKeyLength) return FormLookup.Missing;

        var row = await db.QuerySingleOrDefaultAsync<FormRow>(
            "select id, key, version, title, schema::text as schema from get_active_form(@tenant, @key)",
            new { tenant = session.TenantId, key }, ct);""",
        """    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FormRow> LeakyCache = new();

    public async Task<FormLookup> GetActiveAsync(string key, CancellationToken ct)
    {
        if (key.Length is 0 or > MaxKeyLength) return FormLookup.Missing;

        var row = LeakyCache.TryGetValue(key, out var cached) ? cached : await db.QuerySingleOrDefaultAsync<FormRow>(
            "select id, key, version, title, schema::text as schema from get_active_form(@tenant, @key)",
            new { tenant = session.TenantId, key }, ct);
        if (row is not null) LeakyCache[key] = row;""", DB_FILTER),
    # Round 3 item 2: the form value limit back at the framework default of 1024.
    "m8-form-value-limit-1024": (WEB_SERVICES,
        "public const int FormValueCountLimit = 256;", "public const int FormValueCountLimit = 1024;", DB_FILTER),
}

FILTER = "FullyQualifiedName~PublicIntake"


def run(*cmd, check=False):
    return subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, check=check)


def main() -> int:
    dirty = run("git", "status", "--porcelain", "--", VALIDATOR, TOKENS, FORM_SERVICE, WEB_SERVICES).stdout.strip()
    if dirty:
        print("refusing to run: the files under test have uncommitted changes:\n" + dirty)
        return 2

    summary, survivors = [], 0
    for name, spec in MUTATIONS.items():
        path, old, new = spec[:3]
        test_filter = spec[3] if len(spec) > 3 else FILTER
        file = ROOT / path
        original = file.read_text(encoding="utf-8")
        if old not in original:
            summary.append(f"{name}: SKIPPED, the code it mutates is not there (update this script)")
            survivors += 1
            continue
        file.write_text(original.replace(old, new, 1), encoding="utf-8")
        try:
            patch = run("git", "diff", "--", path).stdout
            (HERE / f"{name}.patch").write_text(patch)
            hunks = sum(1 for line in patch.splitlines() if line.startswith("@@"))
            trx = f"{name}.trx"
            out = run("dotnet", "test", "tests/Portico.Api.Tests", "--filter", test_filter,
                      "--logger", f"trx;LogFileName={trx}", "--results-directory", str(HERE / "trx")).stdout
            line = next((l for l in out.splitlines() if l.startswith(("Passed!", "Failed!"))), "no summary")
            red = line.startswith("Failed!")
            survivors += 0 if red else 1
            summary.append(f"{name}: {'RED (caught)' if red else 'GREEN (SURVIVED)'}  hunks={hunks}  {line}")
        finally:
            file.write_text(original, encoding="utf-8")

    checks, bad = [], 0
    for name in MUTATIONS:
        patch = HERE / f"{name}.patch"
        if not patch.exists():
            checks.append(f"{name}: no patch")
            bad += 1
            continue
        r = run("git", "apply", "--check", str(patch))
        ok = r.returncode == 0
        bad += 0 if ok else 1
        checks.append(f"{name}: git apply --check {'OK' if ok else 'FAILED ' + r.stderr.strip()}")

    (HERE / "mutations-summary.txt").write_text("\n".join(summary) + "\n")
    (HERE / "apply-check.txt").write_text("\n".join(checks) + "\n")
    print("\n".join(summary + [""] + checks))
    return 1 if survivors or bad else 0


if __name__ == "__main__":
    sys.exit(main())
