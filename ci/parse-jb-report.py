#!/usr/bin/env python3
"""Gate CI on JetBrains InspectCode (jb inspectcode) findings.

Reads the SARIF JSON report jb writes, prints a per-rule summary with each
finding's location, and exits non-zero when it holds any finding. The lint
gate's bar is zero.

Usage:
    python3 ci/parse-jb-report.py <report.json>
"""

import argparse
import collections
import json
import sys


def _extract_results(data: object) -> list | None:
    if not isinstance(data, dict):
        return None
    runs = data.get("runs")
    if not isinstance(runs, list) or not runs or not isinstance(runs[0], dict):
        return None
    results = runs[0].get("results")
    return results if isinstance(results, list) else None


def _format_location(result: object) -> str:
    if not isinstance(result, dict):
        return "(no location)"
    locations = result.get("locations")
    if not isinstance(locations, list):
        return "(no location)"
    for entry in locations:
        if not isinstance(entry, dict):
            continue
        physical = entry.get("physicalLocation")
        if not isinstance(physical, dict):
            continue
        artifact = physical.get("artifactLocation")
        uri = artifact.get("uri") if isinstance(artifact, dict) else None
        if not uri:
            continue
        region = physical.get("region")
        line = region.get("startLine", "?") if isinstance(region, dict) else "?"
        return f"{uri}:{line}"
    return "(no location)"


def _rule_id(result: object) -> str:
    if isinstance(result, dict):
        rule = result.get("ruleId")
        if isinstance(rule, str) and rule:
            return rule
    return "(unknown rule)"


def main() -> int:
    parser = argparse.ArgumentParser(description="Gate CI on jb inspectcode findings.")
    parser.add_argument("report", help="Path to the jb inspectcode SARIF report.")
    arguments = parser.parse_args()

    try:
        with open(arguments.report, encoding="utf-8") as report_file:
            data = json.load(report_file)
    except (OSError, json.JSONDecodeError) as error:
        print(f"::error::Could not read jb report '{arguments.report}': {error}")
        return 2

    results = _extract_results(data)
    if results is None:
        print(f"::error::Invalid InspectCode SARIF report '{arguments.report}'.")
        return 2

    by_rule = collections.Counter(_rule_id(result) for result in results)

    print(f"jb inspectcode: {len(results)} finding(s)")
    for rule, count in by_rule.most_common():
        print(f"  {count:>4}  {rule}")
        for result in results:
            if _rule_id(result) != rule:
                continue
            print(f"          {_format_location(result)}")

    if results:
        print(
            f"::error::jb inspectcode reported {len(results)} finding(s); the gate allows none."
        )
        return 1

    print("jb inspectcode gate passed (0 findings).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
