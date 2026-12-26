# Checkout maintenance

`git clean -ffxd` must always be safe to run. It is the check that this checkout still matches a fresh clone, so it is run before starting new work, and it must never be the thing that loses something.

That safety comes from an invariant, not from a wrapper: **nothing unrecoverable lives in the working tree.** Every file here is either tracked and pushed, or reproducible by re-running a tool. There is no exclude list, because an exclude list would leave the tree unequal to a fresh clone and defeat the reason for cleaning.

Anything that fails that test belongs somewhere else. If a file is worth keeping, track it and push it; if it is only worth keeping on one machine, keep it outside the working tree. Do not add a file to this repository that is neither.

Git offers no way to protect a file from `git clean`. Aliases cannot shadow built-in commands, there is no `pre-clean` hook, and `-x` overrides `.git/info/exclude`. Only tracked files and files outside the tree are safe, which is why the invariant above is the whole mechanism.

What a clean removes and how each comes back:

| Removed | Restored by |
| --- | --- |
| `bin/`, `obj/`, `Debug/`, `.vs/`, `TestResults/` | rebuild / re-run the test suite |
| `.claude/scripts/` scan output and tool caches (`.pi-subagents/`, `.ruff_cache/`, `.superpowers/`) | re-run the corresponding tool |
| `.claude/settings.local.json` | re-granted as needed; broad grants live in the user-scope settings |
| `.claude/AISLOP.md`, `.claude/CLAUDE.md` | `aislop hook install claude --project` |
| `external/MFTLib/` (submodule contents) | `git submodule update --init --recursive`, or `init.ps1`/`init.sh` below |

`.claude/AISLOP.md` and `.claude/CLAUDE.md` are generated boilerplate the aislop installer writes into a sentinel-fenced block, which is why they are not tracked. They do not restore themselves - nothing rewrites them until that command is run, so run it after a clean. It is also how to refresh them after an aislop upgrade.

## Getting back to work after a clean

`init.ps1` (Windows) and `init.sh` (Linux and macOS) at the repository root are thin launchers for `ci/init.py`, which does the things a clean does not undo by itself - the `external/MFTLib` submodule checkout, the NuGet restore, and the generated agent files - and reports any prerequisite it cannot install for you:

```powershell
git clean -ffxd && .\init.ps1
git clean -ffxd && .\init.ps1 -Build
```

From `cmd.exe`, use `init.bat`, which forwards to the same script:

```bat
git clean -ffxd && .\init.bat
git clean -ffxd && .\init.bat -Build
```

Keep the `.\` prefix. On machines with `NoDefaultCurrentDirectoryInExePath=1`,
cmd does not search the working directory for a bare executable name.

```bash
git clean -ffxd && ./init.sh
git clean -ffxd && ./init.sh --build
```

Both are idempotent, so they are safe to run at any time, not only after a clean.

CI verifies this post-clean path in `.gitea/workflows/ci.yml`: `test-windows` runs a main-push-only clean/status assertion after tests to catch any stray tracked-file modifications before discarding that checkout, while the dedicated `init-verify` job runs the full post-clean cycle (`git clean -ffxd`, `init.ps1` twice, `init.bat`, `init.ps1 -Build`, then a clean-tree check). That job runs only on pushes to `main` (the merge), never on pull requests, and not for a pin-only push; it is gated by a job-level `if:` rather than workflow-level `paths`, and no branch-protection check depends on it. A pull request that breaks the clean-tree invariant is therefore caught one merge later; run the commands above locally when changing `init.*`, the submodule wiring, or build inputs.

The recipe is one Python implementation, `ci/init.py`, so the platforms cannot drift; the launchers only find Python 3.10 or newer and forward their arguments (`-Build` becomes `--build`). `--build` runs `bash ci/gates.sh native` then `bash ci/gates.sh build`, the recipes CI runs, so init builds with the same flags and the same MSBuild discovery (`ci/windows-gates.ps1`, which stays PowerShell because Visual Studio discovery exists on Windows only). `ci/test_init.py` covers the recipe with every command stubbed.

Prerequisites checked but not installed: Python 3.10 or newer (the launchers check it), the .NET SDK and aislop everywhere; Linux also cmake, ninja and g++. macOS needs no native toolchain, because `ci/gates.sh native` builds only the managed MFTLib assemblies there. On Windows it also reports Visual Studio with the MSVC C++ workload (through `ci/windows-gates.ps1 msbuild`, the discovery the native gate uses); a missing one is listed but only `--build` needs it. `--build` additionally needs bash, and on Windows pwsh. On Windows bash comes from PATH first (never the System32 WSL launcher), then from the Git for Windows install that holds the `git` on PATH (`<root>\bin\bash.exe`), so the default Git PATH that carries only `Git\cmd` works; a failure names every location searched.

## Sources

Restore is implemented in `ci/init.py`, reached through the launchers `init.ps1`, `init.sh` and
`init.bat` (which forwards to `init.ps1`); shared clean/status verification is `ci/checkout.py clean`, invoked by
the main-only Windows steps in `.gitea/workflows/ci.yml`.
