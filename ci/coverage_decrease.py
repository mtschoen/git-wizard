"""List the coverage measurements that decreased between two generated test reports.

The nightly run compares the TEST-REPORT.md it is about to publish with the one main
carries (the previous nightly's). Any decrease in the managed line or branch coverage of
a platform is reported, with no tolerance: a drop is any measured value lower than its
baseline. A decrease is advice, never a failure. A measurement missing from either report
(a skipped Windows run, a first report) is not compared.

With --file-issue, the decreases are also filed on the forge as the open issue titled
"Nightly coverage decreased" (or added to it as a comment when it is already open).
A delivery failure exits nonzero so the report is not published over its baseline.
The environment supplies GITEA_TOKEN, SERVER_URL, REPOSITORY and RUN_URL.
"""

import argparse
import json
import os
import re
import sys
import urllib.request
from decimal import Decimal
from pathlib import Path

PERCENT = r"([0-9]+(?:\.[0-9]+)?)%"
ISSUE_TITLE = "Nightly coverage decreased"
PAGE_SIZE = 50
PAGE_LIMIT = 40


def measurements(text):
    """Map (platform, measure) to its percentage for every coverage figure in a generated report."""
    values = {}
    platform = None
    lines = text.splitlines()
    for index, line in enumerate(lines):
        heading = re.fullmatch(r"## (.+)", line)
        if heading:
            platform = heading.group(1).strip()
        elif (
            platform
            and line.startswith("| Managed coverage |")
            and index + 2 < len(lines)
        ):
            row = re.fullmatch(
                rf"\| [^|]+ \| {PERCENT} \| {PERCENT} \|", lines[index + 2]
            )
            if row:
                values[(platform, "managed line")] = Decimal(row.group(1))
                values[(platform, "managed branch")] = Decimal(row.group(2))
    return values


def decreases(previous_text, current_text):
    """Describe each measurement lower in the current report than in the previous one."""
    previous = measurements(previous_text)
    current = measurements(current_text)
    return [
        f"{platform} {measure}: {previous[key]}% -> {current[key]}% ({current[key] - previous[key]})"
        for key in sorted(previous.keys() & current.keys())
        for platform, measure in [key]
        if current[key] < previous[key]
    ]


def forge_request(method, path, body=None):
    """One forge API call; the tests replace this function."""
    server = os.environ["SERVER_URL"]
    repository = os.environ["REPOSITORY"]
    data = None if body is None else json.dumps(body).encode("utf-8")
    request = urllib.request.Request(
        f"{server}/api/v1/repos/{repository}{path}",
        data=data,
        method=method,
        headers={
            "Authorization": f"token {os.environ['GITEA_TOKEN']}",
            "Content-Type": "application/json",
        },
    )
    with urllib.request.urlopen(request, timeout=60) as response:
        return json.loads(response.read() or b"null")


def open_issue_number(request):
    for page in range(1, PAGE_LIMIT + 1):
        issues = request(
            "GET", f"/issues?state=open&type=issues&limit={PAGE_SIZE}&page={page}"
        )
        for issue in issues:
            if issue["title"] == ISSUE_TITLE:
                return issue["number"]
        if len(issues) < PAGE_SIZE:
            return None
    return None


def file_issue(found, run_url, request=forge_request):
    """File or extend the decrease issue; returns a one-line description of what was done."""
    evidence = "\n".join(f"- {line}" for line in found) + f"\n- Run: {run_url}"
    number = open_issue_number(request)
    if number is not None:
        request(
            "POST",
            f"/issues/{number}/comments",
            {"body": f"Coverage decreased again.\n\n{evidence}"},
        )
        return f"commented {number}"
    body = (
        "## Problem\n\nThe nightly run measured lower coverage than the previous nightly on main. "
        "A decrease is advisory; the nightly fails only below the tracked threshold "
        "(ci/coverage-thresholds.json).\n\n"
        f"## Evidence\n\n{evidence}\n\n"
        "## Done when\n\nThe decrease is explained or the coverage is restored, "
        "and someone closes this issue by hand."
    )
    created = request("POST", "/issues", {"title": ISSUE_TITLE, "body": body})
    return f"created {created['number']}"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--previous", type=Path, required=True)
    parser.add_argument("--current", type=Path, required=True)
    parser.add_argument("--file-issue", action="store_true")
    arguments = parser.parse_args(argv)
    try:
        previous_text = arguments.previous.read_text(encoding="utf-8-sig")
        current_text = arguments.current.read_text(encoding="utf-8-sig")
    except OSError as error:
        parser.exit(1, f"{parser.prog}: {error}\n")
    found = decreases(previous_text, current_text)
    for line in found:
        sys.stdout.write(line + "\n")
    if found and arguments.file_issue:
        try:
            print(file_issue(found, os.environ["RUN_URL"]))
        except (OSError, KeyError, ValueError) as error:
            parser.exit(1, f"{parser.prog}: issue delivery failed: {error}\n")


if __name__ == "__main__":
    main()
