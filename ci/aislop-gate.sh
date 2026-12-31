#!/usr/bin/env bash
# Use exactly the workflow pin, never whichever aislop happens to be installed.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
commit=$(tr -d '[:space:]' < .aislop/fork-commit)
if [[ ! "$commit" =~ ^[0-9a-f]{40}$ ]]; then
    echo 'Invalid .aislop/fork-commit' >&2
    exit 1
fi
if [[ "${1:-}" == validate-pin ]]; then
    exit 0
fi
state=${LOCALAPPDATA:-${XDG_STATE_HOME:-$HOME/.local/state}}
directory=${AISLOP_TOOL_DIRECTORY:-${RUNNER_TEMP:+$RUNNER_TEMP/aislop}}
directory=${directory:-$state/git-wizard/aislop}
receipt="$directory/.git/build-receipt"
abs_path() {
    local p=$1 d b
    if [[ "$p" == /* || "$p" =~ ^[A-Za-z]:[/\\] ]]; then printf '%s\n' "$p"; return 0; fi
    d=$(dirname "$p"); b=$(basename "$p"); mkdir -p "$d"
    printf '%s/%s\n' "$(cd "$d" && pwd -P)" "$b"
}
walk_gitlinks() {
    local mode_op=$1 src=$2 dst=$3 expected_sha=$4 entry mode rest sha sub_path sub_dir actual_sha
    if [[ "$mode_op" == materialize ]]; then
        mkdir -p "$dst"
        run_step git -C "$dst" -c init.templateDir= init -q || return 1
        run_step env GIT_ALLOW_PROTOCOL=file git -C "$dst" -c protocol.file.allow=always fetch -q --no-tags --depth=1 "$src" "$expected_sha" || return 1
        run_step git -C "$dst" checkout -q --detach FETCH_HEAD || return 1
        actual_sha=$(git -C "$dst" rev-parse --verify 'HEAD^{commit}') || return 1
        [[ "$actual_sha" == "$expected_sha" ]] || return 1
    fi
    while IFS= read -r -d '' entry; do
        mode=${entry%% *}; [[ "$mode" == 160000 ]] || continue
        rest=${entry#* }; rest=${rest#* }; sha=${rest%%$'\t'*}; sub_path=${entry#*$'\t'}
        sub_dir="$src/$sub_path"
        if [[ "$mode_op" == verify ]]; then
            if [[ -L "$sub_dir" || ! -e "$sub_dir/.git" ]]; then
                echo "stable-full: submodule missing or symlink: $sub_path" >&2; return 1
            fi
            actual_sha=$(git -C "$sub_dir" rev-parse --verify 'HEAD^{commit}') || return 1
            if [[ "$actual_sha" != "$sha" ]]; then
                echo "stable-full: submodule mismatch at $sub_path: expected $sha, got $actual_sha" >&2; return 1
            fi
        fi
        walk_gitlinks "$mode_op" "$sub_dir" "${dst:+$dst/$sub_path}" "$sha" || return 1
    done < <(git -C "$src" ls-tree -r -z "$expected_sha")
}
validate_pilot_root() {
    local pilot=$1 src=$2
    if command -v cygpath > /dev/null 2>&1; then pilot=$(cygpath -m "$pilot"); src=$(cygpath -m "$src"); fi
    PILOT_ROOT_ARG=$pilot SOURCE_ROOT_ARG=$src node -e '
const fs = require("node:fs"), path = require("node:path");
const pilot = process.env.PILOT_ROOT_ARG || "", src = process.env.SOURCE_ROOT_ARG || "";
const isAbs = (p) => path.isAbsolute(p) && (process.platform !== "win32" || path.parse(p).root.length > 1);
if (!isAbs(pilot) || !isAbs(src) || path.resolve(pilot) === path.parse(path.resolve(pilot)).root) process.exit(1);
const checkDir = (p) => {
  let st; try { st = fs.lstatSync(p); } catch (e) { if (e.code === "ENOENT") return false; process.exit(1); }
  if (st.isSymbolicLink() || !st.isDirectory()) process.exit(1);
  return true;
};
if (!checkDir(pilot)) fs.mkdirSync(pilot, { recursive: true });
const realPilot = fs.realpathSync.native(pilot), realSrc = fs.realpathSync.native(src);
const norm = (p) => (process.platform === "win32" ? p.toLowerCase() : p);
const inside = (a, b) => { const r = path.relative(norm(a), norm(b)); return r === "" || (!r.startsWith("..") && !path.isAbsolute(r)); };
if (inside(realSrc, realPilot) || inside(realPilot, realSrc)) process.exit(1);
for (const name of ["w", "jb", "w.lock"]) {
  const child = path.join(realPilot, name);
  if (checkDir(child) && norm(fs.realpathSync.native(child)) !== norm(child)) process.exit(1);
}
process.stdout.write(realPilot.replace(/\\/g, "/") + "\n");'
}
run_step() {
    local rc=0
    "$@" &
    active_child_pid=$!
    wait "$active_child_pid" || rc=$?
    active_child_pid=
    case "$rc" in 129|130|131|137|143) child_signal_exit=1 ;; esac
    return "$rc"
}
if [[ "${1:-}" == stable-full ]]; then
    # Non-waiting stable-checkout lease (issue 1414). On interruption the lock is left intact so
    # later jobs fall back safely; remove <pilot_root>/w.lock manually only after confirming no
    # git-wizard/msbuild/dotnet/jb workload is active.
    source_root=$PWD
    REPORT=$(abs_path "${REPORT:-${CI_RESULTS_DIRECTORY:-$source_root/artifacts}/aislop-report.json}")
    AISLOP_TOOL_DIRECTORY=$(abs_path "$directory")
    export REPORT AISLOP_TOOL_DIRECTORY
    export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 MSBUILDUSESERVER=0 UseSharedCompilation=false
    head_sha=$(git -C "$source_root" rev-parse --verify 'HEAD^{commit}')
    walk_gitlinks verify "$source_root" "" "$head_sha"
    lease_owned=0; lease_interrupted=0; child_signal_exit=0; active_child_pid=; lock_dir=
    trap 'if [[ "$lease_owned" == 1 && "$lease_interrupted" == 0 && "$child_signal_exit" == 0 ]]; then rm -rf "$lock_dir"; lease_owned=0; elif [[ "$lease_owned" == 1 ]]; then echo "stable-full: preserving lock $lock_dir after interruption; remove manually only after confirming no workload is active" >&2; fi' EXIT
    trap 'lease_interrupted=1; if [[ -n "$active_child_pid" ]]; then kill -TERM "$active_child_pid" 2>/dev/null || true; fi; exit 130' INT
    trap 'lease_interrupted=1; if [[ -n "$active_child_pid" ]]; then kill -TERM "$active_child_pid" 2>/dev/null || true; fi; exit 143' TERM
    trap 'lease_interrupted=1; if [[ -n "$active_child_pid" ]]; then kill -TERM "$active_child_pid" 2>/dev/null || true; fi; exit 129' HUP
    selected_tree=$source_root; use_stable=0; jb_cache_dir=; reason=
    if real_pilot=$(validate_pilot_root "${AISLOP_STABLE_ROOT:-$state/gw-aislop}" "$source_root"); then
        lock_dir="$real_pilot/w.lock"; work_dir="$real_pilot/w"; jb_cache_dir="$real_pilot/jb"
        if mkdir "$lock_dir" 2>/dev/null; then
            lease_owned=1
            printf 'pid=%s\nrun_id=%s\n' "$$" "${GITHUB_RUN_ID:-}" > "$lock_dir/owner"
            if [[ ! -L "$work_dir" ]] && run_step rm -rf "$work_dir" && walk_gitlinks materialize "$source_root" "$work_dir" "$head_sha"; then
                mkdir -p "$jb_cache_dir"
                selected_tree=$work_dir; use_stable=1; reason="acquired-lease"
            else
                if [[ "$lease_interrupted" != 0 || "$child_signal_exit" != 0 ]]; then exit 143; fi
                rm -rf "$lock_dir"; lease_owned=0; reason="materialize-failed"
            fi
        else
            reason="lock-busy"
        fi
    else
        reason="unsafe-pilot-root"
    fi
    if [[ "$use_stable" == 1 ]]; then
        echo "stable-full: mode=stable reason=$reason tree=$selected_tree jb_cache=$jb_cache_dir"
    else
        unset AISLOP_JB_CACHES_HOME
        echo "stable-full: mode=fallback reason=$reason tree=$selected_tree"
    fi
    cd "$selected_tree"
    run_step bash ci/gates.sh native
    case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) run_step pwsh -NoProfile -File ci/windows-gates.ps1 native -Configuration Debug ;; esac
    run_step bash ci/gates.sh restore
    run_step bash ci/aislop-gate.sh prepare
    if [[ "$use_stable" == 1 ]]; then
        run_step env AISLOP_TIER=full AISLOP_JB_CACHES_HOME="$jb_cache_dir" bash ci/aislop-gate.sh
    else
        run_step env -u AISLOP_JB_CACHES_HOME AISLOP_TIER=full bash ci/aislop-gate.sh
    fi
    exit 0
fi
if [[ "${1:-}" == prepare ]]; then
    rm -f "$receipt"
    if [[ ! -d "$directory/.git" ]]; then
        git clone https://gitea.fleet.sticktoitive.net/schoen/aislop.git "$directory"
    fi
    git -C "$directory" fetch origin "$commit"
    git -C "$directory" checkout "$commit"
    (
        cd "$directory"
        package_manager=$(node -p "require('./package.json').packageManager" | tr -d '\r')
        if [[ ! "$package_manager" =~ ^pnpm@[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
            echo "aislop fork package.json packageManager is missing or not pnpm@x.y.z: '$package_manager'" >&2
            exit 1
        fi
        # Asked from /, where no packageManager field can make pnpm report a version other than its own.
        if command -v pnpm > /dev/null &&
            [[ "$(cd / && pnpm --version | tr -d '\r')" == "${package_manager#pnpm@}" ]]; then
            pnpm install --frozen-lockfile
        else
            npx -y "$package_manager" install --frozen-lockfile
        fi
    )
    # The pinned package's prepare lifecycle builds dist during installation.
    test -f "$directory/dist/cli.js"
    printf '%s\n' "$commit" > "$receipt"
    exit 0
fi
tier=${AISLOP_TIER:-full}
case "$tier" in
    full) scan_args=() ;;
    pull-request) scan_args=(--skip-engine lint.csharp.jb) ;;
    *) echo "AISLOP_TIER must be full or pull-request, not $tier" >&2; exit 2 ;;
esac
if [[ ! -f "$directory/dist/cli.js" || ! -f "$receipt" ]] ||
    [[ "$(cat "$receipt")" != "$commit" ]] ||
    [[ "$(git -C "$directory" rev-parse HEAD)" != "$commit" ]]; then
    echo "Pinned aislop $commit is unavailable. Run: bash ci/aislop-gate.sh prepare" >&2
    echo 'Preparation needs network access; the gate never downloads tools implicitly.' >&2
    exit 1
fi
export REPORT=${REPORT:-${CI_RESULTS_DIRECTORY:-$PWD/artifacts}/aislop-report.json}
mkdir -p "$(dirname "$REPORT")"
# Child builds must not leave servers holding the runner's output pipes open.
export MSBUILDDISABLENODEREUSE=1
export DOTNET_CLI_USE_MSBUILD_SERVER=0
export MSBUILDUSESERVER=0
export UseSharedCompilation=false
if [[ "$tier" == pull-request ]]; then
    echo 'skipped by tier: lint.csharp.jb'
fi
node "$directory/dist/cli.js" ci . --json ${scan_args[@]+"${scan_args[@]}"} > "$REPORT" &
aislop_pid=$!
stop_sleeper() {
    if [[ -n "$sleeper_pid" ]]; then
        if kill "$sleeper_pid" 2>/dev/null; then :; fi
        if wait "$sleeper_pid" 2>/dev/null; then :; fi
    fi
}
(
    sleeper_pid=
    trap 'stop_sleeper; exit 0' TERM
    while kill -0 "$aislop_pid" 2>/dev/null; do
        echo "aislop scan in progress ($(date -u +%H:%M:%S))"
        sleep 60 &
        sleeper_pid=$!
        # Waiting asynchronously lets TERM reap the timer before this shell exits.
        if wait "$sleeper_pid"; then sleeper_pid=; else exit 0; fi
    done
) &
heartbeat_pid=$!
stop_heartbeat() {
    if kill "$heartbeat_pid" 2>/dev/null; then :; fi
    if wait "$heartbeat_pid" 2>/dev/null; then :; fi
}
trap stop_heartbeat EXIT
failure=0
wait "$aislop_pid" || failure=1
node ci/aislop-report-summary.js
node -e "const r=JSON.parse(require('fs').readFileSync(process.env.REPORT,'utf8')); const f=r.summary?.files??0; console.log('aislop score',r.score,'over',f,'files'); if(f<10){console.error('C# engine did not run');process.exit(1);}" || failure=1
if [[ "$failure" != 0 ]]; then
    node -e "const r=JSON.parse(require('fs').readFileSync(process.env.REPORT,'utf8')); for(const f of(r.diagnostics??[])) console.log([f.severity,f.rule,f.filePath+':'+(f.line??0),f.message].join(' | '));"
    # A perfect score can still exit 1 for a missing tool or engine failure; say which.
    fail_below=$(sed -n 's/^[[:space:]]*failBelow:[[:space:]]*\([0-9][0-9]*\).*/\1/p' .aislop/config.yml | head -n 1)
    node ci/aislop-report-summary.js --exit-reason "${fail_below:-100}"
fi
node ci/aislop-report-summary.js --verify-tier "$tier" || failure=1
# No explicit exit: ShellCheck 0.9.0 would then report stop_heartbeat, the EXIT trap, as unreachable.
[[ "$failure" == 0 ]]
