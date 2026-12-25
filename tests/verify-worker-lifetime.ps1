#Requires -Version 7.0
# Verifies that worker crashes are reported and that no worker outlives a cancelled or killed host.
param(
    # The test executable built from MtpClr2Bridge.XunitV1.SampleTests.
    [Parameter(Mandatory)]
    [string]$Exe
)

$ErrorActionPreference = 'Stop'
$testName = 'MtpClr2Bridge.XunitV1.SampleTests.WorkerLifetimeTests.RunsRequestedScenario'
$startedProcesses = [Collections.Generic.List[Diagnostics.Process]]::new()

function Start-Scenario([string]$Scenario, [string[]]$Options = @(), [switch]$InProcess) {
    $startInfo = [Diagnostics.ProcessStartInfo]::new((Resolve-Path $Exe).Path)
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.Environment['CLR2_BRIDGE_SCENARIO'] = $Scenario
    $startInfo.Environment['CLR2_BRIDGE_INPROC_WORKER'] = $InProcess ? '1' : '0'
    foreach ($argument in @('--filter-method', $testName, '--progress', 'off', '--no-ansi') + $Options) {
        $startInfo.ArgumentList.Add($argument)
    }

    $process = [Diagnostics.Process]::Start($startInfo)
    $startedProcesses.Add($process)
    [pscustomobject]@{
        Process = $process
        Output = $process.StandardOutput.ReadToEndAsync()
        Error = $process.StandardError.ReadToEndAsync()
    }
}

function Wait-Scenario($Run, [int]$ExpectedExitCode, [int]$TimeoutSeconds = 30) {
    if (-not $Run.Process.WaitForExit($TimeoutSeconds * 1000)) {
        throw "The test run did not end within $TimeoutSeconds seconds."
    }

    $output = $Run.Output.Result + $Run.Error.Result
    if ($Run.Process.ExitCode -ne $ExpectedExitCode) {
        throw "Expected exit code $ExpectedExitCode, got $($Run.Process.ExitCode): $output"
    }

    $output
}

function Wait-ChildProcess([Diagnostics.Process]$Parent, [string]$Name) {
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        $child = Get-CimInstance Win32_Process -Filter "ParentProcessId = $($Parent.Id) AND Name = '$Name'"
        $process = $child ? (Get-Process -Id $child.ProcessId -ErrorAction Ignore) : $null
        if ($process) {
            # Keep the handle open so that the process ID cannot be reused before the cleanup.
            $process.Handle | Out-Null
            $startedProcesses.Add($process)
            return $process
        }

        if ($Parent.HasExited) {
            throw "The parent process exited before $Name was started."
        }

        Start-Sleep -Milliseconds 250
    }

    throw "$Name was not started."
}

function Assert-Contains([string]$Output, [string[]]$Expected) {
    foreach ($text in $Expected) {
        if (-not $Output.Contains($text)) {
            throw "Expected '$text' in the output: $Output"
        }
    }
}

function Assert-Exits([Diagnostics.Process]$Process, [string]$Reason) {
    if (-not $Process.WaitForExit(10000)) {
        throw "$($Process.ProcessName) was still running after $Reason."
    }
}

try {
    Write-Host 'Environment.Exit in a test'
    $output = Wait-Scenario (Start-Scenario 'exit') -ExpectedExitCode 2
    Assert-Contains $output $testName, 'Exit code: 3 '

    Write-Host 'Unhandled exception on another thread'
    $output = Wait-Scenario (Start-Scenario 'thread-exception') -ExpectedExitCode 2
    Assert-Contains $output $testName, 'Thrown on another thread'

    foreach ($inProcess in $false, $true) {
        $mode = $inProcess ? 'in-process' : 'separate'

        Write-Host "Timeout while a test hangs ($mode worker)"
        $run = Start-Scenario 'hang' '--timeout', '5s' -InProcess:$inProcess
        $hostProcess = Wait-ChildProcess $run.Process 'MtpClr2Bridge.XunitV1.Host.exe'
        $worker = $inProcess ? $run.Process : (Wait-ChildProcess $hostProcess 'MtpClr2Bridge.XunitV1.Worker.exe')
        Wait-Scenario $run -ExpectedExitCode 3 | Out-Null
        Assert-Exits $worker 'the timeout'

        Write-Host "Host killed while a test hangs ($mode worker)"
        $run = Start-Scenario 'hang' -InProcess:$inProcess
        $hostProcess = Wait-ChildProcess $run.Process 'MtpClr2Bridge.XunitV1.Host.exe'
        $worker = $inProcess ? $run.Process : (Wait-ChildProcess $hostProcess 'MtpClr2Bridge.XunitV1.Worker.exe')
        # Give the worker time to enter the hanging test.
        Start-Sleep -Seconds 3
        $hostProcess.Kill()
        Assert-Exits $worker 'the host was killed'
    }
}
finally {
    # Do not leave hanging processes behind when a check fails.
    foreach ($process in $startedProcesses) {
        try {
            if (-not $process.HasExited) {
                $process.Kill($true)
            }
        }
        catch {
            # The process may be exiting already. An exception here would hide the failed check.
            Write-Warning "Could not end process $($process.Id): $_"
        }
    }
}
