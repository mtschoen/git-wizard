#!/usr/bin/env python3
"""Post a coverage commit status and (optionally) gate on coverage.

The status context defaults to pr-crew/coverage (the exact context pr-crew's merge
gate reads); --context overrides it, e.g. pr-crew/coverage-windows for the Windows job.
--runner-os names the operating system that measured the report, for a job any runner can take.

Computes line-coverage percent from a coverage report and can:
  * POST it as a Gitea commit status (context=pr-crew/coverage) on $GITHUB_SHA
    using the auto $GITHUB_TOKEN  (default behaviour; suppress with --skip-post),
  * write a line/branch coverage table to $GITHUB_STEP_SUMMARY  (--summary),
  * fail the build when line coverage is below the tracked threshold of one
    measurement  (--gate-measurement NAME, thresholds in ci/coverage-thresholds.json).

Percent source:
  --cobertura "<glob>"   -> merge Cobertura XML line hits across matched files,
                            ignoring sources under external/ (vendored submodule)
                            (a line counts covered if any report shows hits>0)

On a measurement failure it posts state=error (so pr-crew reads the gate as
'unreadable', not silently missing). A plain status post then still exits 0 so
an `if: always()` step does not double-fail the job; but when --gate-measurement
is set, an unreadable report is treated as a gate failure (exit 1). A POST/network
failure DOES raise.

--advisory is the pull request and merge-train mode: the status is always success,
an unreadable report says "coverage unavailable: <cause>", and nothing can fail.

TLS: HTTPS requests use Python's default SSL context; certificate verification
is not overridden.
"""

from __future__ import annotations

import argparse
import glob
import json
import os
import sys
import urllib.request
from pathlib import Path
from xml.etree import ElementTree

DEFAULT_CONTEXT = "pr-crew/coverage"
THRESHOLDS_PATH = Path(__file__).with_name("coverage-thresholds.json")


def _tracked_line_threshold(measurement: str) -> float:
    with open(THRESHOLDS_PATH, encoding="utf-8") as handle:
        thresholds = json.load(handle)
    if measurement not in thresholds:
        sys.exit(
            f"{THRESHOLDS_PATH.name} tracks no coverage threshold for {measurement}"
        )
    return float(thresholds[measurement]["line"])


def _cobertura_paths(patterns: list[str]) -> list[str]:
    paths = [
        path
        for pattern in patterns
        for path in glob.glob(pattern, recursive=True)
        if "/bin/" not in path and "/obj/" not in path
    ]
    if not paths:
        raise FileNotFoundError(
            "no Cobertura XML matched "
            + ", ".join(repr(pattern) for pattern in patterns)
        )
    return paths


def _is_vendored(filename: str) -> bool:
    """True for sources under external/ (the MFTLib submodule): a local build instruments
    them while CI's report does not, and the figure is about first-party code."""
    normalized = filename.replace("\\", "/")
    return normalized.startswith("external/") or "/external/" in normalized


def _percent_from_cobertura(patterns: list[str]) -> float:
    lines: dict[tuple[str, str], bool] = {}
    for path in _cobertura_paths(patterns):
        for class_node in ElementTree.parse(path).getroot().iter("class"):
            filename = class_node.get("filename", "")
            if _is_vendored(filename):
                continue
            for line_node in class_node.iter("line"):
                key = (filename, line_node.get("number", ""))
                lines[key] = (
                    lines.get(key, False) or int(line_node.get("hits", "0")) > 0
                )
    if not lines:
        raise ValueError("no source lines in Cobertura XML")
    return 100.0 * sum(1 for covered in lines.values() if covered) / len(lines)


def _branch_percent_from_cobertura(patterns: list[str]) -> float:
    """Average of the root branch-rate across reports (informational summary only).

    Exact for the single-report case CI produces; a reasonable approximation if
    coverage is ever split across multiple Cobertura files.
    """
    rates = [
        float(rate)
        for path in _cobertura_paths(patterns)
        if (rate := ElementTree.parse(path).getroot().get("branch-rate")) is not None
    ]
    return 100.0 * sum(rates) / len(rates) if rates else 0.0


def _write_summary(
    line_percent: float, branch_percent: float, runner_label: str
) -> None:
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if not path:
        return
    with open(path, "a") as handle:
        handle.write(f"## Coverage{runner_label}\n\n")
        handle.write("| Metric | Coverage |\n| --- | --- |\n")
        handle.write(f"| Line | {line_percent}% |\n")
        handle.write(f"| Branch | {branch_percent}% |\n")


def _post(context: str, state: str, description: str) -> None:
    server = os.environ["GITHUB_SERVER_URL"]
    repository = os.environ["GITHUB_REPOSITORY"]
    sha = os.environ["GITHUB_SHA"]
    run_id = os.environ.get("GITHUB_RUN_ID", "")
    body = json.dumps(
        {
            "context": context,
            "state": state,
            "description": description,
            "target_url": f"{server}/{repository}/actions/runs/{run_id}",
        }
    ).encode()
    request = urllib.request.Request(
        f"{server}/api/v1/repos/{repository}/statuses/{sha}",
        data=body,
        method="POST",
        headers={
            "Authorization": f"token {os.environ['GITHUB_TOKEN']}",
            "Content-Type": "application/json",
        },
    )
    urllib.request.urlopen(request).read()


def _post_if_requested(
    arguments: argparse.Namespace, state: str, description: str
) -> bool:
    if arguments.skip_post:
        return False
    try:
        _post(arguments.context, state, description)
        return True
    except (OSError, KeyError) as error:
        if not arguments.advisory:
            raise
        print(
            f"advisory coverage status post failed (non-fatal): {error}",
            file=sys.stderr,
        )
        return False


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cobertura", nargs="+", required=True)
    parser.add_argument(
        "--context",
        default=DEFAULT_CONTEXT,
        help="commit status context to post (default: %(default)s)",
    )
    parser.add_argument(
        "--gate-measurement",
        default=None,
        help="fail (exit 1) when line coverage is below this measurement's tracked "
        "threshold in ci/coverage-thresholds.json (linux or windows)",
    )
    parser.add_argument(
        "--advisory",
        action="store_true",
        help="never fail: post success, or 'coverage unavailable: <cause>' when unreadable",
    )
    parser.add_argument(
        "--summary",
        action="store_true",
        help="write a line/branch coverage table to $GITHUB_STEP_SUMMARY",
    )
    parser.add_argument(
        "--skip-post",
        action="store_true",
        help="do not POST the commit status (e.g. for the dedicated gate step)",
    )
    parser.add_argument(
        "--runner-os",
        default="",
        help="operating system that measured the report, named in the status and summary",
    )
    arguments = parser.parse_args(argv[1:])
    if arguments.advisory and arguments.gate_measurement:
        parser.error("--advisory cannot be combined with --gate-measurement")

    runner_label = f" ({arguments.runner_os})" if arguments.runner_os else ""

    try:
        percent = _percent_from_cobertura(arguments.cobertura)
    except (OSError, ValueError, KeyError, TypeError, ElementTree.ParseError) as error:
        print(f"coverage measurement failed: {error}", file=sys.stderr)
        if arguments.advisory:
            _post_if_requested(
                arguments,
                "success",
                f"coverage unavailable{runner_label}: {str(error)[:140]}",
            )
        else:
            _post_if_requested(arguments, "error", "coverage measurement failed")
        # A gate step treats an unreadable report as a failure; a plain status
        # post stays non-fatal so an `if: always()` step won't double-fail.
        return 1 if arguments.gate_measurement is not None else 0

    percent = round(percent, 2)

    description = f"{percent}% line coverage{runner_label}"
    if _post_if_requested(arguments, "success", description):
        print(f"posted {arguments.context} success: {description}")

    if arguments.summary:
        try:
            branch_percent = (
                round(_branch_percent_from_cobertura(arguments.cobertura), 2)
                if arguments.cobertura
                else 0.0
            )
            _write_summary(percent, branch_percent, runner_label)
        except (OSError, ValueError, ElementTree.ParseError) as error:
            if not arguments.advisory:
                raise
            print(
                f"advisory coverage summary failed (non-fatal): {error}",
                file=sys.stderr,
            )

    if arguments.gate_measurement is not None:
        threshold = _tracked_line_threshold(arguments.gate_measurement)
        if percent < threshold:
            print(
                f"coverage gate FAILED: {arguments.gate_measurement} {percent}% line "
                f"< {threshold}% threshold",
                file=sys.stderr,
            )
            return 1
        print(
            f"coverage gate passed: {arguments.gate_measurement} {percent}% line "
            f">= {threshold}% threshold"
        )

    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
