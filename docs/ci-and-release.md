# CI, quality gates and release

## Local CI preflight

Run `bash tools/ci-preflight.sh --all` before pushing, or
`bash tools/ci-preflight.sh --changed-from main`. The latter validates the ref
and conservatively runs every host gate; it never guesses which gates a diff can skip.
Use `--only format` (repeatable) for diagnosis. Scopes: `native`, `restore`,
`format`, `build`, `inspect`, `test`, `coverage`, `contracts`, `aislop`; `coverage-gate`
(the nightly's tracked-threshold gate) runs only with `--only coverage-gate`, never in `--all`.
Every selected gate completes even after another fails; the final exit is nonzero
on failure (2 for invalid arguments or unsupported platforms).

The wrapper declares `pr-crew-preflight-protocol: 1`. Complete successful runs
on clean, unchanged HEAD write the protocol stamp at the Git-resolved
`pr-crew/preflight-stamp.json` path. Targeted runs invalidate but never mint stamps.
The protocol's fixed gate-set labels (`gates`, `node`, `python`, `test-delta`)
identify a complete publication run, not this repository's scope names.

Linux runs the native/managed MFTLib build, project restore/build and analyzer gate,
solution format check, NUnit with coverage, the advisory coverage summary,
preflight contracts, and pinned aislop. Windows (Git Bash + Python 3 + PowerShell 7)
runs its native/full-solution build, format, NUnit with coverage, the advisory coverage summary,
contracts, pinned aislop and InspectCode; provision `jb` on PATH with the runner's
global naming configuration. The `coverage` gate never fails on a low figure; `--only coverage-gate`
applies this platform's tracked threshold, and a missing or unreadable report fails it.
Linux explicitly skips Windows InspectCode. In CI, aislop replaces both the separate Linux format
step and the Windows InspectCode step ([issue 817](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/817)),
while local Windows preflight runs `format`, `inspect` and `aislop` (`GATES` in `ci/preflight.py`).
The local runs are kept because they are not equivalent to the scanner's: the pull-request tier skips the scanner's InspectCode, and the standalone `inspect` gate selects a .NET 10 runtime view.
Neither host proves the other host's platform-specific tests. macOS is
refused because no pull request job runs there; run single gates with `bash ci/gates.sh <gate>` on a Mac. Missing required tools fail their gate.
In full scope (`CONTRACT_SCOPE=all`, used by local preflight, the nightly and a manual `workflow_dispatch` replay of it), the contracts gate also validates the maintained-tools inventory, parses Bash/Python scripts, and tests hook logic on both hosts; Windows requires PowerShell parsing and isolated helper tests (and reports an explicit skip for the PyYAML workflow contract when PyYAML is absent), and Linux requires PyYAML for the workflow contract (and reports an explicit PowerShell skip when pwsh is absent).

### Platform-split contract tests

Pull requests, `main` pushes and merge-train pushes split preflight contract tests by platform through `CONTRACT_SCOPE=platform`.

- On pull requests and on pushes to `main` and the merge train, the `Preflight contract tests` steps of `Test (Linux)` and `Test (Windows)` set `CONTRACT_SCOPE=platform`, so `ci/run_contracts.py` runs only the tests classified for that satellite's platform plus test IDs with no matching module or dotted prefix in `CLASSIFICATION`.
- `ci/contract_platforms.py` is the reviewable table (module or dotted test id, platform, reason; the longest entry wins).
- Platform-neutral modules (text, JSON, YAML, Python, Bash or Node checks, simulated hosts) are `linux` and run in the Linux job only.
- Tests that spawn PowerShell (`test_jb_log_gate`, the two PowerShell tests in `test_developer_tools`, and the bootstrap and single-quote round-trip tests in `test_verify_windows`) are `windows` and run in the Windows job only.
- Only IDs with no matching module or dotted prefix run on both jobs; a new test inside an already-classified module inherits that module's platform, so contributors must add a dotted-ID override when a test in a classified module requires the other platform.
- `ci/test_contract_platforms.py` pins that rule, the table's entries and the workflow wiring.
- The nightly, a manual `workflow_dispatch` run and local preflight (`ci/preflight.py` forces `CONTRACT_SCOPE=all`) run every test on the host, as does `bash ci/gates.sh contracts` when `CONTRACT_SCOPE` is unset.
- The changed-path skip below is unchanged and still decides whether the step runs at all.

### Native Windows contract discovery

For direct native-Windows Python contract discovery, select Git Bash from Git's
`usr\bin` directory, not its `bin` launcher. The `bin\bash.exe` launcher prepends
`/mingw64/bin:/usr/bin` to the child `PATH`, ahead of the extensionless fixture
doubles, so real `git` or `ssh` can be selected instead. With `git` already on
`PATH`, this PowerShell setup changes only the current process:

```powershell
$gitExec = (git --exec-path).Trim()
$gitRoot = (Resolve-Path -LiteralPath (Join-Path $gitExec '../../..')).Path
$env:PATH = (Join-Path $gitRoot 'usr\bin') + [IO.Path]::PathSeparator + $env:PATH
python -m unittest discover -s ci -v
```

The shared Bash entry is distinct: from Git Bash, run `bash ci/gates.sh contracts`
or `bash tools/ci-preflight.sh --only contracts` to start Bash before native
Python, using the same gate recipe as CI. Do not assume that direct native-Python
discovery has the same executable lookup without the `usr\bin` setup above.

### Shared gate recipes and results

CI and local execution share `ci/gates.sh`, `ci/windows-gates.ps1` and
`ci/aislop-gate.sh`, including the pinned fork and C# file-count check. Prepare
the scanner once with `bash ci/aislop-gate.sh prepare` (network required);
the local gate refuses a missing/mismatched pin or successful-build receipt instead
of downloading implicitly. Preparation invalidates that receipt before any work
and writes the pin only after installation (including its build lifecycle) succeeds.
Its default tool directory is `git-wizard/aislop` under `LOCALAPPDATA` on Windows
or `${XDG_STATE_HOME:-$HOME/.local/state}` elsewhere, outside the scanned checkout
(`RUNNER_TEMP/aislop` on CI); `AISLOP_TOOL_DIRECTORY` can point
to an owned cache elsewhere. With populated tool/NuGet caches no forge credentials are required for gate verdicts; the aislop scope still needs NuGet advisory access for `security.audit` (an unreachable or slow feed past the 30 s `auditTimeout` fails the gate as `security/dependency-audit-skipped`), while the remaining gates run offline. Results use unique directories
outside the checkout as described in [testing](testing.md). Set `CI_RESULTS_DIRECTORY` explicitly to
reuse a results root, including separate `--only test` and `--only coverage` (or `coverage-gate`) invocations.
Each test invocation writes a fresh child directory and replaces the root's
`current-test-directory` pointer. Coverage evaluates only that invocation's reports;
older results remain available for diagnosis but never contribute to the verdict.
When a selected test gate fails without producing Cobertura input, a later coverage
gate in that run is explicitly skipped; the failed test still makes the run fail.
Current-invocation Cobertura input is evaluated even if tests fail. Coverage alone still
fails on missing input. `CI_PREFLIGHT_STAMP_PATH` overrides the Git-resolved stamp
location for isolated execution; contract tests redirect it and state/results paths
to owned temporary directories, leaving developer stamps and state untouched.
Provisioning, status posts, uploads,
release/preview/screenshot jobs, destructive main-only clean/init verification,
and attended elevation/desktop tests are explicitly skipped at runtime, not passed.

## Lint gates

The bar is **0 findings** across every configured analyzer.

- **Analyzers + naming (CA*/IDE*/RCS*)** - `Directory.Build.props` sets `EnableNETAnalyzers`, `AnalysisLevel=latest-Recommended`, `EnforceCodeStyleInBuild`, and **`TreatWarningsAsErrors`**, so a normal `dotnet build`/MSBuild build *is* the gate. Roslynator 4.15.0 contributes only the explicitly pinned RCS1001 and RCS1003 (braces for multi-line statements), RCS1161 (explicit enum values), RCS1168 (contract-consistent parameter names), RCS1238 (no nested conditional operators), and RCS1249 (no unnecessary null-forgiving operator) rules from `.editorconfig`; every other RCS rule remains disabled by default, so dependency updates cannot silently expand the gate. AsyncFixer supplies the async checks, and `CA2000`/`CA1849`/`CA2016` the disposal, blocking-call, and token-forwarding ones (`CA2000` is disabled under `GitWizardTests`). `EnforceCodeStyleInBuild` also turns the `.editorconfig` naming ruleset (IDE1006, at `warning`) into a **build error** - so the editorconfig is the **authoritative naming gate**, not just an IDE hint. MFTLib does not inherit these.
- **MSBuild task warnings** - `TreatWarningsAsErrors` reaches only the C# compiler. `MSBuildTreatWarningsAsErrors`, set beside it, also fails the build on warnings logged by MSBuild tasks, such as the Avalonia XAML compiler's `AVLN` codes; `ci/script-tests/xaml-warning-gate.tests.ps1` is the negative control.

- **String comparisons (CA1307)** - `.editorconfig` sets `warning` for the core, CLI, desktop and headless screenshot projects. `TreatWarningsAsErrors` makes an implicit string comparison a build error in those projects.

### Script checks

These checks use tracked repository files and exclude `external/`.

| Local command | CI runner | Check |
| --- | --- | --- |
| `bash ci/gates.sh ruff` | Either `platform-agnostic-light` host | Ruff `0.17.1` on `PATH`, using its default lint rules. The direct invocation propagates tool failures as well as findings. |
| `bash ci/gates.sh powershell-lint` | `windows-latest` | PowerShell 7 (`pwsh` on `PATH`) with PSScriptAnalyzer `1.25.0` on `PSModulePath`. The only enabled rule is `PSAvoidAssignmentToAutomaticVariable`. |
| `bash ci/gates.sh shellcheck` | `linux-light` (nightly: `ubuntu-latest`) | ShellCheck `0.9.0` on `PATH`, including the extensionless preview scripts. The workflow reports failures without blocking CI. |

Ruff and ShellCheck use fleet-provisioned binaries. Provision PowerShell 7 and
the pinned module for the runner account before enabling these gates; the jobs
do not download tools. Missing tools make the corresponding command fail.

### Formatting and naming

`.editorconfig` defines the canonical C# formatting and naming rules enforced by `dotnet format`, CI, and local on-save hooks.

- `.editorconfig` is the canonical C# standard: **utf-8 (no BOM)**, CRLF, 4-space, and the full naming ruleset at `warning` -> build error (PascalCase types/members/const/static-readonly; `_camelCase` **all** private/internal fields incl. mutable static; camelCase params/locals; no `m_`/`k_`/`s_`).
- Formatting/charset check: `dotnet format git-wizard.slnx --verify-no-changes` (CI runs it through the aislop gate's format engine, subcommands `whitespace`, `style` and `analyzers`, so IDE0003 and IDE0049 are reported as `csharp-formatting/<id>`); apply: `dotnet format git-wizard.slnx`.
- Local on-save hooks (`scripts/format-on-save.py`, wired in the tracked `.claude/settings.json` for Claude and `.agents/hooks.json` for Antigravity/AGY) run whitespace formatting per edit.
- The Python entry point is the single cross-platform implementation for both harnesses: it parses the hook JSON from stdin and runs `dotnet format whitespace` directly via `subprocess`, reporting one of three outcomes the calling harness can tell apart - a benign `skipped` (not applicable, or `dotnet` unavailable, exit 0), a successful `applied` (exit 0), or a loud `FAILED` when the formatter ran and returned a nonzero exit code (stderr, exit 2).
- `dotnet format` fixes charset/whitespace/style but **cannot** auto-fix IDE1006 naming - rename via Rider/`jb cleanupcode`.

### Deep inspection

CI runs deep inspection through `aislop / quality-gate`, while `ci/windows-gates.ps1 inspect` and `ci/parse-jb-report.py` provide the local diagnostic gate and SARIF report reader.

- CI runs deep inspection through `aislop / quality-gate` (`.gitea/workflows/aislop.yml`, with `lint.csharp.projectEvaluation: true` and `lint.csharp.jbExcludeTypes: []` in `.aislop/config.yml`, honoring `.editorconfig` promotions and `InconsistentNaming`, and rejecting jb analyzer-load errors per [aislop PR #229](https://gitea.fleet.sticktoitive.net/schoen/aislop/pulls/229) and PR #271).
- The standalone `ci/windows-gates.ps1 inspect` wrapper and `ci/parse-jb-report.py` remain as local/manual diagnostic tools with their contract tests.
- The local recipe runs `jb inspectcode git-wizard.slnx -o=jb-report.json --settings=git-wizard.slnx.DotSettings --severity=WARNING --no-updates --properties:Configuration=Release --properties:NuGetLockFilePath=obj/packages.lock.json`, gated by `ci/windows-gates.ps1 inspect` (run locally through `bash tools/ci-preflight.sh --only inspect` or `bash ci/gates.sh inspect`).
- Root `global.json` selects .NET SDK 10.0.402 or a later 10.0.4xx patch (`rollForward: latestPatch`), which fixes the MSBuild SDK and `latest-Recommended` analyzer level, but does not constrain `jb` or its `inspectcode` child: both tool apphosts target `.NET 8` (`Microsoft.NETCore.App` and `Microsoft.WindowsDesktop.App`) with `rollForward: LatestMajor`.
- `ci/windows-gates.ps1 inspect` therefore also selects a `.NET 10` tool runtime for the inspection process tree, reusing a `.NET <= 10` installation directly or exposing a temporary gate-owned view of the installed host, selected `10.0.x` SDK and `10.0` shared frameworks (`DOTNET_ROOT`, architecture-specific `DOTNET_ROOT_<ARCH>`, `DOTNET_MULTILEVEL_LOOKUP=0` and `PATH`) when `.NET 11` or newer is installed alongside `.NET 10`, and fails fast if required `10.0` components are missing.
- The gate captures jb's stdout and stderr to `jb-stdout.log` and `jb-stderr.log` beside the report, echoes them, checks the logs and report presence, then delegates SARIF parsing to `ci/parse-jb-report.py` to print per-rule counts and finding locations (`uri:line`) and exits non-zero on any finding, on an absent, empty or invalid report, or when `ci/jb-log-gate.ps1` finds `Roslyn error`, `AssemblyLoading` or `ReflectionTypeLoadException` in either log (`LoggerException` alone is not a load failure: jb wraps a crashed built-in inspection in it).
- jb exits 0 with a valid report when its own Roslyn host could not load an analyzer dependency (for example `Roslyn error AssemblyLoading from Microsoft.CodeAnalysis.CodeStyle` naming `Microsoft.Bcl.AsyncInterfaces, Version=10.0.0.10`, written to stderr), so a zero exit does not prove every analyzer ran; the gate prints each offending log line.
- `ci/test_jb_log_gate.py` covers runtime isolation, missing-component checks and the log/SARIF gates.
- Its configuration-specific restore uses per-project disposable locks under `obj/` while retaining Release analysis; redirect local reports outside the checkout.
- To inspect a saved report directly, run `python ci/parse-jb-report.py <report.json>` (it prints each finding as `uri:line`); `ci/test_parse_jb_report.py` exercises it in the contracts gate.
- Match the gate's invocation exactly - omitting `--settings`/`--severity` reports suggestion-tier findings the gate never sees; run `bash tools/ci-preflight.sh --only inspect` on mixed-SDK Windows hosts so both SDK and tool-runtime selection apply.
- Rules promoted to WARNING by the issue 382 ruling are pinned in `.editorconfig`: the if/foreach/for/while/using/lock brace rules and `UseCollectionExpression`, `SuggestVarOrType_*`, `RedundantVerbatimStringPrefix` and `RedundantStringInterpolation` through `resharper_*_highlighting` keys (jb honors these, not a `.DotSettings` severity, so this gate fails on any new finding), and RCS1001, RCS1003 and RCS1249 through `dotnet_diagnostic` keys (the build fails on them via `TreatWarningsAsErrors`).
- `NUnit2045` and `NUnit2056` are pinned to WARNING only under `GitWizardTests/**.cs` and fail the test build through `TreatWarningsAsErrors`.
- The editorconfig is the primary naming gate.
- **jb-CLI binds `InconsistentNaming` to the machine's global ReSharper config, not the solution `.DotSettings`**; provision that configuration consistently with `.editorconfig`.

Keep manually run tools and their contract tests, including parse-jb-report and
verify-windows; lack of a production caller is not grounds for deletion.

### aislop

`.gitea/workflows/aislop.yml` runs the pinned aislop fork as the CI format, inspection, security audit, and architecture gate.

- `.gitea/workflows/aislop.yml` gates C# and Python at `failBelow: 100` in `.aislop/config.yml`.
- The workflow uses the fork pinned in `.aislop/fork-commit` through `ci/aislop-gate.sh`, including its build lifecycle and minimum C# file-count check.
- Do not substitute the public npm scanner: it does not supply this fork's C# engine.
- `lint.csharp.projectEvaluation` is `true` (issue 381): the scan runs jb inspectcode on `git-wizard.slnx` and roslynator on the restored projects from a prepared workspace (submodule checkout, native MFTLib, managed MFTLib, full restore).
- The job runs once per trigger on the `platform-agnostic-light` label, so whichever Linux, Windows or macOS runner is free takes it (owner ruling 2026-12-08): git-wizard has no C++ project and every project targets `net10.0`, so Linux and Windows analyze the same projects with the same manifest-pinned jb and roslynator.
- Only the workspace preparation differs: Windows builds the native library with VS MSBuild in Release and Debug, because jb's own build pass compiles the solution in Debug; Linux builds it once with CMake, which serves every configuration, and puts the image's baked Node on PATH; macOS builds only the managed assemblies and uses the host's Node.
- `ci/aislop-gate.sh prepare` installs the fork with the `pnpm` on `PATH` when it is the fork's pinned version, else through `npx -y` at that version.
- aislop reports a skipped or incomplete C# pass itself.
- On success and failure the gate prints each engine's elapsed time and issue count, each C# analyzer execution record (tool, status, elapsed seconds, targets, and every analyzed project), and finding counts per engine and severity, so the job log shows which projects jb and roslynator covered.
- Findings map to fixes, not mutes: oversized files split into partials, long functions extracted, TODOs tracked as issues, narrative comments retain why-rationale.
- Pin updates are deliberate commit changes, not a moving branch reference.
- The config's two opt-ins (issue 817) are `lint.csharp.jbExcludeTypes: []` and `format.csharp.subcommands: [whitespace, style, analyzers]`; this makes the gate the only format and JetBrains InspectCode check in CI.
- `security.audit: true` (one NuGet advisory listing per project on each scan, reusing the NuGet HTTP cache) and `engines.architecture: true` (backed by `.aislop/rules.yml`) are also enabled.
- The workflow also runs on a nightly schedule (05:53 UTC, skipped while the repository variable `NIGHTLY_CI` is `off`): the same single job, on whichever runner is free.

On pull requests the workflow sets `AISLOP_TIER=pull-request`, which skips only
InspectCode (`--skip-engine lint.csharp.jb`) and still runs Roslynator. Merge-train
pushes, main pushes that scan, nightly and manual runs, and local preflight use
the default `full` tier. The gate checks the report for the expected skip list
and analyzer statuses before accepting either tier.

The aislop gate disables MSBuild node reuse, MSBuild servers and shared compilation for its child builds, and reaps both its heartbeat shell and timer, so descendants cannot retain the runner's output pipes after the gate exits.

Run evidence is not tracked in the repository: coverage figures live in the informational `pr-crew/coverage` commit status and the CI job summary, and attended verification passes are recorded as comments on the issue they verify.

## CI infrastructure

Workflows live in `.gitea/workflows/`; YAML is the source of truth for jobs and
steps. Preserve job names and required checks.

### Test jobs

`ci.yml` runs each test once per pull request: a platform-agnostic core on whichever runner is free, and one
satellite per operating system for what must run there. `ci/test_ci_job_routing.py` pins this table.

| Job | Runner label | Pull requests, merge-train and `main` pushes | Nightly and `workflow_dispatch` |
| --- | --- | --- | --- |
| `test-core`, `Test (core)` | `platform-agnostic` (a Linux container or a Windows host) | Native and managed build, restore, analyzer build, and the fast tests without the `OsSpecific` category (`CI_TEST_SCOPE=core`) | Does not run |
| `test-linux`, `Test (Linux)` | `linux-light`; nightly `ubuntu-latest` | The same build, the fast `OsSpecific` tests (`CI_TEST_SCOPE=os-specific`), the Linux share of the contract tests, advisory ShellCheck | Every test with coverage and the Linux threshold gate, all contract tests, ShellCheck |
| `test-windows`, `Test (Windows)` | `windows-latest` | The same build with VS MSBuild, the fast `OsSpecific` tests, the Windows share of the contract tests, PowerShell lint; on `main` also the screenshot and the clean-tree check | Every test with coverage and the Windows threshold gate, all contract tests, PowerShell lint, screenshot |
| `init-verify`, `Post-clean init (Windows, main only)` | `windows-latest` | `main` pushes only | Does not run |
| `report-guard` | `platform-agnostic-light` | Pull requests only | Does not run |
| `publish-report` | `ubuntu-latest` | Does not run | On `main` |
| `ci-complete`, `CI complete` | `platform-agnostic-light` | Pull requests only | Does not run |

The [macOS tests](#macos-tests) are a separate, opt-in workflow.

A test that passes on the core's operating system and fails on the other is found by the nightly, which runs the
whole suite on both; fix the test or give it the `OsSpecific` category ([OS-specific tests](testing.md#os-specific-tests)).

**An offline runner.** A job with no online runner stays pending and the pull request waits; nothing skips by itself.
For a long absence, set one repository Actions variable to `off` (unset means on):

| Variable | Skips | Still runs |
| --- | --- | --- |
| `WINDOWS_CI` | `Test (Windows)`, and with it `init-verify`; the release's Windows jobs ([release checklist](#release-checklist)) | `Test (core)`, on a Linux runner |
| `LINUX_CI` | `Test (Linux)`, and with it `publish-report` | `Test (core)`, on a Windows runner |
| `NIGHTLY_CI` | Every scheduled job | Pull requests, pushes and dispatches |

`MACOS_CI` works the other way round: `Test (macOS)` runs only while it is `on`.

A switch never skips the core, `report-guard` or `CI complete`, and a skipped job passes the required checks. While a
satellite is off its share of the contract tests does not run, and `main` pushes repeat the gates because verified-tree
reuse needs all three test jobs. The nightly and `publish-report` need a Linux runner.

`.pr-crew.toml` maps each of these status contexts to the runner labels it waits for, so pr-crew can tell an offline
runner from a slow one. The map waives nothing. Change it together with a job name or `runs-on`.

### Early exits

`ci/checkout.py pin-only` is the
single early-exit implementation for Linux and Windows. It sets `pin_only` only for a successful diff
containing exactly `TEST-REPORT.md`, or exactly `.aislop/fork-commit` on a pull request; on a push to `main` or the
merge train, the pin-only classifier does not skip gates for a `.aislop/fork-commit`-only diff (exact-tree reuse below still applies).
Either singleton or a
docs-only pull request (below) sets `skip_gates`. The same command writes `run_contracts`, which is `false` only
when the diff succeeded, is nonempty and touches none of the contract tests' inputs
(`CONTRACT_INPUT_*` in `ci/checkout.py`: `ci/`, `scripts/`, `tools/`, `.gitea/workflows/`,
`.preview/`, `.aislop/`, `docs/`, `AGENTS.md`, `.pr-crew.toml`, `.gitignore`, `TEST-REPORT.md`,
`Directory.Build.props`, `git-wizard.slnx`, root `global.json`, depth-one project files (and anything beneath a depth-one name) with a
case-insensitive `.csproj` suffix, lock files, and `.gitattributes` files at any depth; every comparison case-folds the path, so spellings such as U+017F in `.csproj` match as on Windows, while the
`pin_only` singleton stays exact). On pull requests the diff runs from the merge base
of the fetched base tip and HEAD (the checkout is unshallowed first), so base-side changes that landed after the
branch was cut never count; an unreachable merge base runs everything. On pull requests, the
`Preflight contract tests` steps skip pin/report-only changes or a diff with
`run_contracts=false`. A failed fetch or diff, an empty diff or missing outputs
run the contracts. Push and scheduled events always select the contracts on enabled jobs,
including pin/report-only pushes and main pushes that reuse a verified tree (below); a satellite's switch (`WINDOWS_CI`, `LINUX_CI`) still disables
its share while it is `off`.
Never use workflow-level path filtering on required checks.
`ci/checkout.py clean` supplies both destructive Windows clean/status checks.

### Docs-only pull requests

Owner decision of 2026-12-05
([issue 1205 on MFTLib](https://gitea.fleet.sticktoitive.net/schoen/MFTLib/issues/1205#issuecomment-203395)):
on a pull request whose whole diff qualifies as docs-only, the test jobs skip their heavy steps.
Measured cost: 13% of pull request runs were docs-only. `ci/checkout.py pin-only` writes `skip_gates`,
which is `true` for a pin/report-only diff (the `pin_only` rule above) or a docs-only diff, and every
heavy step in `test-core`, `test-linux` and `test-windows` is conditioned on it, so the required checks still run and
pass. The Windows `pin_only` output stays separate because `init-verify` reads it.

A diff is docs-only when the event is `pull_request`, the diff computed successfully and is nonempty, and
every path (case-folded) matches `DOCS_ONLY_*` in `ci/checkout.py` without matching a contract input:

| Candidate path | Why the skipped test-job steps do not need it |
| --- | --- |
| `README.md`, `PLAN.md`, `CLAUDE.md` (repository root) | No project, script or test opens the repository's own copy; `README.md` in test sources names fixture files inside temporary repositories |
| `LICENSE.txt` (repository root) | No project packs it |
| `.gitea/pull_request_template.md` | Template for the forge's PR form |
| Markdown under `.agents/rules/` | Agent rule text |

`AGENTS.md` and `docs/**` are test inputs. `TEST-REPORT.md`, `Screenshots/` and non-markdown
paths under the prefixes above also do not qualify. Failed or empty diffs never qualify.
The prose shortcut applies only to pull requests. It leaves pin/report-only exits and verified-tree
reuse on main unchanged. A `TEST-REPORT.md`-only PR takes the singleton exit, but the report guard
rejects it. The `aislop / quality-gate` job still runs on docs-only PRs: the aislop
non-ASCII punctuation rule scans `.md` and `.txt` files, so a prose-only diff can still fail it.

### Verified-tree reuse on main pushes

A push to `main` does not repeat the gates on a tree that already passed them
(owner decision of 2026-12-05,
[issue 655 design option A](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/655#issuecomment-200881)).
`ci/verified_tree.py` runs right after the pin-only check in `test-core`, `test-linux` and `test-windows`, and first
in `aislop / quality-gate`. It reads the Actions API with `CI_REPORT_TOKEN` and takes, among the newest
200 runs, the newest completed `ci.yml` run whose event is `pull_request` or a push to
`pr-crew/merge-train/**` and whose commit's tree is byte-identical to `HEAD^{tree}`. Only the newest
completed run of each commit counts. That run is reused only when it concluded `success` with all three test
jobs successful (a satellite skipped by its switch does not count), each artifact requested with `--download` is present exactly once and unexpired, and the newest completed
merge-train `aislop.yml` run on the same commit succeeded with its `quality-gate`
job. Only a push to `pr-crew/merge-train/**` qualifies as full-tier reuse evidence;
a pull request `aislop.yml` run never qualifies. The lookup searches runs by commit, never
a pull request's `head.sha`, which the pin-bump bot moves when it reuses a branch. A tree that differs
anywhere, including only `TEST-REPORT.md`, is not a match.

On reuse the test jobs skip build, analyzers, tests,
the screenshot and the timings, and still succeed; contracts still run, and aislop skips every step
after the lookup. Each caller downloads and zip-tests only its requested archives before any reuse is
allowed; the aislop caller requests none. Each test job extracts only its own test-results
artifact from the reused run into `TestResults/verified` and uploads it again under the same name in
the current run. Main pushes measure no coverage, so the coverage steps do not run for them and no
coverage artifact is requested.
`init-verify` and the Windows clean-tree step run as on every main push.

Any doubt runs every gate: an API, git, download or archive error, no match, a matched run that failed
or did not succeed in a required job, a missing, duplicated, expired or content-less requested artifact, a missing
or failed aislop run, or an empty token. The step has `continue-on-error: true`, so a crash also leaves
its `run_id` output empty. Pull requests, merge-train pushes, nightly runs and manual dispatches never
call it. The step log names the reused run and commit, or says why nothing was reused.

All three test jobs initialize the submodule and use shared native, restore, build and
test recipes. Release and preview builds also use `bash ci/gates.sh native`.
The `ci.yml` screenshot step uses the wrapper's Release default.

- **Windows toolchain:** `windows-latest` is a host-mode runner; the .NET SDK is provisioned on the host, so Windows jobs in `ci.yml`, `preview.yml` and `release.yml` carry no `actions/setup-dotnet` step under the runner provisioning policy (setup actions are permitted only in Linux containers).
- **Any-OS jobs:** `test-core`, `report-guard`, `ci-complete` and the aislop gate can land on a Linux container or a Windows host. Their steps use `shell: bash`, call `python3` on Linux and `python` on Windows, and gate OS-specific steps on `runner.os`. The fleet's Linux runners serve `platform-agnostic`, `platform-agnostic-light`, `linux-light` and `ubuntu-latest` from one job image, so the baked .NET SDK, cmake, ninja, g++ and the mounted NuGet cache are the same under each label. `report-guard` and `ci-complete` run `ci/pull_request_checks.py`.
- **Release identity:** the release workflow reads `CI_GITEA_TOKEN` for repository releases/assets. Provision a write collaborator and a repository-scoped token. Rotate by replacing the repository Actions secret, not by editing code.
- **GitHub release mirror:** after a tag push creates the Gitea release and uploads all assets, `release.yml` creates the matching GitHub release and uploads the same zip files. The mirror is deliberately skipped by PR publish-smoke runs. PR smoke runs create a draft Gitea release (which produces no Git tag), upload the staged zip assets, and run an `always()` cleanup step that deletes the draft release (accepting HTTP 204 or already-absent 404), verifies HTTP 404 absence for the release ID, `/releases/tags/{tag}` and `/tags/{tag}`, and fails on remaining resources or unexpected HTTP/transport errors. A mirror failure fails the release job loudly; the Gitea release may already exist, so repair or remove the partial releases before rerunning the tag workflow.
- **GitHub mirror secret:** store a GitHub PAT with `repo` scope for the configured mirror repository as `GITHUB_RELEASE_TOKEN`. The workflow validates that credential before creating the Gitea release, so a missing or revoked token fails without leaving a Gitea-only release. Before first release, use a throwaway branch/version/tag to verify both prerelease pages and assets, then remove the test releases/tag.
- **Branch protection:** require `CI / Test (core) (pull_request)`, `CI / Test (Linux) (pull_request)`, `CI / Test (Windows) (pull_request)` and `aislop / quality-gate (pull_request)`, one approval, and restricted force-pushes. Configure only after the checks first run successfully. Protection is an operator setting, not a workflow declaration.
- **Deliberate non-goals:** no binary signing, no MAUI, and no macOS job on pull requests.

### macOS tests

`.gitea/workflows/macos-tests.yml` runs `Test (macOS)` on `macos-latest`: the managed build, then every test with
coverage, through `ci/gates.sh`. It uploads `test-results-macos` and posts the advisory `pr-crew/coverage-macos`;
macOS has no tracked threshold, so `ci/gates.sh coverage-gate` fails there. It runs nightly (12:17 UTC, also skipped
while `NIGHTLY_CI` is `off`) and by `workflow_dispatch`, only while the repository Actions variable `MACOS_CI` is `on`.
It has no pull request or push trigger, because branch protection requires every reported status and an offline Mac
would then block every pull request. For the same reason `.pr-crew.toml` does not map it. `ci/test_macos_workflow.py`
pins the triggers, the switch and the steps.

The job runs directly on the Mac as the runner's user, with a throwaway home. Before setting `MACOS_CI`, provision:

- a runner with the label `macos-latest`, and `node` on its service PATH for the checkout and upload actions;
- the .NET 10 SDK in that user's `~/.dotnet` (the workflow adds it to PATH);
- a warm `~/.nuget/packages`, by running `./init.sh --build` once as that user; the locked restore otherwise
  downloads what is missing.

It needs neither PowerShell nor a newer Python: it runs no contract tests, and the coverage post works with Apple's
Python 3.9.

### Coverage

CI collects advisory coverage on pull requests and merge-train pushes, skips instrumentation on main pushes, and enforces tracked line thresholds on nightly and manual runs.

- On pull requests and merge-train pushes only `Test (core)` collects Cobertura. It posts an advisory `pr-crew/coverage` that is always success and names the operating system that ran it (`N% line coverage (Linux)`, or `coverage unavailable (Linux): <cause>` for an unreadable report), with the line and branch table in the job summary; nothing fails on a figure. The figure covers the core tests, so it is lower than the nightly's and moves a little with the runner's operating system. The satellites collect and post nothing there: a slice of the suite has no meaningful percentage.
- Main pushes run the suite without coverage instrumentation (`CI_COLLECT_COVERAGE=false` for `ci/gates.sh test`), post no coverage status and upload no Cobertura.
- The nightly run (04:53 UTC) and manual `workflow_dispatch` runs measure coverage and fail below the tracked line threshold of each platform through `ci/gates.sh coverage-gate`; their `pr-crew/coverage` (Linux) and `pr-crew/coverage-windows` (Windows, via `--context`) statuses are posted as measurements, `error` when unreadable.
- This reflects owner ruling 2026-12-07 on [issue 829](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/829#issuecomment-212295), following MFTLib's arrangement ([MFTLib issue 1292](https://gitea.fleet.sticktoitive.net/schoen/MFTLib/issues/1292)), replacing the 2026-11-08 ruling that gated every run on both platforms ([issue 531 record](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/531#issuecomment-166167)).
- **Tracked thresholds:** `ci/coverage-thresholds.json` holds one line threshold per measurement (`linux`, `windows`), each starting at 90 percent, the previous gate value. Measured at the ruling (the `pr-crew/coverage` statuses on main commit `669af94d`): Linux 92.95 percent, Windows 90.87 percent. To ratchet one up, raise its number in that file in a pull request after the nightly has measured above it; `ci/test_post_coverage_status.py` pins the file's shape. A missing or unreadable report fails the nightly gate and the error names the searched glob.
- **Decrease comment:** after a nightly generates `TEST-REPORT.md`, the `Report any coverage decrease` step compares it with the report main carries (the previous nightly's) using `ci/coverage_decrease.py`. Any decrease in a platform's managed line or branch coverage, with no tolerance, is filed as the open issue "Nightly coverage decreased" or added to it as a comment (closed by hand). A decrease is advisory; a delivery failure stops publication so the previous report stays as the baseline. The step uses the job's `github.token`.
- **Collector note:** the test gate extends vstest's testhost shutdown wait so Coverlet hits flushed at process exit are not cut short ([coverage collection](testing.md#coverage-collection)). This mitigates a possible mechanism, not a verified repair for the collector incident: issue 531 remains open with its historical cause unknown, and an in-process flush failure would not be addressed by this timeout. Whole-assembly GitWizardUI coverage includes Avalonia glue. The Cobertura XML is uploaded as `coverage-cobertura-core` by the core, and by the nightly as `coverage-cobertura` (Linux) and `coverage-cobertura-windows`; the report publisher reads the nightly's two.
- **Slow tests:** pull requests, main pushes and merge-train pushes run the fast selection (`ci/gates.sh test` filters `Category!=Slow`); the nightly run and manual dispatches set `CI_TEST_SELECTION=full` to include the `Slow` category ([fast and slow tests](testing.md#fast-and-slow-tests)). Owner ruling 2026-12-07 on [issue 900](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/900), after file-wizard issue 1134. `publish-report` runs from the nightly or a manual dispatch on main, so `TEST-REPORT.md` carries the full non-admin selection's totals. Local preflight runs the fast selection by default; `CI_TEST_SELECTION=full bash tools/ci-preflight.sh --all` runs the full non-admin selection. The shared test gate always excludes `RequiresAdmin`. This repository has no dump-file tests (they live in MFTLib's suite).

### Generated test summary

`CI / CI complete (pull_request)` is the last job of every pull request run. It `needs` every other job of the
workflow, runs under `always()`, and fails unless each needed job ended `success` or `skipped`. Main-only jobs
(`init-verify`, `publish-report`) are skipped on pull requests, and a trailing `skipped` status does not make Gitea
re-check a scheduled auto-merge (`merge_when_checks_succeed`); the final job's success does. It checks out the repository without submodules and runs
`ci/pull_request_checks.py ci-complete` over the job results. `ci/test_ci_complete_job.py` parses the workflow YAML and fails when a job is missing from its `needs`.

`CI / report-guard` runs `ci/pull_request_checks.py report-guard` on every pull request and rejects any PR diff
(from the merge base) touching `TEST-REPORT.md`, including additions and deletions. The report is generated on main
by CI, never edited in a PR or written by local coverage scripts.

The `CI` workflow also runs nightly at 04:53 UTC, and `workflow_dispatch` runs the same jobs by hand.
`publish-report` runs on `ubuntu-latest` only for scheduled main runs with `NIGHTLY_CI`
enabled and dispatches on main: the report carries coverage, which main pushes do not measure,
so main pushes do not publish it. A readable below-threshold measurement can still trigger a decrease
notification if only the coverage gate failed. This leaves the run red and does not replace the report.
Committing the report requires `test-linux` to succeed and `test-windows` to succeed or be skipped.
The shared early-exit check in `ci/checkout.py pin-only` skips the .NET tests
and publication for report-only pushes, preventing a bot publication loop without
workflow-level path filters. Nightly runs collect fresh results even when main has
not changed.

The publisher downloads the current run's `test-results-linux` and `coverage-cobertura`
artifacts with the pinned `ChristopherHX/gitea-download-artifact` action, paired with
the upload pin. It also downloads `test-results-windows` and `coverage-cobertura-windows` when Windows was not skipped.
Required artifacts must contain exactly one matching file each. If Windows was skipped,
the report says Windows CI did not run. The publisher runs `scripts/generate_test_report.py`
with Python 3.11 or newer. The summary stays below 4096 UTF-8 bytes: per-project TRX Counters totals, passed, failed and
skipped counts, managed Cobertura line and branch coverage, source commit and workflow
run id as plain text (no host links), and the run's creation timestamp. Skipped counts
come from the per-result NotExecuted outcomes, because the producer leaves the Counters
notExecuted attribute at zero. Full TRX and coverage output remain CI artifacts. Identical
inputs produce identical bytes.

Publication uses `CI_REPORT_TOKEN` (the `test-report-bot` account, a write collaborator
scoped to `write:repository`, the only bot allowed to push to `main`) and commits as
`test-report-bot` with `chore: regenerate TEST-REPORT.md from <run id>`. An identical file is not committed.
The report records the tested SHA, even if its commit lands on a newer fetched main tip.
A run whose creation time predates the report on that tip skips both notification and publication.
A concurrent main update makes the ordinary non-force push fail safely.

Run the offline fixtures with `python3 scripts/generate_test_report.py` or through the
`contracts` gate. To generate a local sample, supply `--windows-trx` (or `--windows-skipped`),
`--linux-trx`, `--linux-cobertura`, `--commit`, `--run-id`, `--generated-at`, and an
ignored `--output-path`. Do not generate the root report locally.

### Release credential provisioning

Provision a dedicated Gitea `ci-bot` identity for the `CI_GITEA_TOKEN` secret:

```bash
sudo -u git gitea admin user create --username ci-bot --email ci-bot@llamabox.internal --random-password --must-change-password=false
sudo -u git gitea admin user generate-access-token --username ci-bot --token-name git-wizard-ci --scopes write:repository --raw
```

Add `ci-bot` as a **Write** collaborator on `schoen/git-wizard` (needed to create releases + upload assets). `write:repository` is the only scope required.
Store its PAT as the repository Actions secret `CI_GITEA_TOKEN`; rotate by
generating a replacement and updating that secret. Provisioning is an operator
action, not a build step or a claim that the checkout records live account state.

### Preview builds

`/preview` on a git-wizard PR (pr-crew comment command or the ops-dashboard button) builds and runs that PR's `GitWizardUI` on the platform you ask for. Default platform is **windows**; `/preview linux` selects the Linux executor. Enrollment in pr-crew's `[preview]` configuration is an operator step, not repository code.

- **Windows** (`.gitea/workflows/preview.yml`, dispatched on `windows-latest`): shared native/managed build -> self-contained `win-x64` publish -> zip -> generic package-registry upload using `PREVIEW_REGISTRY_TOKEN`. The registry token needs package scope; `CI_GITEA_TOKEN` is for repository release assets. The upload is existence-guarded so a re-dispatch for the same SHA is a no-op.
- **Linux** (`.preview/up`, run by pr-crew in a detached PR-head worktree): shared native/managed build -> self-contained `linux-x64` publish -> zip -> registry upload. The provider prefers the operator's package-scoped token file, otherwise `PREVIEW_GITEA_TOKEN`. If a live graphical session exists it launches through XWayland: GitWizardUI uses Avalonia 11.2's X11 backend, so retain `DISPLAY` (`kind: "app"`, PID in `$PREVIEW_PID_FILE`); otherwise it posts artifact links only (`kind: "artifact"`). `.preview/down` kills the launched process.
- **Run a published artifact yourself:** `scripts/run-preview.ps1 [<PR#>]` (Windows) or `scripts/run-preview.sh [<PR#>]` (Linux). No arg fetches the newest git-wizard preview package; both download the current-OS zip from the registry, unzip to a temp dir, and launch `GitWizardUI`. Set `GITEA_BASE_URL` to the Gitea origin; set `GITEA_TOKEN` if anonymous registry reads are refused.
- **Agent rules:** Windows preview uses `PREVIEW_REGISTRY_TOKEN`. Enrollment is an operator step. Keep no-display artifact fallback and DISPLAY for XWayland; run-preview scripts launch artifacts. Do not edit live deployment configuration from this checkout.

## Release checklist

1. Update the single `<Version>` in `Directory.Build.props`. The desktop inherits
   it; the CLI reads the generated assembly informational version, without its
   source-revision suffix. `AgentInstructionsTests` checks both against the property.
2. Update the screenshot using [local capture or CI](testing.md#screenshots).
3. Commit and push intended version/screenshot changes.
4. Run full validation on the release commit before tagging (with `WINDOWS_CI`
   and `LINUX_CI` not `off`, so both Linux and Windows run), confirm both manual runs are green,
   and record both run links in the attended release checklist
   ([issue 143](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/143)):
   - (a) Manually dispatch (`workflow_dispatch`) `.gitea/workflows/aislop.yml` on
     the release commit and verify the job log/report shows no `skippedByRequest`
     and `jb inspectcode` status `ran` (so the release never rests on PR runs that
     skip InspectCode).
   - (b) Manually dispatch (`workflow_dispatch`) `.gitea/workflows/ci.yml` on the
     release commit and verify both Linux and Windows succeed (`workflow_dispatch`
      runs the full non-admin selection, `CI_TEST_SELECTION=full`, including
      `Slow` tests, full contracts with `CONTRACT_SCOPE=all`, and the tracked coverage
     gate; note that a dispatch on `main` also runs `publish-report` and may
     commit an updated `TEST-REPORT.md` on top of the release commit - tag the
     validated release commit).
5. Tag `v<Version>` and push the tag to the canonical release remote.
6. Verify the release workflow and both forge release pages. Release validates the
   tag against the evaluated MSBuild Version on both publication hosts.

The release attaches `git-wizard-{ver}-{rid}.zip` and
`GitWizardUI-{ver}-{rid}.zip` for `win-x64`, `linux-x64`, and `osx-x64`.
The macOS artifact is managed-only: MFTLib has no macOS native library.
Manual workflow versions and PR smoke filenames are separate from tag validation.

While the repository variable `WINDOWS_CI` is `off` (no Windows runner), Windows jobs
skip, and so do `publish-windows` and `release`. Hold `v*` release tags until Windows CI
is back. If a tag was already pushed during the waiver, its release was skipped: after
deleting `WINDOWS_CI`, rerun the full workflow for that tag. Running Windows CI on
`main` does not replay the tag.

## Verification sources

`tools/ci-preflight.sh` / `ci/preflight.py` implement host selection, aggregation,
stamp publication and skip reporting; `ci/test_preflight.py` tests those paths, `ci/test_aislop_gate.py` tests
`ci/aislop-gate.sh`, and `ci/test_windows_native_gate.py` tests the Windows native gate; all three share the scratch-directory
fixture in `ci/preflight_scratch.py`.
Shell contracts that shadow `git`, `dotnet`, `npx` or `curl` with scripts install them through
`ci/fake_executables.py` (`ci/test_fake_executables.py` tests it): LF scripts, bash must resolve every
fake name into the fake directory first or the test fails, and git discovery stops at the scratch
directory so a real git can never adopt the enclosing checkout and reach its remote.
`ci/test_ci_complete_job.py` owns the final-job `needs` inventory, `ci/test_ci_job_routing.py` the core and satellite
events, scopes, switches and labels (`ci/workflow_expressions.py` evaluates the workflow conditions), and
`ci/test_pull_request_checks.py` the behavior of `ci/pull_request_checks.py`. `ci/checkout.py` / `ci/test_checkout.py` own conservative pin detection and
clean/status failures. `ci/init.py` / `ci/test_init.py` own the post-clean restore and build recipe behind `init.ps1`, `init.sh` and `init.bat`. `ci/verified_tree.py` / `ci/test_verified_tree.py` own the
verified-tree reuse rule and its fail-open cases. Analyzer settings are in `Directory.Build.props` and
`.editorconfig`; `.aislop/config.yml`, `.aislop/fork-commit` and
`ci/aislop-gate.sh` define the scanner gate. Release secrets, mirror order,
tag validation, PR smoke cleanup and artifact names are in `.gitea/workflows/release.yml`
(`ci/test_release_cleanup.py` tests the PR smoke cleanup contract);
preview auth and launch behavior are in `.gitea/workflows/preview.yml`,
`.preview/up`, `.preview/down` and `scripts/run-preview.*`.
