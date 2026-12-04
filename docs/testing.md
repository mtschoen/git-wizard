# Building and testing

## Build

MFTLib is consumed as the `MFTLib` NuGet package (and `MFTLib.TestExtensions` in
`GitWizardTests`, at the exact same version). Its native library arrives from the
package's `runtimes` folder, so the `dotnet` CLI alone builds the solution.

`init.ps1`, `init.sh`, `ci/gates.sh`, `scripts/run-coverage.ps1` and `scripts/update-screenshots.ps1`
set `DOTNET_GENERATE_ASPNET_CERTIFICATE=false` before invoking the SDK. The coverage script
also sets it inside its elevated runner, and `scripts/verify-windows.sh` sets it in the preamble shared by
every remote PowerShell step because a caller's environment does not reach the remote process. This opt-out applies to those script invocations.
For direct `dotnet` commands in an isolated run, set the variable in the calling environment
before the first SDK invocation, including restore or build. Redirecting the profile does
not isolate the Windows current-user certificate store.

```bash
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
dotnet restore git-wizard.slnx
dotnet build git-wizard.slnx -c Release --no-restore
```

`GitWizard` carries the `MFTLib` `PackageReference`, which flows to every other
project; only `GitWizardTests` references `MFTLib.TestExtensions`.

## Verification sources

The build recipe is `ci/gates.sh` and `ci/windows-gates.ps1`; NUnit setup is in
`GitWizardTests/GlobalTestSetup.cs` and `GitWizardTests/coverlet.runsettings`.
Stress workers and iterations are in `GitWizardTests/UI/LiveWatchControllerTests.cs`.
Screenshot isolation and capture are in `scripts/update-screenshots.ps1` and
`GitWizardUI.Screenshot/Program.cs`. CI upload names and conditions are in
`.gitea/workflows/ci.yml` and `.gitea/workflows/screenshot.yml`.
