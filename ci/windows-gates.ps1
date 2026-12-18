param([Parameter(Mandatory)][ValidateSet('native', 'msbuild', 'inspect')][string]$Gate, [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
if ($Gate -eq 'native' -or $Gate -eq 'msbuild') {
    $msbuild = Get-Command msbuild -ErrorAction SilentlyContinue
    if (-not $msbuild) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        $msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild/**/Bin/amd64/MSBuild.exe' | Select-Object -First 1
    }
    if (-not $msbuild) { throw 'Visual Studio amd64 MSBuild is required' }
    # init.py reports this gate as a prerequisite: print the MSBuild the native gate would use.
    if ($Gate -eq 'msbuild') { Write-Output "$msbuild"; exit 0 }
    # Debug is a documented input too: jb inspectcode's own build pass compiles the
    # solution in Debug, so the aislop quality gate needs x64/Debug/MFTLibNative.dll
    # for CopyMFTLibNativeWindows (Directory.Build.targets).
    & $msbuild external/MFTLib/MFTLibNative/MFTLibNative.vcxproj -t:Build "-p:Configuration=$Configuration" -p:Platform=x64 -nologo -v:minimal
    exit $LASTEXITCODE
}
function Test-HasNewerMajorDirectory {
    param([string]$ParentPath, [int]$MaximumMajor)
    if (-not (Test-Path -LiteralPath $ParentPath -PathType Container)) { return $false }
    foreach ($child in Get-ChildItem -LiteralPath $ParentPath -Directory) {
        if ($child.Name -match '^(\d+)\.' -and [int]$Matches[1] -gt $MaximumMajor) { return $true }
    }
    return $false
}

function New-DirectoryViewLink {
    param([string]$LinkPath, [string]$TargetPath)
    $parent = Split-Path -Parent $LinkPath
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    New-Item -ItemType $linkType -Path $LinkPath -Value $TargetPath | Out-Null
}

function Remove-DirectoryView {
    param([string]$ViewPath)
    if (-not $ViewPath -or -not (Test-Path -LiteralPath $ViewPath)) { return }
    $item = Get-Item -LiteralPath $ViewPath -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        [IO.Directory]::Delete($item.FullName, $false)
        return
    }
    foreach ($child in Get-ChildItem -LiteralPath $ViewPath -Force) {
        if ($child.PSIsContainer) { Remove-DirectoryView $child.FullName }
        else { [IO.File]::Delete($child.FullName) }
    }
    [IO.Directory]::Delete($item.FullName, $false)
}

function Find-Python {
    $candidates = if ($IsWindows) { @('python', 'python3', 'py') } else { @('python3', 'python') }
    foreach ($name in $candidates) {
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

$directory = $env:CI_RESULTS_DIRECTORY
if (-not $directory) { $directory = $env:RUNNER_TEMP }
if (-not $directory) { throw 'Set CI_RESULTS_DIRECTORY or RUNNER_TEMP for inspection artifacts' }
$globalJsonPath = Join-Path $PWD 'global.json'
if (-not (Test-Path -LiteralPath $globalJsonPath -PathType Leaf)) { throw 'Missing root global.json' }
$pinnedSdkText = (Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json).sdk.version
if ($pinnedSdkText -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "Unsupported global.json sdk.version '$pinnedSdkText'" }
$requiredMajor = [int]$Matches[1]
$requiredMinor = [int]$Matches[2]
$minimumFeaturePatch = [int]$Matches[3]

$architecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()
$architectureRootVariable = "DOTNET_ROOT_$architecture"
$sourceRoot = [Environment]::GetEnvironmentVariable($architectureRootVariable)
if (-not $sourceRoot -and $architecture -eq 'X86') {
    $sourceRoot = [Environment]::GetEnvironmentVariable('DOTNET_ROOT(x86)')
}
if (-not $sourceRoot) { $sourceRoot = $env:DOTNET_ROOT }
if (-not $sourceRoot) {
    $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnetCommand) {
        $commandItem = Get-Item -LiteralPath $dotnetCommand.Source -ErrorAction SilentlyContinue
        $resolvedCommand = if ($commandItem -and $commandItem.LinkTarget) { $commandItem.ResolveLinkTarget($true).FullName } else { $dotnetCommand.Source }
        $sourceRoot = Split-Path -Parent $resolvedCommand
    }
}
if (-not $sourceRoot -or -not (Test-Path -LiteralPath $sourceRoot -PathType Container)) {
    Write-Host "::error::Missing .NET $requiredMajor.$requiredMinor installation root: '$sourceRoot'."
    exit 1
}
$sourceRoot = (Resolve-Path -LiteralPath $sourceRoot).Path

$hostCandidates = if ($IsWindows) { @('dotnet.exe', 'dotnet.cmd') } else { @('dotnet') }
$hostExecutable = $hostCandidates | ForEach-Object { Join-Path $sourceRoot $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
$fxrRoot = Join-Path $sourceRoot 'host/fxr'
$hasHostFxr = (Test-Path -LiteralPath $fxrRoot -PathType Container) -and @(
    Get-ChildItem -LiteralPath $fxrRoot -Directory | Where-Object {
        @(Get-ChildItem -LiteralPath $_.FullName -Filter '*hostfxr*' -File -ErrorAction SilentlyContinue).Count -gt 0
    }
).Count -gt 0
if (-not $hostExecutable -or -not $hasHostFxr) {
    Write-Host "::error::Missing .NET host muxer or hostfxr under '$sourceRoot'."
    exit 1
}

$sdkRoot = Join-Path $sourceRoot 'sdk'
$compatibleSdks = if (Test-Path -LiteralPath $sdkRoot -PathType Container) {
    @(Get-ChildItem -LiteralPath $sdkRoot -Directory | Where-Object {
        $_.Name -match '^(\d+)\.(\d+)\.(\d+)$' -and
        [int]$Matches[1] -eq $requiredMajor -and
        [int]$Matches[2] -eq $requiredMinor -and
        [int]$Matches[3] -ge $minimumFeaturePatch -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'dotnet.dll') -PathType Leaf)
    } | Sort-Object { [int]($_.Name.Split('.')[2]) } -Descending)
} else { @() }
if ($compatibleSdks.Count -eq 0) {
    Write-Host "::error::Missing .NET SDK $requiredMajor.$requiredMinor (>= $pinnedSdkText) under '$sdkRoot'."
    exit 1
}
$selectedSdk = $compatibleSdks[0]

$sharedRoot = Join-Path $sourceRoot 'shared'
$requiredFrameworks = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')
$frameworkDirectories = @{}
foreach ($framework in @($requiredFrameworks + 'Microsoft.AspNetCore.App')) {
    $frameworkRoot = Join-Path $sharedRoot $framework
    $matchingVersions = if (Test-Path -LiteralPath $frameworkRoot -PathType Container) {
        @(Get-ChildItem -LiteralPath $frameworkRoot -Directory | Where-Object {
            $_.Name -match '^(\d+)\.(\d+)\.(\d+)$' -and
            [int]$Matches[1] -eq $requiredMajor -and
            [int]$Matches[2] -eq $requiredMinor -and
            (Test-Path -LiteralPath (Join-Path $_.FullName "$framework.deps.json") -PathType Leaf)
        })
    } else { @() }
    if ($framework -in $requiredFrameworks -and $matchingVersions.Count -eq 0) {
        Write-Host "::error::Missing $framework $requiredMajor.$requiredMinor shared runtime under '$frameworkRoot'."
        exit 1
    }
    if ($matchingVersions.Count -gt 0) {
        $frameworkDirectories[$framework] = $matchingVersions
    }
}

$jbCommand = Get-Command jb -ErrorAction SilentlyContinue
if (-not $jbCommand) {
    Write-Host '::error::jb is not on PATH.'
    exit 1
}

New-Item -ItemType Directory -Force -Path $directory | Out-Null
$directory = (Resolve-Path -LiteralPath $directory).ProviderPath
$reportPath = Join-Path $directory 'jb-report.json'
Remove-Item -LiteralPath $reportPath -ErrorAction SilentlyContinue
$standardOutputPath = Join-Path $directory 'jb-stdout.log'
$standardErrorPath = Join-Path $directory 'jb-stderr.log'

$hasNewerSharedMajor = (Test-Path -LiteralPath $sharedRoot -PathType Container) -and @(
    Get-ChildItem -LiteralPath $sharedRoot -Directory | Where-Object { Test-HasNewerMajorDirectory $_.FullName $requiredMajor }
).Count -gt 0
$isMixedInstall = (Test-HasNewerMajorDirectory $sdkRoot $requiredMajor) -or $hasNewerSharedMajor

$viewDirectory = $null
$originalPath = $env:PATH
$originalMultilevelLookup = [Environment]::GetEnvironmentVariable('DOTNET_MULTILEVEL_LOOKUP')
$savedDotnetRootVariables = @{}
foreach ($entry in [Environment]::GetEnvironmentVariables().GetEnumerator()) {
    $variableName = [string]$entry.Key
    if ($variableName.StartsWith('DOTNET_ROOT', [StringComparison]::OrdinalIgnoreCase)) {
        $savedDotnetRootVariables[$variableName] = [string]$entry.Value
    }
}

try {
    $effectiveRoot = $sourceRoot
    if ($isMixedInstall) {
        # WPF native DLL loading still requires a legacy-length path on some runners.
        $viewDirectory = Join-Path ([IO.Path]::GetTempPath()) ("d10-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Force -Path $viewDirectory | Out-Null
        Copy-Item -LiteralPath $hostExecutable -Destination (Join-Path $viewDirectory (Split-Path -Leaf $hostExecutable))
        New-DirectoryViewLink (Join-Path $viewDirectory 'host') (Join-Path $sourceRoot 'host')
        New-DirectoryViewLink (Join-Path $viewDirectory "sdk/$($selectedSdk.Name)") $selectedSdk.FullName
        foreach ($entry in $frameworkDirectories.GetEnumerator()) {
            foreach ($versionDirectory in $entry.Value) {
                New-DirectoryViewLink (Join-Path $viewDirectory "shared/$($entry.Key)/$($versionDirectory.Name)") $versionDirectory.FullName
            }
        }
        $packsRoot = Join-Path $sourceRoot 'packs'
        if (Test-Path -LiteralPath $packsRoot -PathType Container) {
            foreach ($pack in Get-ChildItem -LiteralPath $packsRoot -Directory) {
                if ($pack.Name -match '\.net(\d+)\.' -and [int]$Matches[1] -gt $requiredMajor) { continue }
                foreach ($packVersion in Get-ChildItem -LiteralPath $pack.FullName -Directory) {
                    if ($packVersion.Name -match '^(\d+)\.' -and [int]$Matches[1] -gt $requiredMajor) { continue }
                    New-DirectoryViewLink (Join-Path $viewDirectory "packs/$($pack.Name)/$($packVersion.Name)") $packVersion.FullName
                }
            }
        }
        $manifestsRoot = Join-Path $sourceRoot 'sdk-manifests'
        if (Test-Path -LiteralPath $manifestsRoot -PathType Container) {
            foreach ($manifestBand in Get-ChildItem -LiteralPath $manifestsRoot -Directory) {
                if ($manifestBand.Name -match "^$requiredMajor\.$requiredMinor\.") {
                    New-DirectoryViewLink (Join-Path $viewDirectory "sdk-manifests/$($manifestBand.Name)") $manifestBand.FullName
                }
            }
        }
        $effectiveRoot = $viewDirectory
    }

    foreach ($variableName in $savedDotnetRootVariables.Keys) {
        [Environment]::SetEnvironmentVariable($variableName, $null)
    }
    $env:DOTNET_ROOT = $effectiveRoot
    [Environment]::SetEnvironmentVariable($architectureRootVariable, $effectiveRoot)
    if ($architecture -eq 'X86') {
        [Environment]::SetEnvironmentVariable('DOTNET_ROOT(x86)', $effectiveRoot)
    }
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $env:PATH = "$effectiveRoot$([IO.Path]::PathSeparator)$originalPath"
    Set-Alias -Name jb -Value $jbCommand.Source -Scope Local

    & jb inspectcode git-wizard.slnx "-o=$reportPath" --settings=git-wizard.slnx.DotSettings --severity=WARNING --no-updates --properties:Configuration=Release --properties:NuGetLockFilePath=obj/packages.lock.json > $standardOutputPath 2> $standardErrorPath
    $toolExit = $LASTEXITCODE
}
finally {
    $env:PATH = $originalPath
    [Environment]::SetEnvironmentVariable('DOTNET_MULTILEVEL_LOOKUP', $originalMultilevelLookup)
    foreach ($entry in [Environment]::GetEnvironmentVariables().GetEnumerator()) {
        $variableName = [string]$entry.Key
        if ($variableName.StartsWith('DOTNET_ROOT', [StringComparison]::OrdinalIgnoreCase)) {
            [Environment]::SetEnvironmentVariable($variableName, $null)
        }
    }
    foreach ($entry in $savedDotnetRootVariables.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    Remove-DirectoryView $viewDirectory
}

foreach ($logPath in $standardOutputPath, $standardErrorPath) { if (Test-Path -LiteralPath $logPath) { Get-Content -LiteralPath $logPath | Write-Host } }
if ($toolExit -ne 0) { exit $toolExit }
& (Join-Path $PSScriptRoot 'jb-log-gate.ps1') -LogPath $standardOutputPath, $standardErrorPath
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (-not (Test-Path -LiteralPath $reportPath) -or (Get-Item -LiteralPath $reportPath).Length -eq 0) { throw 'InspectCode wrote no SARIF report' }
$python = Find-Python
if (-not $python) { throw 'Python 3.10 or newer is required to parse the InspectCode SARIF report' }
& $python (Join-Path $PSScriptRoot 'parse-jb-report.py') $reportPath
exit $LASTEXITCODE
