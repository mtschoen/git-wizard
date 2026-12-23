# Negative control for the warnings-as-errors policy on Avalonia XAML: the AVLN diagnostics come from the
# XAML MSBuild task, which TreatWarningsAsErrors (compiler only) never reaches. A throwaway Avalonia library
# that imports the repository's Directory.Build.props must build clean, then fail on one obsolete-type warning.
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
[xml] $desktopProject = Get-Content -LiteralPath (Join-Path $repositoryRoot 'GitWizardUI/GitWizardUI.csproj') -Raw
$avaloniaVersion = $desktopProject.SelectSingleNode("//PackageReference[@Include='Avalonia']").Version
$temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporaryDirectory -Force | Out-Null
try {
    "<Project><Import Project=`"$(Join-Path $repositoryRoot 'Directory.Build.props')`" /></Project>" |
        Set-Content (Join-Path $temporaryDirectory 'Directory.Build.props')
    '<Project />' | Set-Content (Join-Path $temporaryDirectory 'Directory.Build.targets')
    Copy-Item (Join-Path $repositoryRoot 'global.json') $temporaryDirectory
    $project = Join-Path $temporaryDirectory 'XamlWarningFixture.csproj'
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Avalonia" Version="$avaloniaVersion" />
    <AvaloniaXaml Include="Fixture.axaml" />
  </ItemGroup>
</Project>
"@ | Set-Content $project

    function Invoke-FixtureBuild([string] $resource) {
        @"
<UserControl xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <UserControl.Resources>$resource</UserControl.Resources>
</UserControl>
"@ | Set-Content (Join-Path $temporaryDirectory 'Fixture.axaml')
        $output = & dotnet build $project -nologo -v:minimal --no-incremental -nodeReuse:false | Out-String
        return @{ Exit = $LASTEXITCODE; Output = $output }
    }

    $clean = Invoke-FixtureBuild ''
    if ($clean.Exit -ne 0) { throw "The fixture without a XAML warning must build (exit $($clean.Exit)): $($clean.Output)" }
    $warning = Invoke-FixtureBuild '<OpenFileDialog x:Key="ObsoleteDialog" />'
    if ($warning.Exit -eq 0 -or $warning.Output -notmatch 'error AVLN5001') {
        throw "An Avalonia XAML warning must fail the build as error AVLN5001 (exit $($warning.Exit)): $($warning.Output)"
    }
    Write-Host 'xaml-warning-gate.tests.ps1: passed'
}
finally {
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
}
