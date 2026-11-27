#!/usr/bin/env python3
"""Mutation check for the public-intake unit tests (W2.1).

For each mutation: apply it to the source, run PublicIntakeUnitTests, record the .trx and the
patch, then put the file back. A mutation that leaves the suite green is an untested control.

Usage, from the repo root:  python3 artifacts/w2/w2.1/mutations/run-mutations.py
Writes <name>.patch and <name>.trx next to this script, and prints one line per mutation.
"""
import pathlib
import re
import subprocess
import sys

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[3]

VALIDATOR = "src/Portico.Api/Features/Public/FormValidator.cs"
TOKENS = "src/Portico.Api/Web/DesignTokens.cs"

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
}


def run(*cmd):
    return subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)


def main() -> int:
    survivors = 0
    for name, (path, old, new) in MUTATIONS.items():
        file = ROOT / path
        original = file.read_text(encoding="utf-8")
        if old not in original and not re.search(re.escape(old.split("\n")[0]), original):
            print(f"{name}: SKIPPED, the code it mutates is not there (update this script)")
            survivors += 1
            continue
        file.write_text(original.replace(old, new, 1), encoding="utf-8")
        try:
            (HERE / f"{name}.patch").write_text(run("git", "diff", "--", path).stdout)
            trx = f"{name}.trx"
            out = run("dotnet", "test", "tests/Portico.Api.Tests", "--filter", "FullyQualifiedName~PublicIntakeUnitTests",
                      "--logger", f"trx;LogFileName={trx}", "--results-directory", str(HERE / "trx")).stdout
            summary = next((l for l in out.splitlines() if l.startswith(("Passed!", "Failed!"))), "no summary")
            red = summary.startswith("Failed!")
            survivors += 0 if red else 1
            print(f"{name}: {'RED (caught)' if red else 'GREEN (SURVIVED)'}  {summary}")
        finally:
            file.write_text(original, encoding="utf-8")
    return 1 if survivors else 0


if __name__ == "__main__":
    sys.exit(main())
