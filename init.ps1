<#
.SYNOPSIS
Restores this checkout to a working state after `git clean -ffxd`.

.DESCRIPTION
Entry point only: the recipe lives in ci/init.py, shared with init.sh and init.bat. It restores
the git submodule checkout, the NuGet packages and the agent instruction files, and reports any
prerequisite it cannot install for you. Python 3.10 or newer is a prerequisite, checked here and
never installed. Safe to run at any time; every step is idempotent.

.PARAMETER Build
Also build the native MFTLib submodule and the full solution (Release|x64) after restoring.
Off by default to keep the script fast; it needs Visual Studio with the MSVC C++ workload, bash
and pwsh, which the default path does not.

.EXAMPLE
git clean -ffxd && .\init.ps1

.EXAMPLE
git clean -ffxd && .\init.ps1 -Build
#>
[CmdletBinding()]
param(
    [switch]$Build
)

$ErrorActionPreference = 'Stop'

function Find-Python {
    foreach ($name in 'python', 'python3', 'py') {
        $command = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $command) { continue }
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & $command.Source -c 'import sys; sys.exit(sys.version_info < (3, 10))' 2>$null
            if ($LASTEXITCODE -eq 0) { return $command.Source }
        }
        catch {
            continue
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
        }
    }
    return $null
}

$python = Find-Python
if (-not $python) {
    Write-Host 'Cannot continue without Python 3.10 or newer (python, python3 or py on PATH).' -ForegroundColor Red
    exit 1
}

$arguments = @()
if ($Build) { $arguments += '--build' }
& $python (Join-Path $PSScriptRoot 'ci/init.py') @arguments
exit $LASTEXITCODE
