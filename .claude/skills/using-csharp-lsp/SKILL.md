---
name: using-csharp-lsp
description: Use when working on C# in a .NET or Unity project and you need a symbol's type, definition, references or declaration, or compiler errors for a file without a full build. Also when Claude Code's LSP tool returns nothing for C#. Drives the lsp-client command line.
---
<!-- markdownlint-disable MD013 -->

# using-csharp-lsp

`lsp-client` answers C# questions from a warm Roslyn server. Use it instead of the built-in LSP tool, which returns empty results for C#, and before grep when you need the real symbol rather than matching text.

Loading a project runs MSBuild evaluation and Roslyn design-time builds with the user's privileges, plus a package restore everywhere except legacy Unity-generated projects, so use it only in checkouts the owner trusts to build. The optional edit hook (`lsp-client hook`) does this automatically after each C# edit, so it goes only in local project settings the owner approved, never user-wide.

## Commands

Run from anywhere; paths may be relative.

```bash
lsp-client hover src/App/Service.cs IDeserializer      # type or signature, NuGet types included
lsp-client definition src/App/Service.cs IDeserializer # may point at a decompiled file you can read and query
lsp-client references src/App/Service.cs Service       # every use in this checkout
lsp-client symbols Service                             # declarations below the current directory
lsp-client diagnostics src/App/Service.cs              # compiler errors and warnings for one file
```

- `SYMBOL` must appear in `FILE`. Add `--line N` when the same name means different things in one file, or use `--line N --column M`.
- Lines and columns are one-based; columns in both arguments and results count UTF-16 code units.
- Know only the name? Start with `symbols NAME [DIRECTORY]`, then use the file it prints.
- `references` before renaming or changing a signature; `diagnostics` on each file you changed after it.

## Unity projects

Inside a Unity project (the directory holding `ProjectSettings/ProjectVersion.txt`) answers come from the solution and project files Unity generates there. The whole Unity project is one server, submodules under `Assets/` included.

Those files list every script, so they go stale when scripts are added, moved or deleted outside the Editor. Regenerate them with:

```bash
lsp-client unity-sync [PATH]   # boots the Editor in batch mode; run it in the background
```

- Run it when there is no solution (`unity_no_solution`), after you add, move or delete a script, and when a file is `not_in_project`.
- Until you do, files that use a new script's types show false CS0246 and CS0103 errors. Sync before trusting those two codes.
- The project must be closed in the Editor. If the owner has the Editor open, ask them to use Preferences > External Tools > Regenerate project files instead.
- The scripts must compile before you sync. Fix the errors `diagnostics` reports in the files you changed first, other than CS0246 and CS0103 for scripts not synced yet. A sync that fails can leave `Temp/UnityLockfile` behind, and nothing deletes it: every later sync is then refused with `unity_project_open` until the owner agrees to remove the file.
- It takes under a minute with an imported `Library/` and many minutes without one.
- Unity can change tracked files while it opens the project (`Packages/manifest.json`, `Packages/packages-lock.json`, settings). Check `git status` afterwards and do not commit changes you did not intend.
- Editors outside the Unity Hub's install locations: pass `--editor PATH` or set `LSP_CLIENT_UNITY_EDITOR`, to the Unity executable or to a directory with one folder per version. Never point it at another version's executable: that upgrades the project.
- Nothing runs it for you: no other command and no hook.

Queries write MSBuild caches to `obj/` in the Unity project root. Unity's standard `.gitignore` covers it; in a repository without that line, leave `obj/` untracked and do not commit it.

## Reading the outcome

An empty answer is never how a failure looks. Exit 0 means the answer is complete unless a `warning:` line says otherwise; `no compiler errors or warnings` is a real clean result for that file.

| Printed kind | What to do |
| --- | --- |
| `still_loading`, `timeout` (exit 3) | Run the same command again; a request overlapping a Unity solution change may need to wait for the previous request to finish |
| `not_found` | The project loaded; the symbol is not there. Check the name or the line |
| `sdk_unavailable` | `global.json` pins an SDK that is not installed. Tell the owner; do not edit the pin |
| `restore_failed` | Packages could not be restored. Run the repository's own restore, then retry after a minute |
| `project_load_failed` | The project file is broken; the message has the MSBuild error |
| `not_in_project` | No project compiles this file. In a Unity project, run `unity-sync` |
| `unity_no_solution` | Unity has not generated its project files. Run `unity-sync` |
| `unity_editor_missing` | The Editor version the project files reference is not installed. Tell the owner the version; if it is installed elsewhere, run `unity-sync` with `--editor` |
| `unity_project_open` | `Temp/UnityLockfile` exists, so the Editor has the project open, it crashed, or an earlier `unity-sync` failed. Ask the owner to regenerate there or close it; after a failed sync, say so and ask whether the file can go. Never delete the lock file without asking: that can throw the owner out of an open Editor |
| `unity_no_ide_package` | The project has neither `com.unity.ide.rider` nor `com.unity.ide.visualstudio`. Ask the owner before adding one |
| `unity_sync_failed` | Read the log tail it prints; scripts that do not compile are the usual cause |
| `server_missing` | `dotnet tool install -g roslyn-language-server --prerelease` |
| `daemon_unreachable`, repeated `server_crashed` | `lsp-client stop`, then retry once |

A `warning:` that the Unity project files look stale or moved means some referenced assemblies are missing, so their types read as unknown. Run `unity-sync`.

## Limits

- `diagnostics` covers one file. A change can break others, so build before you call the work done (in Unity, let the Editor compile).
- Submodules and nested worktrees are separate checkouts, except inside a Unity project; `references` does not cross into them.
- In a Unity project only assemblies Unity generated projects for are covered: not player-only assemblies, `~` directories, or other .NET projects kept inside it. A search from above a Unity project does not reach into it: name its directory.
- A file created moments ago by another tool can be missing from other files' results for about a second.
- `lsp-client status` lists servers, loaded projects and load failures.
