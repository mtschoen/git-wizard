"""Resolve POSIX bash from PATH or, on Windows, from the Git for Windows install, excluding launchers."""

import os
import sys
from collections.abc import Callable

_WINDOWS_LAUNCHER_DIRECTORY_NAMES = frozenset(
    {"system32", "syswow64", "sysnative", "windowsapps"}
)


def _is_windows_launcher_location(candidate: str) -> bool:
    parts = candidate.replace("\\", "/").lower().split("/")
    return any(part in _WINDOWS_LAUNCHER_DIRECTORY_NAMES for part in parts[:-1])


def _is_executable_file(candidate: str) -> bool:
    return os.path.isfile(candidate) and os.access(candidate, os.X_OK)


def git_for_windows_bash_candidate(git_executable: str) -> str | None:
    """Return the bash.exe launcher of the Git for Windows install holding git.

    Git for Windows installs git.exe in `<root>\\cmd`, `<root>\\bin` or
    `<root>\\mingw64\\bin`, with the bash launcher at `<root>\\bin\\bash.exe`.
    Derives one root from the matched layout and returns None for other layouts.
    """
    git_directory = os.path.dirname(os.path.abspath(git_executable))
    leaf = os.path.basename(git_directory).lower()
    parent = os.path.dirname(git_directory)
    if leaf == "bin" and os.path.basename(parent).lower() == "mingw64":
        root = os.path.dirname(parent)
    elif leaf in ("cmd", "bin"):
        root = parent
    else:
        return None
    return os.path.join(root, "bin", "bash.exe")


def _find_git_on_path(
    entries: list[str], is_executable: Callable[[str], bool]
) -> str | None:
    for entry in entries:
        candidate = os.path.abspath(os.path.join(entry, "git.exe"))
        if is_executable(candidate):
            return candidate
    return None


def resolve_bash(
    *,
    search_path: str | None = None,
    is_windows: bool | None = None,
    is_executable: Callable[[str], bool] = _is_executable_file,
) -> str:
    """Return absolute bash from PATH, never implicitly searching cwd.

    Relative entries become absolute at lookup time. Windows searches bash.exe
    and skips System32, SysWOW64, Sysnative and WindowsApps launcher locations.
    When Windows PATH has no bash, the Git for Windows install that holds the
    git.exe on PATH supplies `<root>\\bin\\bash.exe` (its default PATH carries
    only `cmd`). Failure names every PATH entry, including skipped launcher
    directories, and the Git for Windows location probed.
    """
    windows = sys.platform == "win32" if is_windows is None else is_windows
    raw_path = os.environ.get("PATH", "") if search_path is None else search_path
    entries = [entry for entry in raw_path.split(os.pathsep) if entry]
    executable_name = "bash.exe" if windows else "bash"
    for entry in entries:
        candidate = os.path.abspath(os.path.join(entry, executable_name))
        if windows and _is_windows_launcher_location(candidate):
            continue
        if is_executable(candidate):
            return candidate
    searched = ", ".join(entries) if entries else "(empty PATH)"
    message = f"no POSIX bash found; searched PATH entries: {searched}"
    if windows:
        git_executable = _find_git_on_path(entries, is_executable)
        if not git_executable:
            raise FileNotFoundError(
                f"{message}; git is not on PATH to locate Git for Windows"
            )
        candidate = git_for_windows_bash_candidate(git_executable)
        if candidate and is_executable(candidate):
            return candidate
        if candidate:
            message += (
                f"; searched Git for Windows location for {git_executable}: {candidate}"
            )
        else:
            message += f"; {git_executable} is not in a Git for Windows layout"
    raise FileNotFoundError(message)
