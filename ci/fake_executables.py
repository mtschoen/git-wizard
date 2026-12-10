"""Fake executables for the shell contract tests.

A contract that shadows git, dotnet, npx or curl with a script must know the script is what
runs. Without that, a host where the script is not found first (a CRLF shebang, a launcher that
rewrites PATH) silently runs the real tool, and a real git run inside a scratch directory that
holds an empty ``.git`` climbs into the enclosing checkout and reaches its real remote.
"""

import os
import subprocess
from pathlib import Path


def install(directory, scripts, *, bash, ceiling, base=None):
    """Write ``scripts`` into ``directory`` and return an environment that runs them first.

    Scripts get LF endings and the executable bit. The environment puts ``directory`` first on
    PATH, stops git's repository discovery at ``ceiling``, and denies git transports via an empty
    ``GIT_ALLOW_PROTOCOL``, so a real git can never fall back to a checkout above the scratch
    directory or reach a remote. Fails when bash resolves any script name to a different
    executable.
    """
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=True)
    for name, source in scripts.items():
        executable = directory / name
        executable.write_text(source, newline="\n")
        executable.chmod(0o755)
    environment = dict(os.environ if base is None else base)
    environment["PATH"] = f"{directory}{os.pathsep}{environment['PATH']}"
    environment["GIT_CEILING_DIRECTORIES"] = str(ceiling)
    environment["GIT_ALLOW_PROTOCOL"] = ""
    require_resolved(bash, environment, directory, tuple(scripts))
    return environment


def require_resolved(bash, environment, directory, names):
    """Raise AssertionError unless bash finds every name in ``directory`` before anything else."""
    directory = Path(directory)
    for name in names:
        expected = directory / name
        result = subprocess.run(
            [
                bash,
                "-c",
                'resolved=$(command -v -- "$1") || exit 1; printf "%s\\n" "$resolved"; [ -n "$resolved" ] && [ "$resolved" -ef "$2" ]',
                "resolve",
                name,
                str(expected),
            ],
            env=environment,
            capture_output=True,
            text=True,
            check=False,
        )
        if result.returncode:
            raise AssertionError(
                f"bash resolves {name!r} to {result.stdout.strip()!r}, not the fake in {directory}: "
                f"the contract would run the real tool. {result.stderr.strip()}"
            )
