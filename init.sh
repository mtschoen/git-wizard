#!/usr/bin/env bash
# init.sh - restore this checkout to a working state after `git clean -ffxd`.
#
# Entry point only: the recipe lives in ci/init.py, shared with init.ps1 and init.bat.
# Python 3.10 or newer is a prerequisite, checked here and never installed.
#
# Usage:
#   git clean -ffxd && ./init.sh
#   git clean -ffxd && ./init.sh --build    # also build MFTLib (native + managed) and the solution
#
# Safe to run at any time; every step is idempotent.

set -eu

for candidate in python3 python; do
    if command -v "$candidate" >/dev/null 2>&1 \
        && "$candidate" -c 'import sys; sys.exit(sys.version_info < (3, 10))' >/dev/null 2>&1; then
        exec "$candidate" "$(dirname "${BASH_SOURCE[0]}")/ci/init.py" "$@"
    fi
done
echo "Cannot continue without Python 3.10 or newer (python3 or python on PATH)." >&2
exit 1
