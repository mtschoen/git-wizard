param([Parameter(Mandatory, ValueFromRemainingArguments)][string[]]$LogPath)
$ErrorActionPreference = 'Stop'
# jb inspectcode exits 0 with a valid SARIF report even when its own Roslyn host failed to load an
# analyzer dependency, so a zero exit does not prove every configured analyzer ran. These are the
# fixed spellings jb logs for that failure. LoggerException is not one: jb wraps every internal error it
# logs, including a built-in inspection that crashed on one node, so a real load failure is recognised by
# its Roslyn error or assembly spelling alongside it.
$signatures = @('Roslyn error', 'AssemblyLoading', 'ReflectionTypeLoadException')
$failures = foreach ($path in $LogPath) {
    if (-not (Test-Path -LiteralPath $path)) { continue }
    Select-String -LiteralPath $path -SimpleMatch -Pattern $signatures | ForEach-Object { $_.Line.Trim() }
}
$failures = @($failures)
foreach ($line in $failures) { Write-Host "::error::jb inspectcode could not load an analyzer: $line" }
if ($failures.Count -gt 0) {
    Write-Host 'jb inspectcode exited 0, but its report is not evidence that every analyzer ran.'
    exit 1
}
