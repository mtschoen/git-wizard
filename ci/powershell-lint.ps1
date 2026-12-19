$ErrorActionPreference = 'Stop'
Import-Module PSScriptAnalyzer -RequiredVersion 1.25.0

$paths = git ls-files --deduplicate -z -- '*.ps1' '*.psm1' '*.psd1' ':(exclude)external/**'
if ($LASTEXITCODE -ne 0) {
    throw 'Could not list tracked PowerShell files.'
}

$files = $paths -split "`0" -ne ''
$findings = @(
    foreach ($file in $files) {
        Invoke-ScriptAnalyzer -Path $file -IncludeRule PSAvoidAssignmentToAutomaticVariable
    }
)
if ($findings.Count -gt 0) {
    $findings | Format-Table RuleName, ScriptPath, Line, Message -Wrap
    exit 1
}

Write-Output "PSScriptAnalyzer: $($files.Count) files checked, 0 findings."
