# Self-tests for scripts/cli-verb-matrix.ps1 and its helpers. Portable checks use pwsh stubs everywhere;
# Windows job-object and generated .cmd checks run only on Windows. They never run the real git-wizard.exe,
# so they need no build, no administrator rights and no state folder. Run: pwsh -NoProfile -File ci/script-tests/cli-verb-matrix.tests.ps1
# Kept in one self-test file so the shared scratch root, compiled job-object type and cleanup backstop run once.
$ErrorActionPreference = 'Stop'
$scriptsRoot = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) 'scripts'

. (Join-Path $scriptsRoot 'cli-verb-matrix.helpers.ps1')
. (Join-Path $scriptsRoot 'cli-verb-matrix.rows.ps1')

function Assert-True($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-Equal($Expected, $Actual, [string]$What) {
    if ($Expected -cne $Actual) { throw "$What : expected '$Expected', got '$Actual'" }
}

function Assert-Contains([string]$Text, [string]$Expected, [string]$What) {
    if (-not $Text.Contains($Expected)) { throw "$What : '$Expected' not found in: $Text" }
}

$pwshPath = (Get-Command pwsh).Source
# Exercise the Windows path budget of a 92-character caller temporary directory while keeping the fixture push under Git's Windows path limit (issue 726).
$callerTemporaryPath = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()))
$paddingLength = if ($IsWindows) { [Math]::Max(0, 92 - $callerTemporaryPath.Length) } else { 0 }
$uniqueSuffix = [guid]::NewGuid().ToString('N').Substring(0, 8)
$scratch = Join-Path $callerTemporaryPath (('p' * $paddingLength) + $uniqueSuffix)
$null = New-Item -ItemType Directory -Path $scratch -Force

# Runs a launch whose outcome is not about the timeout. A breakpoint at the helper's wait blocks until
# the child has exited, so a loaded host's slow pwsh startup cannot use up the helper's limit.
function Invoke-AwaitingExit([scriptblock]$Launch) {
    $helperPath = Join-Path $scriptsRoot 'cli-verb-matrix.helpers.ps1'
    $waitLine = (Select-String -LiteralPath $helperPath -SimpleMatch '$timedOut = -not $process.WaitForExit($TimeoutSeconds * 1000)').LineNumber
    $exitBreakpoint = Set-PSBreakpoint -Script $helperPath -Line $waitLine -Action { $process.WaitForExit() }
    try { & $Launch }
    finally { Remove-PSBreakpoint $exitBreakpoint }
}

function Invoke-StubRow([hashtable]$Row, [hashtable]$Context = @{}, [int]$TimeoutSeconds = 30, [switch]$TimeoutUnderTest) {
    $stubRow = $Row.Clone()
    $stubRow.Arguments = @('-NoProfile', '-Command', $Row.Command)
    $stubRow.Remove('Command')
    $launch = { Invoke-MatrixRow -Row $stubRow -ExecutablePath $pwshPath -Context $Context -Environment @{} -TimeoutSeconds $TimeoutSeconds }
    if ($TimeoutUnderTest) { & $launch } else { Invoke-AwaitingExit $launch }
}

function Read-TimeoutLaunchRecord([string]$Path) {
    $lines = @(Get-Content -LiteralPath $Path -ErrorAction SilentlyContinue)
    $expectedLineCount = if ($IsWindows) { 2 } else { 1 }
    $processId = 0
    if ($lines.Count -ne $expectedLineCount -or -not [int]::TryParse($lines[0], [ref]$processId) -or $processId -le 0) { return $null }
    if ($IsWindows -and [string]::IsNullOrWhiteSpace($lines[1])) { return $null }
    [pscustomobject]@{ ProcessId = $processId; WindowStyle = if ($IsWindows) { $lines[1] } else { '' } }
}

function Wait-TimeoutLaunchRecord([string]$Path, $Process, [int]$ReadinessSeconds = 120) {
    $deadline = (Get-Date).AddSeconds($ReadinessSeconds)
    while ($null -eq (Read-TimeoutLaunchRecord $Path) -and -not $Process.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
}

function Get-TimeoutLaunchRecord([string]$Path, $Result) {
    $record = Read-TimeoutLaunchRecord $Path
    if ($null -ne $record) { return $record }
    $rawRecord = if (Test-Path -LiteralPath $Path) { (Get-Content -LiteralPath $Path -Raw -ErrorAction SilentlyContinue) -replace "\r?\n", '\n' } else { '<missing>' }
    $problems = if ($Result.Problems.Count -gt 0) { $Result.Problems -join '; ' } else { '<none>' }
    $output = if ($Result.Excerpt) { $Result.Excerpt -replace "\r?\n", ' | ' } else { '<empty>' }
    throw "timeout launch record missing or invalid ($Path = '$rawRecord'); problems: $problems; output: $output"
}

try {
    # A passing row: exit code and every expected substring match.
    $result = Invoke-StubRow @{ Name = 'pass'; Command = "Write-Output 'alpha beta'; exit 0"; Contains = @('alpha', 'beta') }
    Assert-Equal 'PASS' $result.Status 'passing row'

    $argumentStub = Join-Path $scratch 'arguments.ps1'
    Set-Content $argumentStub '[Console]::OutputEncoding = [Text.Encoding]::UTF8; [Console]::WriteLine((ConvertTo-Json -InputObject @($args) -Compress)); [Console]::Error.WriteLine($env:GW_MATRIX_VALUE); if ([Console]::In.Read() -ne -1) { exit 8 }'
    $values = @('', 'two words', 'embedded"quote', 'trailing slash\', 'before\"quote', ('caf' + [char]0xE9))
    $run = Invoke-MatrixProcess -ExecutablePath $pwshPath -Arguments (@('-NoProfile', '-File', $argumentStub) + $values) -Environment @{ GW_MATRIX_VALUE = $values[-1] }
    Assert-Equal 0 $run.ExitCode 'redirected stdin reaches EOF'
    Assert-Equal (ConvertTo-Json -InputObject $values -Compress) $run.Output.Trim() 'native launch preserves argv'
    Assert-Equal $values[-1] $run.ErrorOutput.Trim() 'native launch preserves Unicode environment and stderr'

    # Wrong exit code is a failure that names both codes; an expected nonzero code passes.
    $result = Invoke-StubRow @{ Name = 'wrong-exit'; Command = 'exit 3' }
    Assert-Equal 'FAIL' $result.Status 'wrong exit code'
    Assert-Contains ($result.Problems -join ';') 'exit code 3, expected 0' 'wrong exit code message'
    $result = Invoke-StubRow @{ Name = 'expected-exit'; Command = 'exit 3'; ExitCode = 3 }
    Assert-Equal 'PASS' $result.Status 'expected nonzero exit code'

    # A missing substring fails, a forbidden substring fails, and stderr counts as output.
    $result = Invoke-StubRow @{ Name = 'missing'; Command = "Write-Output 'alpha'"; Contains = @('gamma') }
    Assert-Equal 'FAIL' $result.Status 'missing substring'
    Assert-Contains ($result.Problems -join ';') "output lacks 'gamma'" 'missing substring message'
    $result = Invoke-StubRow @{ Name = 'forbidden'; Command = "Write-Output 'alpha'"; NotContains = @('alpha') }
    Assert-Equal 'FAIL' $result.Status 'forbidden substring'
    $result = Invoke-StubRow @{ Name = 'stderr'; Command = "[Console]::Error.WriteLine('on-stderr')"; Contains = @('on-stderr') }
    Assert-Equal 'PASS' $result.Status 'stderr is searched'
    # A row that is not testing the timeout is not decided by how long its child takes: this child
    # outlasts the one second limit on purpose, so the limit must not start before it has exited.
    $result = Invoke-StubRow @{ Name = 'slow-child'; Command = 'Start-Sleep -Seconds 3' } -TimeoutSeconds 1
    Assert-Equal 'PASS' $result.Status "a child slower than the limit [$($result.Problems -join ';')]"

    # Verify blocks and Setup failures surface as failures; Fatal is carried to the caller.
    $result = Invoke-StubRow @{ Name = 'verify'; Command = 'exit 0'; Verify = { param($context, $run) 'verify said no' } }
    Assert-Contains ($result.Problems -join ';') 'verify said no' 'verify message'
    $result = Invoke-StubRow @{ Name = 'setup'; Command = 'exit 0'; Setup = { param($context) throw 'setup broke' }; Fatal = $true }
    Assert-Equal 'FAIL' $result.Status 'setup failure'
    Assert-True $result.Fatal 'fatal flag is carried'

    # A timeout fails the row and kills the whole process tree, grandchild included. The row's clock must
    # start only once the stub has published the grandchild's complete launch record, or a slow host times
    # the row out before the stub has spawned anything (issue 647). A breakpoint on the helper's wait holds
    # the wait until the record is complete or the stub exits; the delayed stub proves the hold decides.
    $invalidLaunchFile = Join-Path $scratch 'invalid-grandchild.pid'
    $script:probeReads = 0
    $exitingProcess = [pscustomobject]@{}
    $exitingProcess | Add-Member -MemberType ScriptProperty -Name HasExited -Value { (++$script:probeReads) -ge 2 }
    Wait-TimeoutLaunchRecord $invalidLaunchFile $exitingProcess 120
    Assert-Equal 2 $script:probeReads 'timeout readiness loop stops when the launched process exits'
    Remove-Variable probeReads -Scope Script
    Set-Content -LiteralPath $invalidLaunchFile -Value $(if ($IsWindows) { '42' } else { 'not-a-pid' })
    $diagnosticMessage = try {
        $null = Get-TimeoutLaunchRecord $invalidLaunchFile ([pscustomobject]@{ Problems = @('exit code 23, expected 0'); Excerpt = 'stub startup failed' }); ''
    }
    catch { $_.Exception.Message }
    Assert-Contains $diagnosticMessage 'timeout launch record missing or invalid' 'invalid launch record diagnostic'
    Assert-Contains $diagnosticMessage 'exit code 23, expected 0' 'invalid launch record includes row problems'
    Assert-Contains $diagnosticMessage 'stub startup failed' 'invalid launch record includes captured output'

    $helperPath = Join-Path $scriptsRoot 'cli-verb-matrix.helpers.ps1'
    $waitLine = (Select-String -LiteralPath $helperPath -SimpleMatch '$timedOut = -not $process.WaitForExit(').LineNumber
    # Start-Process without -NoNewWindow gives the child its own console; on Windows that is a visible
    # window per run unless it is hidden. -WindowStyle is Windows-only.
    $hiddenWindow = if ($IsWindows) { ' -WindowStyle Hidden' } else { '' }
    $grandchildRecord = if ($IsWindows) { '@($child.Id, [string]$child.StartInfo.WindowStyle)' } else { '$child.Id' }
    foreach ($delaySeconds in @(0, 5)) {
        $pidFile = Join-Path $scratch "grandchild-$delaySeconds.pid"
        $command = "Start-Sleep -Seconds $delaySeconds; `$child = Start-Process -FilePath '$pwshPath' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120'$hiddenWindow -PassThru; " +
            "Set-Content -LiteralPath '$pidFile' -Value $grandchildRecord; Start-Sleep -Seconds 120"
        $script:timeoutProbe = @{ PidFile = $pidFile }
        $breakpoint = Set-PSBreakpoint -Script $helperPath -Line $waitLine -Action {
            Wait-TimeoutLaunchRecord $script:timeoutProbe.PidFile $process
        }
        try {
            $result = Invoke-StubRow @{ Name = 'timeout'; Command = $command } -TimeoutSeconds 3 -TimeoutUnderTest
        }
        finally {
            Remove-PSBreakpoint $breakpoint
            Remove-Variable timeoutProbe -Scope Script
        }
        $grandchildLaunch = Get-TimeoutLaunchRecord $pidFile $result
        $rowDiagnostics = "problems: $($result.Problems -join '; '); output: $($result.Excerpt -replace "\r?\n", ' | ')"
        Assert-Equal 'FAIL' $result.Status "timed out row ($rowDiagnostics)"
        Assert-Contains ($result.Problems -join ';') 'timed out after 3 seconds' "timeout message ($rowDiagnostics)"
        $grandchildId = $grandchildLaunch.ProcessId
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Process -Id $grandchildId -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
        Assert-True ($null -eq (Get-Process -Id $grandchildId -ErrorAction SilentlyContinue)) 'the timed-out grandchild process is still alive'
        if ($IsWindows) {
            Assert-Equal 'Hidden' $grandchildLaunch.WindowStyle 'timed-out grandchild window style'
        }
    }

    if ($IsWindows) {
        # A parent that exits before its own child: ownership must not depend on the parent still being
        # alive, and the child must be gone before the pipes are read, or the launch would be judged on
        # text that never drained. -NoNewWindow is what makes the child inherit those pipes.
        $orphanPidFile = Join-Path $scratch 'orphan.pid'
        $orphanCommand = "`$child = Start-Process -FilePath '$pwshPath' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' -NoNewWindow -PassThru; " +
            "Set-Content -LiteralPath '$orphanPidFile' -Value `$child.Id; exit 0"
        $run = Invoke-AwaitingExit { Invoke-MatrixProcess -ExecutablePath $pwshPath -Arguments @('-NoProfile', '-Command', $orphanCommand) }
        Assert-Equal 0 $run.ExitCode 'the parent exits on its own'
        Assert-True (-not $run.TimedOut) 'the parent did not time out'
        Assert-True (-not $run.OutputTruncated) "the orphaned child kept the captured pipes open: $($run.TruncationDetail)"
        $orphanId = [int](Get-Content -LiteralPath $orphanPidFile)
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Process -Id $orphanId -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
        Assert-True ($null -eq (Get-Process -Id $orphanId -ErrorAction SilentlyContinue)) 'a child of an exited parent survived its launch'

        # The same launch as a row: incomplete capture fails a row on its own, so this passes only
        # because the orphan was torn down and the pipes drained.
        $result = Invoke-StubRow @{ Name = 'exited-parent'; Command = $orphanCommand }
        Assert-Equal 'PASS' $result.Status 'a row whose parent exits before its child'
        $orphanId = [int](Get-Content -LiteralPath $orphanPidFile)
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Process -Id $orphanId -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
        Assert-True ($null -eq (Get-Process -Id $orphanId -ErrorAction SilentlyContinue)) 'a row left a child of an exited parent behind'

        # Force the launch/assignment interleaving from the file-wizard matrix review. A suspended primary thread cannot
        # spawn before assignment; the old running launch is held here until it has spawned a child.
        $readyName = 'Local\gw-matrix-ready-' + [guid]::NewGuid().ToString('N')
        $releaseName = 'Local\gw-matrix-release-' + [guid]::NewGuid().ToString('N')
        $ready = [System.Threading.EventWaitHandle]::new($false, 'ManualReset', $readyName)
        $release = [System.Threading.EventWaitHandle]::new($false, 'ManualReset', $releaseName)
        $racePidFile = Join-Path $scratch 'pre-assignment.pid'
        $raceCommand = $orphanCommand.Replace($orphanPidFile, $racePidFile).Replace('exit 0',
            "`$ready = [System.Threading.EventWaitHandle]::OpenExisting('$readyName'); `$null = `$ready.Set(); " +
            "`$release = [System.Threading.EventWaitHandle]::OpenExisting('$releaseName'); if (-not `$release.WaitOne(30000)) { exit 9 }; exit 0")
        $trackingLine = (Select-String -LiteralPath $helperPath -SimpleMatch '$script:MatrixStartedProcesses.Add($process)').LineNumber
        $inputLine = (Select-String -LiteralPath $helperPath -SimpleMatch '$capture.StandardInput.Close()').LineNumber
        Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class GatewizardSuspendProbe { [DllImport("ntdll.dll")] public static extern int NtQueryInformationThread(IntPtr thread, int informationClass, ref uint information, int length, ref uint returned); }'
        $script:launchProbe = @{ Reached = $false; Suspended = $false; Ready = $ready; Release = $release }
        $breakpoints = @(
            Set-PSBreakpoint -Script $helperPath -Line $trackingLine -Action {
                $script:launchProbe.Reached = $true
                # The kernel's suspend count of the launch's own primary thread handle: set by CREATE_SUSPENDED
                # and independent of scheduling, unlike a Process.Threads state snapshot (issue 643).
                $primaryThread = $launch.GetType().GetField('primaryThread', [System.Reflection.BindingFlags]'NonPublic,Instance').GetValue($launch)
                $suspendCount = [uint32]0
                $status = [GatewizardSuspendProbe]::NtQueryInformationThread($primaryThread, 35, [ref]$suspendCount, 4, [ref]([uint32]0))
                $script:launchProbe.Suspended = $status -eq 0 -and $suspendCount -ge 1
                if (-not $script:launchProbe.Suspended) { $null = $script:launchProbe.Ready.WaitOne(30000) }
            }
            Set-PSBreakpoint -Script $helperPath -Line $inputLine -Action { $null = $script:launchProbe.Release.Set() }
        )
        try {
            $run = Invoke-AwaitingExit { Invoke-MatrixProcess -ExecutablePath $pwshPath -Arguments @('-NoProfile', '-Command', $raceCommand) }
            Stop-MatrixStartedProcesses
            Assert-True $script:launchProbe.Reached 'the pre-assignment scheduling probe did not run'
            Assert-Equal 0 $run.ExitCode 'the race parent exits on its own'
            Assert-True (-not $run.OutputTruncated) "a pre-assignment child escaped the job and kept the pipes open: $($run.TruncationDetail)"
            Assert-True $script:launchProbe.Suspended 'the launch was runnable before job assignment'
            Assert-True $ready.WaitOne(0) 'the resumed parent did not create its child'
            Assert-True ($null -eq (Get-Process -Id ([int](Get-Content $racePidFile)) -ErrorAction SilentlyContinue)) 'the pre-assignment child survived cleanup'
        }
        finally {
            $breakpoints | Remove-PSBreakpoint
            $null = $release.Set()
            if (Test-Path $racePidFile) {
                $child = Get-Process -Id ([int](Get-Content $racePidFile)) -ErrorAction SilentlyContinue
                if ($child) { $child.Kill(); $child.WaitForExit(); $child.Dispose() }
            }
            $ready.Dispose()
            $release.Dispose()
            Remove-Variable launchProbe -Scope Script
        }

        # Refusing job assignment must terminate the still-suspended launch, without executing it.
        $script:refusedProcess = $null
        $script:refusedJob = [System.IntPtr]::Zero
        $breakpoint = Set-PSBreakpoint -Script $helperPath -Line $trackingLine -Action {
            $script:refusedProcess = [System.Diagnostics.Process]::GetProcessById($process.Id)
            $null = $script:refusedProcess.Handle
            $script:refusedJob = $job
            Set-Variable -Name job -Value ([System.IntPtr]::new(-1)) -Scope 1
        }
        $refusedMarker = Join-Path $scratch 'refused-launch.txt'
        try {
            $result = Invoke-StubRow @{ Name = 'assignment-refused'; Command = "Set-Content '$refusedMarker' 'ran'" }
            Assert-Equal 'FAIL' $result.Status 'job assignment refusal fails the row'
            Assert-Contains ($result.Problems -join ';') 'AssignProcessToJobObject failed' 'assignment failure diagnostic'
            Assert-True ($null -ne $script:refusedProcess) 'assignment failure probe did not run'
            Assert-True $script:refusedProcess.WaitForExit(30000) 'assignment failure left a suspended process behind'
            Assert-True (-not (Test-Path $refusedMarker)) 'an unowned process executed after assignment failed'
        }
        finally {
            Remove-PSBreakpoint $breakpoint
            $null = Stop-MatrixJob $script:refusedJob
            if ($script:refusedProcess) {
                if (-not $script:refusedProcess.HasExited) { $script:refusedProcess.Kill(); $script:refusedProcess.WaitForExit() }
                $script:refusedProcess.Dispose()
            }
            Remove-Variable refusedProcess -Scope Script
            Remove-Variable refusedJob -Scope Script
        }
        Write-Host 'Windows job-object self-tests passed'
    }
    else {
        Write-Host 'SKIP: Windows job-object assertions require Windows'
    }

    # file-wizard issue 1635: an unfinished drain names the stream and reports only what the job wait observed.
    Assert-Equal 'stdout did not finish within the 10 s drain window; exit not confirmed for 2 process(es) checked from the job snapshot' `
        (Get-MatrixDrainDiagnostic -OutputFinished $false -ErrorFinished $true -JobProcessCount 2) 'one unfinished stream'
    Assert-Equal 'stdout and stderr did not finish within the 10 s drain window; no job object owned the launch' `
        (Get-MatrixDrainDiagnostic -OutputFinished $false -ErrorFinished $false -JobProcessCount $null) 'no job object'
    Assert-Equal 'stderr did not finish within the 10 s drain window; the job process list could not be read' `
        (Get-MatrixDrainDiagnostic -OutputFinished $true -ErrorFinished $false -JobProcessCount -1) 'unreadable job'
    Assert-Equal 'both streams finished just after the 10 s drain window; exit not confirmed for 0 process(es) checked from the job snapshot' `
        (Get-MatrixDrainDiagnostic -OutputFinished $true -ErrorFinished $true -JobProcessCount 0) 'late finish'

    if ($IsWindows) {
        Add-Type -Namespace MatrixTests -Name NativeHandles -MemberDefinition @'
[DllImport("kernel32.dll", SetLastError = true)]
public static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target, uint access, bool inherit, uint options);
[DllImport("kernel32.dll")]
public static extern IntPtr GetCurrentProcess();
[DllImport("kernel32.dll", SetLastError = true)]
public static extern bool CloseHandle(IntPtr handle);
'@
        # Stop reports zero unconfirmed exits for an empty job and for a member whose exit it observed,
        # and counts the checked member when termination is refused and it is still running.
        Assert-Equal 0 ((Get-MatrixJobType)::Stop((New-MatrixJob), 5000)) 'an already empty job'

        $job = New-MatrixJob
        $member = Start-Process -FilePath $pwshPath -ArgumentList '-NoProfile', '-Command', 'Start-Sleep -Seconds 120' -PassThru -WindowStyle Hidden
        $queryOnlyJob = [System.IntPtr]::Zero
        try {
            (Get-MatrixJobType)::Assign($job, $member.Handle)
            # JOB_OBJECT_QUERY without JOB_OBJECT_TERMINATE.
            $self = [MatrixTests.NativeHandles]::GetCurrentProcess()
            Assert-True ([MatrixTests.NativeHandles]::DuplicateHandle($self, $job, $self, [ref]$queryOnlyJob, 0x4, $false, 0)) 'could not duplicate the job handle'
            # At least one: the job can also hold a process this test did not assign, as it did on the CI runner.
            $unconfirmed = (Get-MatrixJobType)::Stop($queryOnlyJob, 5000)
            Assert-True ($unconfirmed -ge 1) "a refused termination leaves the member counted, got $unconfirmed"
            Assert-True (-not $member.HasExited) 'the member ended although termination was refused'
            Assert-Equal 0 ((Get-MatrixJobType)::Stop($job, 5000)) 'a job whose member was terminated'
            $job = [System.IntPtr]::Zero
            Assert-True $member.WaitForExit(30000) 'the terminated job member is still running'
        }
        finally {
            $null = Stop-MatrixJob $job
            Stop-MatrixProcessTree $member
            $member.Dispose()
        }

        # For this fixed set of members, Stop waits for their exits rather than trusting the job's
        # active count, which can drop before the processes are signaled.
        $job = New-MatrixJob
        $members = @(foreach ($index in 1..4) {
                Start-Process -FilePath $pwshPath -ArgumentList '-NoProfile', '-Command', 'Start-Sleep -Seconds 120' -PassThru -WindowStyle Hidden
            })
        try {
            foreach ($member in $members) { (Get-MatrixJobType)::Assign($job, $member.Handle) }
            Assert-Equal 0 ((Get-MatrixJobType)::Stop($job, 5000)) 'a job with four members'
            $job = [System.IntPtr]::Zero
            Assert-Equal 4 @($members | Where-Object { $_.WaitForExit(0) }).Count 'members that had exited when Stop returned'
        }
        finally {
            $null = Stop-MatrixJob $job
            foreach ($member in $members) { Stop-MatrixProcessTree $member; $member.Dispose() }
        }

        # A process outside the job (this one) holds the child's stdout write end: the drain cannot
        # finish, the truncation flag is set, and the report names that stream and zero unconfirmed exits.
        $script:outsideHandle = [System.IntPtr]::Zero
        $script:truncatedRun = $null
        $helperPath = Join-Path $scriptsRoot 'cli-verb-matrix.helpers.ps1'
        $trackingLine = (Select-String -LiteralPath $helperPath -SimpleMatch '$script:MatrixStartedProcesses.Add($process)').LineNumber
        $holdBreakpoint = Set-PSBreakpoint -Script $helperPath -Line $trackingLine -Action {
            # An inherited handle has the same value in the child as it had here.
            $writeEnd = $launch.StandardOutput.BaseStream.ClientSafePipeHandle.DangerousGetHandle()
            $held = [System.IntPtr]::Zero
            $null = [MatrixTests.NativeHandles]::DuplicateHandle($process.Handle, $writeEnd,
                [MatrixTests.NativeHandles]::GetCurrentProcess(), [ref]$held, 0, $false, 2)
            $script:outsideHandle = $held
        }
        try {
            $result = Invoke-StubRow @{ Name = 'outside-holder'; Command = 'exit 0'; Verify = { param($context, $run) $script:truncatedRun = $run } }
            Assert-True ($script:outsideHandle -ne [System.IntPtr]::Zero) 'the pipe handle was not duplicated'
            Assert-True $script:truncatedRun.OutputTruncated 'a pipe held outside the job must set the truncation flag'
            Assert-Equal 'stdout did not finish within the 10 s drain window; exit not confirmed for 0 process(es) checked from the job snapshot' `
                $script:truncatedRun.TruncationDetail 'truncation detail'
            Assert-Contains ($result.Problems -join ';') $script:truncatedRun.TruncationDetail 'the row problem carries the detail'
        }
        finally {
            Remove-PSBreakpoint $holdBreakpoint
            if ($script:outsideHandle -ne [System.IntPtr]::Zero) { $null = [MatrixTests.NativeHandles]::CloseHandle($script:outsideHandle) }
            Remove-Variable outsideHandle, truncatedRun -Scope Script
        }
    }

    # Stop-MatrixStartedProcesses kills a process the matrix started and left running.
    $stragglerWindow = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{} }
    $straggler = Start-Process -FilePath $pwshPath -ArgumentList '-NoProfile', '-Command', 'Start-Sleep -Seconds 120' -PassThru @stragglerWindow
    $script:MatrixStartedProcesses.Add($straggler)
    $stragglerId = $straggler.Id
    $stragglerWindowStyle = if ($IsWindows) { [string]$straggler.StartInfo.WindowStyle } else { '' }
    Stop-MatrixStartedProcesses
    if ($IsWindows) {
        Assert-Equal 'Hidden' $stragglerWindowStyle 'cleanup straggler window style'
    }
    Assert-True ($null -eq (Get-Process -Id $stragglerId -ErrorAction SilentlyContinue)) 'a started process survived the cleanup'

    # Usage parsing reads options with aliases, subcommand scopes and the command list; a spelling
    # the help does not list maps to nothing.
    $rootHelp = @'
0.0.0

Description line.

Usage: git-wizard [command] [options]

Options:
  -?|-h|--help              Show help information.
  --version                 Show version information.
  -v|--verbose              Enable verbose logging.
  --no-mft                  Use uncached directory-walk indexes
                            (WalkOnly).
  -p|--paths <PATHS>        Report on specific repo paths.
  --save-path <PATH>        Path where the report will be saved.
  -s|--silent               Do not print to the console

Commands:
  tags                      Scan all clones for tags.

Run 'git-wizard [command] -?|-h|--help' for more information about a command.
'@
    $tagsHelp = @'
Scan all clones for tags.

Usage: git-wizard tags [options]

Options:
  -m|--match <PATTERN>   Glob pattern to match tag names against.
  -v|--verbose           Enable verbose logging.
  -?|-h|--help           Show help information.
'@
    $usage = Get-MatrixUsage -HelpTexts @{ '' = $rootHelp; 'tags' = $tagsHelp }
    foreach ($expected in @('--help', '--version', '--verbose', '--no-mft', '--paths', '--save-path', '--silent', 'tags', 'tags --match', 'tags --verbose', 'tags --help')) {
        Assert-True ($usage.Tokens -contains $expected) "usage token missing: $expected"
    }
    foreach ($unexpected in @('-v', '-h', '-?', 'Description', 'Run', 'Usage', 'tags -m')) {
        Assert-True ($usage.Tokens -notcontains $unexpected) "usage token must be normalized or ignored: $unexpected"
    }
    Assert-Equal '--verbose' $usage.Aliases['-v'] 'root alias'
    Assert-Equal 'tags --match' $usage.Aliases['tags -m'] 'subcommand alias'
    foreach ($unlisted in @('-paths', '-save-path', '-silent')) {
        Assert-True (-not $usage.Aliases.ContainsKey($unlisted)) "unlisted spelling must not alias: $unlisted"
    }

    # Row tokens: the subcommand, then each option in its scope, normalized through the alias map.
    $rowTokens = Get-MatrixRowTokens @{ Name = 'x'; Arguments = @('tags', '--no-mft', '-m', 'a/*', '-v', '-?') } $usage.Aliases
    foreach ($expected in @('tags', 'tags --no-mft', 'tags --match', 'tags --verbose', 'tags --help')) {
        Assert-True ($rowTokens -contains $expected) "subcommand row token missing: $expected"
    }
    $rowTokens = Get-MatrixRowTokens @{ Name = 'x'; Arguments = @('--no-mft', '-p', 'one', '--save-path=file', '-s') } $usage.Aliases
    foreach ($expected in @('--no-mft', '--paths', '--save-path', '--silent')) {
        Assert-True ($rowTokens -contains $expected) "root row token missing: $expected"
    }
    $rowTokens = Get-MatrixRowTokens @{ Name = 'mixed'; Arguments = @('--no-mft', '--filter', 'tags', 'prune', '-p', 'x', '--base', 'main', '--minified') } $usage.Aliases
    foreach ($expected in @('--no-mft', '--filter', 'prune', 'prune -p', 'prune --base', 'prune --minified')) {
        Assert-True ($rowTokens -contains $expected) "mixed row token missing: $expected"
    }
    Assert-True ($rowTokens -notcontains 'tags') 'an option value must not become a subcommand token'

    # Coverage: a verb with neither a row nor an exclusion is reported by name; so are a stale row and a stale exclusion.
    $rows = @(@{ Name = 'report'; Arguments = @('--no-mft', '-v') }, @{ Name = 'probe'; Arguments = @('--bogus', '--no-mft'); Probe = $true })
    $exclusions = @(@{ Token = '--watch'; Reason = 'elevates' })
    $tokens = @('--no-mft', '--verbose', '--watch')
    $aliases = @{ '-v' = '--verbose' }
    Assert-True (Test-MatrixCoverage -UsageTokens $tokens -Rows $rows -Exclusions $exclusions -Aliases $aliases).Ok 'complete coverage must pass (probe tokens ignored, aliases normalized)'
    $coverage = Test-MatrixCoverage -UsageTokens ($tokens + '--brand-new-verb') -Rows $rows -Exclusions $exclusions -Aliases $aliases
    Assert-True (-not $coverage.Ok) 'an unlisted verb must fail coverage'
    Assert-Contains ($coverage.Problems -join ';') "lists '--brand-new-verb' but the matrix neither runs nor excludes it" 'unlisted verb message'
    $coverage = Test-MatrixCoverage -UsageTokens @('--no-mft', '--watch') -Rows $rows -Exclusions $exclusions -Aliases $aliases
    Assert-Contains ($coverage.Problems -join ';') "exercises '--verbose'" 'stale row token message'
    $coverage = Test-MatrixCoverage -UsageTokens @('--no-mft', '--verbose') -Rows $rows -Exclusions $exclusions -Aliases $aliases
    Assert-Contains ($coverage.Problems -join ';') 'exclusion for' 'stale exclusion message'

    # Scope guard: rows that could scan the real drives or elevate are refused.
    foreach ($unsafe in @(
            @{ Name = 'no-mft-missing'; Arguments = @('--scan-only') },
            @{ Name = 'subcommand-no-mft-missing'; Arguments = @('tags', '--paths', 'x') },
            @{ Name = 'watch'; Arguments = @('--no-mft', '--watch') },
            @{ Name = 'defender'; Arguments = @('--no-mft', '--setup-defender') })) {
        $threw = $false
        try { Assert-MatrixRowScope $unsafe } catch { $threw = $true }
        Assert-True $threw "the row '$($unsafe.Name)' must be refused"
    }
    Assert-MatrixRowScope @{ Name = 'report'; Arguments = @('--no-mft', '--scan-only') }
    Assert-MatrixRowScope @{ Name = 'subcommand'; Arguments = @('tags', '--no-mft', '-p', 'x') }
    Assert-MatrixRowScope @{ Name = 'root-option-before-subcommand'; Arguments = @('--no-mft', 'tags', '--paths', 'x') }
    Assert-MatrixRowScope @{ Name = 'subcommand-without-paths'; Arguments = @('tags', '--no-mft') }
    Assert-MatrixRowScope @{ Name = 'help'; Arguments = @('--help') }
    Assert-MatrixRowScope @{ Name = 'size'; Arguments = @('--db-size') }
    Assert-MatrixRowScope @{ Name = 'check'; Arguments = @('check', 'x') }

    # The shipped rows are scoped, uniquely named, end with the one terminal row, and the first discovering row is the fatal sentinel check.
    $shipped = Get-MatrixRows
    Assert-Equal $shipped.Count (@($shipped | ForEach-Object { $_.Name } | Select-Object -Unique)).Count 'row names are unique'
    $firstDiscovery = $shipped | Where-Object { $_.Arguments -contains '--no-mft' -and -not $_.ContainsKey('Probe') } | Select-Object -First 1
    Assert-True ($firstDiscovery.ContainsKey('Fatal') -and $firstDiscovery.Fatal) 'the first discovering row is the fatal sentinel check'
    Assert-True ($shipped[-1].ContainsKey('Terminal') -and $shipped[-1].Terminal) 'the last row is terminal'

    # --index-cache-status prints the platform notice off Windows, so the shipped row must accept the text this platform prints (issue 878).
    Assert-Equal 'Index cache status' (Get-IndexCacheStatusExpectedText $true) 'the Windows index-cache-status text'
    Assert-Equal 'not applicable on this platform' (Get-IndexCacheStatusExpectedText $false) 'the non-Windows index-cache-status text'
    $cacheStatusRow = $shipped | Where-Object { $_.Name -eq 'index-cache-status' }
    Assert-Equal (Get-IndexCacheStatusExpectedText $IsWindows) ($cacheStatusRow.Contains -join '|') 'the shipped index-cache-status row expects this platform''s text'

    # A failed fixture git command says what happened, even when it printed nothing. The launch is
    # stubbed, so no case waits on a real limit.
    $realMatrixProcess = ${function:Invoke-MatrixProcess}
    $script:fixtureRun = $null
    function Invoke-MatrixProcess {
        param([string]$ExecutablePath, [string[]]$Arguments, [hashtable]$Environment, [int]$TimeoutSeconds)
        $script:fixtureLimit = $TimeoutSeconds
        $script:fixtureRun
    }
    $failureRoot = Join-Path $scratch 'fixture-failure'
    try {
        foreach ($case in @(
                @{ Label = 'silent nonzero exit'; TimedOut = $false; ExitCode = 7; Truncated = $false; Output = ''
                    Expected = 'exit code 7: <no output>' }
                @{ Label = 'timeout'; TimedOut = $true; ExitCode = $null; Truncated = $false; Output = ''
                    Expected = 'timed out after 60 seconds (process tree killed): <no output>' }
                @{ Label = 'truncated output'; TimedOut = $false; ExitCode = 1; Truncated = $true; Output = 'partial text'
                    Detail = 'stdout did not finish within the 10 s drain window; exit not confirmed for 1 process(es) checked from the job snapshot'
                    Expected = 'exit code 1; output capture did not drain, so the captured output is incomplete (stdout did not finish within the 10 s drain window; exit not confirmed for 1 process(es) checked from the job snapshot): partial text' })) {
            $script:fixtureRun = [pscustomobject]@{ ExitCode = $case.ExitCode; TimedOut = $case.TimedOut; OutputTruncated = $case.Truncated; TruncationDetail = $case['Detail']; Combined = $case.Output + "`n" }
            $message = try { $null = New-MatrixFixture -Root $failureRoot -GitPath 'unused.exe'; '' } catch { $_.Exception.Message }
            $expected = "git init -q --bare -b main --template=$(Join-Path $failureRoot 'empty-template') $(Join-Path $failureRoot 'remotes' 'clean.git') failed in ${failureRoot}: $($case.Expected)"
            Assert-Equal $expected $message "fixture command failure, $($case.Label)"
            Assert-Equal 60 $script:fixtureLimit "fixture command limit, $($case.Label)"
        }
    }
    finally {
        Set-Item -Path Function:\Invoke-MatrixProcess -Value $realMatrixProcess
        Remove-Variable fixtureRun -Scope Script
        Remove-Variable fixtureLimit -Scope Script -ErrorAction SilentlyContinue
    }

    # The fixture builds three repositories with the shapes the rows expect, ignoring ambient Git
    # command-scope config overrides, repository/index routing and inherited templates.
    $gitCommand = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    Assert-True ($null -ne $gitCommand) 'git is required for the fixture test'
    $emptyTemplate = Join-Path $scratch 'empty-template'
    $null = New-Item -ItemType Directory -Path $emptyTemplate
    $decoyRemote = Join-Path $scratch 'decoy-remote.git'
    $decoyInit = Invoke-MatrixProcess -ExecutablePath $gitCommand.Source -Arguments @('init', '-q', '--bare', '-b', 'main', "--template=$emptyTemplate", $decoyRemote) -Environment (Get-MatrixGitEnvironment) -TimeoutSeconds 60
    Assert-Equal 0 $decoyInit.ExitCode 'decoy bare remote init'
    $fixtureRoot = Join-Path $scratch 'fixture'
    $inheritedTemplate = Join-Path $scratch 'inherited-template'
    $null = New-Item -ItemType Directory -Path (Join-Path $inheritedTemplate 'hooks')
    $intendedRemote = Join-Path $fixtureRoot 'remotes\clean.git'
    Set-Content -LiteralPath (Join-Path $inheritedTemplate 'config') -Value "[url `"$($decoyRemote.Replace('\', '\\'))`"]`n    pushInsteadOf = $($intendedRemote.Replace('\', '\\'))"
    Set-Content -LiteralPath (Join-Path $inheritedTemplate 'hooks\pre-push') -Value "#!/bin/sh`nexit 0" -NoNewline
    $savedGitOverrides = @{}
    $injectedGitOverrides = @{
        GIT_CONFIG_COUNT = '1'
        GIT_CONFIG_KEY_0 = 'remote.origin.pushurl'
        GIT_CONFIG_VALUE_0 = $decoyRemote
        GIT_CONFIG_PARAMETERS = "'remote.origin.pushurl=$decoyRemote'"
        GIT_DIR = $decoyRemote
        GIT_WORK_TREE = $scratch
        GIT_INDEX_FILE = (Join-Path $scratch 'decoy-index')
        GIT_TEMPLATE_DIR = $inheritedTemplate
    }
    foreach ($name in $injectedGitOverrides.Keys) {
        $savedGitOverrides[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $injectedGitOverrides[$name])
    }
    try {
        $fixture = New-MatrixFixture -Root $fixtureRoot -GitPath $gitCommand.Source
        Assert-Equal 0 @(Get-ChildItem -LiteralPath (Join-Path $decoyRemote 'refs') -Recurse -File).Count 'decoy remote must remain untouched by fixture pushes'
        foreach ($name in @('clean', 'dirty', 'prunable')) {
            Assert-True (Test-Path -LiteralPath (Join-Path $fixture.Repositories "$name\.git")) "fixture repository $name exists"
            Assert-True (Test-Path -LiteralPath (Join-Path $fixtureRoot "remotes\$name.git\refs\heads\main") -PathType Leaf) "fixture remote $name received refs/heads/main"
            foreach ($gitDirectory in @((Join-Path $fixture.Repositories "$name\.git"), (Join-Path $fixtureRoot "remotes\$name.git"))) {
                Assert-True (-not (Get-Content -LiteralPath (Join-Path $gitDirectory 'config') -Raw).Contains('pushInsteadOf')) "inherited template config must not be installed in $gitDirectory"
                Assert-True (-not (Test-Path -LiteralPath (Join-Path $gitDirectory 'hooks\pre-push'))) "inherited template hook must not be installed in $gitDirectory"
            }
        }
        Assert-True (Test-Path -LiteralPath (Join-Path $fixtureRoot 'remotes\clean.git\refs\tags\archive\one') -PathType Leaf) 'fixture remote clean received archive/one tag'
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $scratch 'decoy-index'))) 'decoy index must not be created'
        $cleanTags = Invoke-MatrixProcess -ExecutablePath $gitCommand.Source -Arguments @('-C', $fixture.Clean, 'tag') -Environment (Get-MatrixGitEnvironment) -TimeoutSeconds 60
        Assert-Contains ($cleanTags.Output -replace "\r?\n", ';') 'local/two' 'clean has a local-only tag'
        $dirtyStatus = Invoke-MatrixProcess -ExecutablePath $gitCommand.Source -Arguments @('-C', $fixture.Dirty, 'status', '--porcelain') -Environment (Get-MatrixGitEnvironment) -TimeoutSeconds 60
        Assert-Contains ($dirtyStatus.Output -replace "\r?\n", ';') 'a.txt' 'dirty has a modified tracked file'
        $prunableMerged = Invoke-MatrixProcess -ExecutablePath $gitCommand.Source -Arguments @('-C', $fixture.Prunable, 'branch', '--merged', 'main') -Environment (Get-MatrixGitEnvironment) -TimeoutSeconds 60
        Assert-Contains ($prunableMerged.Output -replace "\r?\n", ';') 'done' 'prunable has a merged branch'
    }
    finally {
        foreach ($name in $savedGitOverrides.Keys) {
            [Environment]::SetEnvironmentVariable($name, $savedGitOverrides[$name])
        }
    }

    $temporaryRoot = Join-Path $scratch '.pr-crew'
    $null = New-Item -ItemType Directory -Path $temporaryRoot -Force
    $matrixScript = Join-Path $scriptsRoot 'cli-verb-matrix.ps1'
    if ($IsWindows) {
        # The whole script against a stub executable whose help lists an option with no row: it must fail
        # naming the option, run no row, and leave no temporary folder behind.
        $stubHelp = Join-Path $scratch 'help.txt'
        Set-Content -LiteralPath $stubHelp -Value "Usage: git-wizard [command] [options]`n`nOptions:`n  -?|-h|--help   Show help.`n  --brand-new-verb   Not in the matrix.`n"
        $stub = Join-Path $scratch 'stub.cmd'
        Set-Content -LiteralPath $stub -Value "@echo off`r`nset GITWIZARD_HOME > ""%~dp0home.txt""`r`nif ""%~1""==""--help"" (type ""%~dp0help.txt"" & exit /b 0)`r`nexit /b 2`r`n"
        $output = & $pwshPath -NoProfile -File $matrixScript -ExecutablePath $stub -TemporaryRoot (Join-Path $temporaryRoot 'inner\..') 2>&1 | Out-String
        Assert-Equal 1 $LASTEXITCODE 'unlisted verb exit code'
        Assert-Contains $output "lists '--brand-new-verb'" 'script reports the unlisted verb'
        Assert-True ($output -notmatch 'PASS\s') 'no row may run after a coverage failure'
        $homePath = (Get-Content -LiteralPath (Join-Path $scratch 'home.txt')).Substring('GITWIZARD_HOME='.Length)
        Assert-Equal $temporaryRoot (Split-Path (Split-Path $homePath)) 'the CLI receives a normalized fixture path for a dot-segment root'
        Assert-Equal 0 @(Get-ChildItem -LiteralPath $temporaryRoot -Force).Count 'the temporary folder is deleted on failure'
        Write-Host 'Windows .cmd integration self-test passed'
    }
    else {
        Write-Host 'SKIP: .cmd integration assertion requires Windows'
    }

    # The fixture builder works when the matrix runs as a script (`& script.ps1`), where its helper
    # functions live in the script scope rather than the global scope (issue 622). Stub Git here;
    # the preceding fixture integration already verifies real repositories.
    $scopeScript = Join-Path $scratch 'fixture-scope.ps1'
    $scopeRoot = Join-Path $scratch 'fixture-scope-root'
    Set-Content -LiteralPath $scopeScript -Value @(
        "param([string]`$Root)",
        "`$ErrorActionPreference = 'Stop'",
        ". '$(Join-Path $scriptsRoot 'cli-verb-matrix.helpers.ps1')'",
        "`$script:fixtureProcessCalls = 0",
        "function Invoke-MatrixProcess { param([string[]]`$Arguments) `$script:fixtureProcessCalls += 1; if (`$Arguments -contains 'init') { `$null = New-Item -ItemType Directory -Path `$Arguments[-1] -Force }; [pscustomobject]@{ ExitCode = 0; TimedOut = `$false; Combined = '' } }",
        ". '$(Join-Path $scriptsRoot 'cli-verb-matrix.rows.ps1')'",
        "`$fixture = New-MatrixFixture -Root `$Root -GitPath 'unused.exe'",
        "Write-Output ('git-stubs:[' + `$script:fixtureProcessCalls + ']')",
        "`$check = New-MatrixFileCheck -Path '{repos}/clean/a.txt'",
        "Write-Output ('file-check:[' + (& `$check @{ repos = `$fixture.Repositories } `$null) + ']')",
        "`$branch = New-MatrixBranchCheck -Repository '{repos}/prunable' -Branch 'done' -ShouldExist `$false",
        "Write-Output ('branch-check:[' + (& `$branch @{ repos = `$fixture.Repositories } `$null) + ']')")
    $null = New-Item -ItemType Directory -Path $scopeRoot -Force
    $scopeOutput = & $pwshPath -NoProfile -Command "& '$scopeScript' -Root '$scopeRoot'" 2>&1 | Out-String
    Assert-Equal 0 $LASTEXITCODE "fixture under script scope: $scopeOutput"
    Assert-True ($scopeOutput -notmatch 'git-stubs:\[0\]') 'fixture under script scope uses the stubbed process boundary'
    Assert-Contains $scopeOutput 'file-check:[]' 'file check resolves the expander under script scope'
    Assert-Contains $scopeOutput 'branch-check:[]' 'branch check resolves the expander under script scope'

    # A working folder under a .pr-crew ancestor is exempt from NotContains, including its actual
    # System.Text.Json spelling. Same-prefix siblings and unrelated paths still fail (issue 638).
    $realMatrixProcess = ${function:Invoke-MatrixProcess}
    $script:matrixStubOutput = ''
    function Invoke-MatrixProcess {
        [pscustomobject]@{ ExitCode = 0; TimedOut = $false; OutputTruncated = $false; Output = $script:matrixStubOutput; Combined = $script:matrixStubOutput + "`n" }
    }
    function Invoke-StubOutputRow([string]$Output, [hashtable]$Context) {
        $script:matrixStubOutput = $Output
        Invoke-MatrixRow -Row @{ Name = 'output'; Arguments = @(); NotContains = @('.pr-crew') } -ExecutablePath 'unused.exe' -Context $Context
    }
    $prCrewRoot = Join-Path $scratch '.pr-crew\gw-verb-matrix-x'
    $prCrewContext = @{ workroot = $prCrewRoot }
    try {
        $scanRows = @(Get-MatrixRows | Where-Object { $_.Name -in 'scan-only-sentinel', 'scan-only-filter' })
        foreach ($workRoot in @('/scratch/matrix-fixture', 'C:\scratch\matrix-fixture')) {
            $separator = if ($workRoot.StartsWith('/')) { '/' } else { '\' }
            $repositories = "$workRoot${separator}repos"
            $context = @{
                workroot = $workRoot
                workname = 'matrix-fixture'
                clean = "$repositories${separator}clean"
                dirty = "$repositories${separator}dirty"
                prunable = "$repositories${separator}prunable"
            }
            foreach ($row in $scanRows) {
                $expected = if ($row.Name -eq 'scan-only-sentinel') {
                    @($context.dirty, $context.prunable, $context.clean)
                } else {
                    @($context.prunable)
                }
                $escaped = "$workRoot-sibling${separator}repos${separator}prunable"
                $cases = @(
                    @{ Label = 'exact fixture paths'; Paths = $expected; Status = 'PASS' }
                    @{ Label = 'missing fixture path'; Paths = @($expected | Select-Object -Skip 1); Status = 'FAIL' }
                    @{ Label = 'same-suffix path outside the fixture'; Paths = @($expected + $escaped); Status = 'FAIL' }
                )
                foreach ($case in $cases) {
                    $script:matrixStubOutput = $case.Paths -join "`n"
                    $result = Invoke-MatrixRow -Row $row -ExecutablePath 'unused.exe' -Context $context
                    Assert-Equal $case.Status $result.Status "issue 812 $($row.Name) $($case.Label) under $workRoot"
                }
            }
        }

        $fixturePath = Join-Path $prCrewRoot 'repos\clean'
        $jsonPath = [System.Text.Json.JsonSerializer]::Serialize[string]($fixturePath)
        $result = Invoke-StubOutputRow "$fixturePath`n$jsonPath" $prCrewContext
        Assert-Equal 'PASS' $result.Status "fixture path under a .pr-crew ancestor is exempt: $($result.Problems -join ';')"

        $encodedRoot = Join-Path $scratch '.pr-crew\a&b'
        $encodedJsonPath = [System.Text.Json.JsonSerializer]::Serialize[string]((Join-Path $encodedRoot 'repos\clean'))
        $result = Invoke-StubOutputRow $encodedJsonPath @{ workroot = $encodedRoot }
        Assert-Equal 'PASS' $result.Status "JSON-escaped fixture path is exempt: $($result.Problems -join ';')"

        $sibling = "$prCrewRoot-sibling\repos\unintended"
        $jsonSibling = [System.Text.Json.JsonSerializer]::Serialize[string]($sibling).Trim('"')
        foreach ($outside in @($sibling, $jsonSibling, 'C:\Users\someone\.pr-crew\repos\other')) {
            $result = Invoke-StubOutputRow $outside $prCrewContext
            Assert-Equal 'FAIL' $result.Status "outside path must fail: $outside"
            Assert-Equal "output contains '.pr-crew'" ($result.Problems -join ';') "outside path diagnostic: $outside"
        }
    }
    finally {
        Set-Item -Path Function:\Invoke-MatrixProcess -Value $realMatrixProcess
        Remove-Variable matrixStubOutput -Scope Script
    }

    # A missing executable exits 2 and creates nothing.
    $output = & $pwshPath -NoProfile -File $matrixScript -ExecutablePath (Join-Path $scratch 'absent.exe') -TemporaryRoot $temporaryRoot 2>&1 | Out-String
    Assert-Equal 2 $LASTEXITCODE 'missing executable exit code'
    Assert-Equal 0 @(Get-ChildItem -LiteralPath $temporaryRoot -Force).Count 'nothing is created for a missing executable'

    Write-Host 'Portable cli-verb-matrix self-tests passed'
    Write-Host 'cli-verb-matrix self-tests passed'
}
finally {
    Stop-MatrixStartedProcesses
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
