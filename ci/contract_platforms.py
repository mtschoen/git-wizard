"""Which platform's CI job runs each contract test on a pull request.

A test is classified by what it executes. An entry names a module or a dotted test
prefix/id, and the longest matching entry wins. Only test IDs with no matching
module or dotted prefix in CLASSIFICATION are unclassified and run on BOTH
platforms; a new test inside a classified module inherits that module's platform,
so override the module entry with a dotted test id when a test requires the other
platform.

"linux": platform-neutral (text, JSON, YAML, Python, Bash or Node over fixtures,
simulated hosts); the Linux job runs it and the Windows job does not.
"windows": needs Windows or PowerShell, which the Linux job does not provision;
only the Windows job runs it.
"""

LINUX = "linux"
WINDOWS = "windows"
PLATFORMS = (LINUX, WINDOWS)

CLASSIFICATION = {
    "test_aislop_workflow": (
        LINUX,
        "reads the workflow and config text and parses the workflow YAML",
    ),
    "test_aislop_gate": (
        LINUX,
        "ci/aislop-gate.sh under bash with stub git, npx, pnpm and sleep",
    ),
    "test_aislop_report_summary": (
        LINUX,
        "runs ci/aislop-report-summary.js under node over a JSON fixture",
    ),
    "test_bash_resolution": (
        LINUX,
        "pure PATH search; Windows and POSIX hosts are simulated by arguments and patches",
    ),
    "test_build_macos_app": (
        LINUX,
        "scripts/build_macos_app.py with every dotnet, sips, iconutil and codesign call patched",
    ),
    "test_checkout": (
        LINUX,
        "git calls are patched; asserts workflow text and output files",
    ),
    "test_ci_complete_job": (
        LINUX,
        "parses the workflow YAML; asserts the final job needs every other job",
    ),
    "test_contract_platforms": (
        LINUX,
        "pure Python over the classification table and workflow text",
    ),
    "test_coverage_decrease": (
        LINUX,
        "report comparison and Bash publisher replay against a local Git remote",
    ),
    "test_coverage_collection": (
        LINUX,
        "runs ci/gates.sh test with a stub dotnet under bash",
    ),
    "test_developer_tools": (
        LINUX,
        "inventory, bash -n, py_compile and workflow or document text checks",
    ),
    "test_developer_tools.DeveloperToolsTests.test_powershell_tools": (
        WINDOWS,
        "runs ci/check-developer-tools.ps1 under pwsh and asserts the Windows job-object and .cmd self-tests ran",
    ),
    "test_developer_tools.DeveloperToolsTests.test_powershell_gate_rejects_parse_and_self_test_failures": (
        WINDOWS,
        "runs the PowerShell developer-tools driver under pwsh",
    ),
    "test_format_on_save": (LINUX, "hook logic with a patched subprocess"),
    "test_generate_test_report": (
        LINUX,
        "Python report generator over TRX and Cobertura fixtures",
    ),
    "test_jb_log_gate": (
        WINDOWS,
        "every test spawns pwsh to run ci/jb-log-gate.ps1 or ci/windows-gates.ps1 inspect",
    ),
    "test_offline_linux_job": (
        LINUX,
        "Linux job workflow text and offline dotnet restore into a scratch directory",
    ),
    "test_parse_jb_report": (LINUX, "Python script over a JSON fixture"),
    "test_post_coverage_status": (LINUX, "Python script over Cobertura fixtures"),
    "test_preflight": (
        LINUX,
        "preflight CLI under bash with stub tools; hosts are simulated",
    ),
    "test_release_cleanup": (
        LINUX,
        "release cleanup script under POSIX bash with stubs",
    ),
    "test_windows_native_gate": (
        LINUX,
        "ci/gates.sh as a simulated Windows host with logging pwsh and dotnet stubs under bash",
    ),
    "test_macos_gates": (
        LINUX,
        "ci/gates.sh as a simulated Darwin host with logging stubs under bash; evaluates one project property",
    ),
    "test_macos_workflow": (
        LINUX,
        "parses the macOS workflow YAML and evaluates its condition; runs its provisioning step under bash",
    ),
    "test_ci_job_routing": (
        LINUX,
        "parses the workflow YAML and evaluates its conditions for each event and switch",
    ),
    "test_verify_windows": (
        LINUX,
        "scripts/verify-windows.sh under bash with a stub ssh",
    ),
    "test_verify_windows.VerifyWindowsTests.test_bootstrap_reports_script_failures_as_nonzero": (
        WINDOWS,
        "runs the captured bootstrap command under PowerShell",
    ),
    "test_verify_windows.VerifyWindowsTests.test_remote_value_single_quote_delimiters_are_doubled": (
        WINDOWS,
        "evaluates the generated single-quoted assignment under pwsh",
    ),
}


def classification_of(test_id):
    """Return the platform a test is limited to, or None when it runs on both."""
    parts = test_id.split(".")
    for length in range(len(parts), 0, -1):
        entry = CLASSIFICATION.get(".".join(parts[:length]))
        if entry:
            return entry[0]
    return None


def runs_on(test_id, platform):
    return classification_of(test_id) in (None, platform)
