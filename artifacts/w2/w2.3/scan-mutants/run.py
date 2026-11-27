#!/usr/bin/env python3
"""Mutants on the fail-closed scanner client. Each must turn the suite red. Run from the repo root on a clean tree:
    python3 artifacts/w2/w2.3/scan-mutants/run.py
"""
import pathlib
import subprocess
import sys

HERE = pathlib.Path(__file__).resolve().parent
ROOT = HERE.parents[3]
FILE = "src/Portico.Api/Features/Scanning/ClamdClient.cs"
FILTER = "FullyQualifiedName~ClamdClientTests"
MUTANTS = {
    "s1-unexpected-reply-is-clean": (
        'return new ScanResult(ScanVerdict.Failed, "unexpected_reply: " + reply);',
        'return new ScanResult(ScanVerdict.Clean, "unexpected_reply: " + reply);'),
    "s2-unreachable-is-clean": (
        'return new ScanResult(ScanVerdict.Failed, $"unreachable: {e.GetType().Name}: {e.Message}");',
        'return new ScanResult(ScanVerdict.Clean, $"unreachable: {e.GetType().Name}: {e.Message}");'),
    "s3-timeout-is-clean": (
        'return new ScanResult(ScanVerdict.Failed, $"timeout: no answer from clamd within',
        'return new ScanResult(ScanVerdict.Clean, $"timeout: no answer from clamd within'),
    "s4-found-anywhere-not-infected": (
        'return new ScanResult(ScanVerdict.Infected, reply);          // never "clean" while the word is anywhere in it',
        'return new ScanResult(ScanVerdict.Clean, reply);'),
}


def run(*cmd):
    return subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)


def main() -> int:
    if run("git", "status", "--porcelain", "--", FILE).stdout.strip():
        print("refusing: the client has uncommitted changes")
        return 2
    path = ROOT / FILE
    original = path.read_text(encoding="utf-8")
    lines, bad = [], 0
    for name, (old, new) in MUTANTS.items():
        if old not in original:
            lines.append(f"{name}: SKIPPED (code not found)")
            bad += 1
            continue
        path.write_text(original.replace(old, new, 1), encoding="utf-8")
        try:
            (HERE / f"{name}.patch").write_text(run("git", "diff", "--", FILE).stdout)
            out = run("dotnet", "test", "tests/Portico.Api.Tests", "--filter", FILTER).stdout
            summary = next((l for l in out.splitlines() if l.startswith(("Passed!", "Failed!"))), "no summary")
            red = summary.startswith("Failed!")
            bad += 0 if red else 1
            lines.append(f"{name}: {'RED (caught)' if red else 'GREEN (SURVIVED)'}  {summary}")
        finally:
            path.write_text(original, encoding="utf-8")
    (HERE / "summary.txt").write_text("\n".join(lines) + "\n")
    print("\n".join(lines))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
