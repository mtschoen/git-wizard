"""Pull request checks that run on whichever operating system takes the job.

report-guard rejects a pull request that touches the generated TEST-REPORT.md, compared
from the merge base with $PR_BASE. ci-complete reads the job's `needs` object as JSON from
$NEEDS and passes only when every needed job ended in success or skipped. Both fail closed
on input they cannot read.
"""

import argparse
import json
import os
import sys

import checkout

PASSING_RESULTS = ("success", "skipped")


def report_guard():
    base = os.environ.get("PR_BASE")
    comparison = checkout.fetch_pull_request_comparison(base) if base else None
    if comparison is None:
        print(
            f"Cannot compare this pull request with its base {base!r}.", file=sys.stderr
        )
        return 1
    changed = checkout.git(
        "diff", "--name-only", *comparison, "--", checkout.REPORT_PATH
    )
    if changed.returncode:
        print(f"git diff failed: {changed.stderr}", file=sys.stderr)
        return 1
    if changed.stdout:
        print(
            f"{checkout.REPORT_PATH} is generated on main by CI and must not be edited in a pull request.",
            file=sys.stderr,
        )
        return 1
    return 0


def ci_complete():
    try:
        needs = json.loads(os.environ["NEEDS"])
        results = {job: outcome["result"] for job, outcome in needs.items()}
    except (KeyError, ValueError, TypeError, AttributeError) as error:
        print(f"NEEDS is not a map of job results: {error!r}", file=sys.stderr)
        return 1
    for job, result in results.items():
        print(f"{job}: {result}")
    failed = [job for job, result in results.items() if result not in PASSING_RESULTS]
    if failed or not results:
        print(
            f"Not success or skipped: {', '.join(failed) or 'no needed jobs'}",
            file=sys.stderr,
        )
        return 1
    return 0


CHECKS = {"report-guard": report_guard, "ci-complete": ci_complete}


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("check", choices=CHECKS)
    return CHECKS[parser.parse_args(arguments).check]()


if __name__ == "__main__":
    sys.exit(main())
