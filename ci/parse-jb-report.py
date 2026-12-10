#!/usr/bin/env python3
"""Gate CI on JetBrains InspectCode (jb inspectcode) findings.

Reads the SARIF report jb writes (despite the .xml extension it is SARIF JSON),
prints a per-rule summary, and exits non-zero when it holds any finding. The lint
gate's bar is zero.

Usage:
    python3 ci/parse-jb-report.py <report.xml>
"""

import argparse
import collections
import json
import sys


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

    results = data["runs"][0]["results"]
    by_rule = collections.Counter(result["ruleId"] for result in results)

    print(f"jb inspectcode: {len(results)} finding(s)")
    for rule, count in by_rule.most_common():
        print(f"  {count:>4}  {rule}")
        for result in results:
            if result["ruleId"] != rule:
                continue
            location = result["locations"][0]["physicalLocation"]
            uri = location["artifactLocation"]["uri"]
            region = location.get("region")
            line = region.get("startLine", "?") if region else "?"
            print(f"          {uri}:{line}")

    if results:
        print(
            f"::error::jb inspectcode reported {len(results)} finding(s); the gate allows none."
        )
        return 1

    print("jb inspectcode gate passed (0 findings).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
