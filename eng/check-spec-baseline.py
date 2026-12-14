#!/usr/bin/env python3
"""Compares EF Core specification test results with the baseline of tests expected to fail.

Most specification tests use LINQ that SOQL can't express, so they fail translation by design. The baseline lists
them; this script fails when a test outside the baseline fails (a regression), or when a baseline test passes (the
baseline must be updated so the improvement is kept).

Usage:
    python eng/check-spec-baseline.py <results.trx> [--framework net10.0|net11.0] [--update]

Each EF Core version has its own suite and baseline (SpecificationTestBaseline.<framework>.txt); --framework defaults
to net10.0. --update rewrites the baseline from the results.
"""

import sys
import xml.etree.ElementTree as ET
from pathlib import Path

TESTS = Path(__file__).resolve().parent.parent / "tests" / "Sussman.EntityFrameworkCore.Salesforce.Tests"
BASELINE = TESTS / "SpecificationTestBaseline.net10.0.txt"
HEADER = """\
# EF Core specification tests (Sussman.EntityFrameworkCore.Salesforce.Query.*) that are expected to fail, one per line.
# Most use LINQ that SOQL can't express and correctly fail translation.
# Checked in CI by eng/check-spec-baseline.py; regenerate with:
#   dotnet test tests/Sussman.EntityFrameworkCore.Salesforce.Tests -f <framework> --filter "FullyQualifiedName~Sussman.EntityFrameworkCore.Salesforce.Query." --logger "trx;LogFileName=spec.trx" --results-directory TestResults
#   python eng/check-spec-baseline.py TestResults/spec.trx --framework <framework> --update
"""


def read_results(trx_path):
    namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    root = ET.parse(trx_path).getroot()
    results = {}
    for result in root.iterfind(".//t:UnitTestResult", namespace):
        results[result.get("testName")] = result.get("outcome")
    return results


def read_baseline():
    if not BASELINE.exists():
        return set()
    return {
        line.strip()
        for line in BASELINE.read_text(encoding="utf-8").splitlines()
        if line.strip() and not line.startswith("#")
    }


def main(argv):
    global BASELINE
    if len(argv) < 2:
        print(__doc__)
        return 2

    if "--framework" in argv:
        index = argv.index("--framework") + 1
        if index >= len(argv) or argv[index].startswith("--"):
            print(__doc__)
            return 2
        BASELINE = TESTS / f"SpecificationTestBaseline.{argv[index]}.txt"

    results = read_results(argv[1])
    if not results:
        print(f"No test results found in {argv[1]}.")
        return 1

    failed = {name for name, outcome in results.items() if outcome == "Failed"}
    passed = {name for name, outcome in results.items() if outcome == "Passed"}

    if "--update" in argv:
        BASELINE.write_text(HEADER + "".join(f"{name}\n" for name in sorted(failed)), encoding="utf-8")
        print(f"Baseline updated: {len(failed)} expected failures, {len(passed)} passing.")
        return 0

    baseline = read_baseline()
    regressions = sorted(failed - baseline)
    fixed = sorted(passed & baseline)

    print(f"Specification tests: {len(passed)} passed, {len(failed)} failed ({len(failed & baseline)} expected).")

    if regressions:
        print(f"\n{len(regressions)} test(s) failed that are not in the baseline (regressions):")
        for name in regressions:
            print(f"  {name}")

    if fixed:
        print(f"\n{len(fixed)} baseline test(s) now pass. Remove them from {BASELINE.name} (or run with --update):")
        for name in fixed:
            print(f"  {name}")

    return 1 if regressions or fixed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
