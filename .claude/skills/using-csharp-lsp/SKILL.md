---
name: using-csharp-lsp
description: Use when working on C# in a .NET project (.csproj, .sln or .slnx, not Unity) and you need a symbol's type, definition, references or declaration, or compiler errors for a file without a full build. Also when Claude Code's LSP tool returns nothing for C#. Drives the lsp-client command line.
---
<!-- markdownlint-disable MD013 -->

# using-csharp-lsp

`lsp-client` answers C# questions from a warm Roslyn server. Use it instead of the built-in LSP tool, which returns empty results for C#, and before grep when you need the real symbol rather than matching text.

Loading a project runs MSBuild evaluation, package restore and Roslyn design-time builds with the user's privileges, so use it only in checkouts the owner trusts to build. The optional edit hook (`lsp-client hook`) does this automatically after each C# edit, so it goes only in local project settings the owner approved, never user-wide.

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

## Reading the outcome

An empty answer is never how a failure looks. Exit 0 means the answer is complete unless a `warning:` line says otherwise; `no compiler errors or warnings` is a real clean result for that file.

| Printed kind | What to do |
| --- | --- |
| `still_loading`, `timeout` (exit 3) | Run the same command again; loading continues in the background |
| `not_found` | The project loaded; the symbol is not there. Check the name or the line |
| `sdk_unavailable` | `global.json` pins an SDK that is not installed. Tell the owner; do not edit the pin |
| `restore_failed` | Packages could not be restored. Run the repository's own restore, then retry after a minute |
| `project_load_failed` | The project file is broken; the message has the MSBuild error |
| `not_in_project` | No project compiles this file |
| `unity_project` | Not supported. Use Unity's compiler for errors and grep for navigation |
| `server_missing` | `dotnet tool install -g roslyn-language-server --prerelease` |
| `daemon_unreachable`, repeated `server_crashed` | `lsp-client stop`, then retry once |

## Limits

- `diagnostics` covers one file. A change can break others, so build before you call the work done.
- Submodules and nested worktrees are separate checkouts; `references` does not cross into them.
- A file created moments ago by another tool can be missing from other files' results for about a second.
- `lsp-client status` lists servers, loaded projects and load failures.
