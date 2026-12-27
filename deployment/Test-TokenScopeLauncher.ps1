[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$RuntimeDirectory,
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory,
    [string]$AppDirectory,
    [ValidateSet('all', 'early-exit', 'diagnostics', 'real-app', 'worker-race')]
    [string]$Case = 'all'
)

$ErrorActionPreference = 'Stop'
$runtimeSource = (Resolve-Path -LiteralPath $RuntimeDirectory).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw 'Use a new output directory; existing evidence is not overwritten.'
}
[void][IO.Directory]::CreateDirectory($output)
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$launcherSource = Join-Path $PSScriptRoot 'Start-TokenScope.ps1'
$results = [Collections.Generic.List[object]]::new()
$ownedLaunchers = [Collections.Generic.List[object]]::new()
$service = $null

function Assert-That([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-Case([string]$Name, [scriptblock]$Action) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $evidence = & $Action
        $results.Add([pscustomobject]@{ name = $Name; status = 'passed'; durationMs = $watch.ElapsedMilliseconds; evidence = $evidence })
        Write-Output ('PASS ' + $Name)
    } catch {
        $results.Add([pscustomobject]@{ name = $Name; status = 'failed'; durationMs = $watch.ElapsedMilliseconds; error = $_.Exception.Message })
        Write-Output ('FAIL ' + $Name + ': ' + $_.Exception.Message)
    }
}

function New-Fixture([string]$Name, [switch]$RealApp) {
    $root = Join-Path $output $Name
    [void][IO.Directory]::CreateDirectory($root)
    Copy-Item -LiteralPath $launcherSource -Destination $root
    Copy-Item -LiteralPath $runtimeSource -Destination (Join-Path $root 'dotnet') -Recurse
    if ($RealApp) {
        Copy-Item -LiteralPath (Resolve-Path -LiteralPath $AppDirectory).Path -Destination (Join-Path $root 'app-current') -Recurse
        [void][IO.Directory]::CreateDirectory((Join-Path $root 'sessions'))
        [void][IO.Directory]::CreateDirectory((Join-Path $root 'data'))
        [IO.File]::WriteAllText((Join-Path $root 'data\settings.json'), '{"schemaVersion":2,"codexOtelEnabled":false,"startMinimized":true}')
        $workerRoot = Join-Path $root 'claude-attribution'
        [void][IO.Directory]::CreateDirectory($workerRoot)
        foreach ($file in @('claude_account_reconciler.py', 'claude_desktop_run_evidence.py')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $workerRoot
        }
    } else {
        [void][IO.Directory]::CreateDirectory((Join-Path $root 'app-current'))
        [IO.File]::WriteAllText((Join-Path $root 'app-current\TokenScope.dll'), 'not a managed assembly')
    }
    return $root
}

function Start-Launcher([string]$Root, [string]$Name, [switch]$Isolated) {
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + (Join-Path $Root 'Start-TokenScope.ps1') + '"'), '-Background')
    if ($Isolated) {
        $arguments += @('-IsolatedInstance', '-SessionsRoot', ('"' + (Join-Path $Root 'sessions') + '"'))
    }
    $process = Start-Process -FilePath $windowsPowerShell -ArgumentList $arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $output ($Name + '.stdout.log')) `
        -RedirectStandardError (Join-Path $output ($Name + '.stderr.log'))
    # Start-Process -PassThru reports ExitCode only when the handle was opened before exit.
    $null = $process.Handle
    $ownedLaunchers.Add($process)
    return $process
}

function Wait-Launcher([object]$Process, [int]$Milliseconds = 30000) {
    Assert-That ($Process.WaitForExit($Milliseconds)) 'Launcher did not finish within the test deadline.'
    $Process.Refresh()
    Assert-That ($Process.ExitCode -eq 0) ('Launcher exited with code ' + $Process.ExitCode + '.')
}

function Get-HealthyOwner([string]$Root) {
    $record = Get-Content -LiteralPath (Join-Path $Root 'data\dashboard-endpoint.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $address = [uri]$record.url
    Assert-That ($address.Scheme -eq 'http' -and $address.Host -eq '127.0.0.1') 'Endpoint was not local HTTP.'
    Assert-That ($address.Port -ne 48271) 'An isolated launch reused the installed browser origin.'
    $owner = Get-Process -Id $record.processId -ErrorAction Stop
    $command = (Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $owner.Id)).CommandLine
    Assert-That ($command.Contains((Join-Path $Root 'app-current\TokenScope.dll')) -and $command.Contains('--isolated-instance')) 'Endpoint owner was not the isolated fixture service.'
    $health = Invoke-RestMethod -Uri ($address.GetLeftPart([UriPartial]::Authority) + '/health') -TimeoutSec 3
    Assert-That ($health.status -eq 'ok') 'Isolated service health was not ok.'
    return $owner
}

try {
    if ($Case -in @('all', 'early-exit')) {
        Invoke-Case 'runtime failure is reported before the old 60-second timeout' {
            $root = New-Fixture 'invalid-assembly'
            $process = Start-Launcher $root 'invalid-assembly'
            Assert-That ($process.WaitForExit(12000)) 'Child runtime exited, but the launcher still waited instead of reporting the failure.'
            $process.Refresh()
            Assert-That ($process.ExitCode -ne 0) 'Invalid assembly was reported as a successful launch.'
            $diagnostic = Get-Content -LiteralPath (Join-Path $root 'data\startup.log') -Raw -Encoding UTF8
            Assert-That ($diagnostic -match 'service-exited' -and $diagnostic -match 'exitCode=') 'Startup diagnostics omitted the child exit.'
            Assert-That ((Get-Item -LiteralPath (Join-Path $root 'data\startup.stderr.log')).Length -gt 0) 'Runtime stderr was not retained.'
            Assert-That ($diagnostic -notmatch 'exitCode=\s*(\r?\n|$)') 'The child exit code was logged as an empty value.'
            $status = Get-Content -LiteralPath (Join-Path $root 'data\startup-status.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert-That ($status.lastAttempt.outcome -eq 'failed' -and $status.lastFailure.failureKind -eq 'service_exited') 'startup-status.json did not record the failed launch.'
            Assert-That ($status.lastAttempt.exitCodeKnown -and $status.lastAttempt.exitCode -ne 0) 'The failed launch recorded an unknown or zero exit code.'
            Assert-That ($status.lastAttempt.message -notmatch '代码 0') 'A failed launch was reported as exit code 0.'
            [pscustomobject]@{ childExitWasReported = $true; launcherExitCode = $process.ExitCode; recordedExitCode = $status.lastAttempt.exitCode }
        }
    }

    if ($Case -in @('all', 'diagnostics')) {
        Invoke-Case 'policy refusal is actionable and URL fragments stay out of diagnostics' {
            $tokens = $null
            $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseFile($launcherSource, [ref]$tokens, [ref]$errors)
            Assert-That ($errors.Count -eq 0) 'Launcher has syntax errors.'
            foreach ($name in @('Protect-TokenScopeDiagnosticText', 'Get-TokenScopeStartupFailure')) {
                $function = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
                Assert-That ($null -ne $function) ('Missing diagnostic behavior: ' + $name)
                Invoke-Expression $function.Extent.Text
            }
            foreach ($name in @('Get-TokenScopeExitCodeText', 'Get-TokenScopeFailureKind')) {
                $function = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true)
                Assert-That ($null -ne $function) ('Missing diagnostic behavior: ' + $name)
                Invoke-Expression $function.Extent.Text
            }
            $errorText = 'FileLoadException: blocked by policy (0x800711C7) http://127.0.0.1:48271/#private-fixture-token'
            $message = Get-TokenScopeStartupFailure -ExitCode -532462766 -Diagnostics 'C:\fixture\data\startup.log' -ErrorText $errorText
            Assert-That ($message -match '0x800711C7' -and $message -match '签名') 'Policy refusal did not identify its cause and trusted-signing remedy.'
            Assert-That ($message -match '2 小时' -and $message -notmatch '组织设备') 'Policy refusal did not give the personal-device retry guidance.'
            Assert-That ((Get-TokenScopeFailureKind $message) -eq 'code_integrity_blocked') 'Policy refusal was not classified as a Code Integrity block.'
            $unknown = Get-TokenScopeStartupFailure -ExitCode $null -Diagnostics 'C:\fixture\data\startup.log' -ErrorText 'Unhandled exception.'
            Assert-That ($unknown -match '未知' -and $unknown -notmatch '代码 0' -and $unknown -notmatch '退出码 0') 'A missing exit code was reported as 0.'
            $crashed = Get-TokenScopeStartupFailure -ExitCode -532462766 -Diagnostics 'C:\fixture\data\startup.log' -ErrorText 'Unhandled exception.'
            Assert-That ($crashed -match '0xE0434352') 'A negative runtime exit code was not shown with its HRESULT form.'
            $safe = Protect-TokenScopeDiagnosticText $errorText
            Assert-That (-not $safe.Contains('private-fixture-token')) 'A URL fragment leaked into diagnostics.'
            [pscustomobject]@{ policyHresult = '0x800711C7'; privateFragmentWasRedacted = $true }
        }
    }

    if ($Case -in @('all', 'real-app')) {
        if ([string]::IsNullOrWhiteSpace($AppDirectory)) { throw '-AppDirectory is required for real-app checks.' }
        $root = New-Fixture 'isolated-app' -RealApp
        Invoke-Case 'concurrent cold starts create one healthy isolated service' {
            $first = Start-Launcher $root 'cold-first' -Isolated
            $second = Start-Launcher $root 'cold-second' -Isolated
            Wait-Launcher $first
            Wait-Launcher $second
            $script:service = Get-HealthyOwner $root
            $launches = @(Get-Content -LiteralPath (Join-Path $root 'data\startup.log') -Encoding UTF8 | Where-Object { $_ -match 'service-started processId=' })
            Assert-That ($launches.Count -eq 1) 'Concurrent launchers started more than one service process.'
            $status = Get-Content -LiteralPath (Join-Path $root 'data\startup-status.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $outcomes = @($status.recent | ForEach-Object { $_.outcome })
            Assert-That (($outcomes -join ',') -eq 'reused,ready') 'The concurrent launch receipts were lost or out of order.'
            [pscustomobject]@{ serviceProcessId = $service.Id; launcherProcessIds = @($first.Id, $second.Id); serviceLaunchCount = $launches.Count; recordedOutcomes = $outcomes }
        }
        Invoke-Case 'service outlives its startup shells and warm opens reuse its owner' {
            Assert-That ($null -ne $service) 'Cold start did not produce a service.'
            Start-Sleep -Seconds 2
            $before = Get-HealthyOwner $root
            $warm = Start-Launcher $root 'warm-open' -Isolated
            Wait-Launcher $warm
            $after = Get-HealthyOwner $root
            Assert-That ($before.Id -eq $after.Id -and $after.Id -eq $service.Id) 'Warm open replaced the existing service.'
            $status = Get-Content -LiteralPath (Join-Path $root 'data\startup-status.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert-That ($status.lastAttempt.outcome -eq 'reused' -and $status.lastAttempt.serviceProcessId -eq $service.Id) 'startup-status.json did not record the warm reuse.'
            Assert-That (@($status.recent | Where-Object { $_.outcome -eq 'ready' }).Count -eq 1) 'startup-status.json did not keep exactly one cold-start success.'
            [pscustomobject]@{ originalOwner = $before.Id; warmOwner = $after.Id; warmLauncherExitCode = $warm.ExitCode; recordedOutcomes = @($status.recent | ForEach-Object { $_.outcome }) }
        }
        Invoke-Case 'the packaged account reconciler follows the isolated owner and survives warm opens' {
            Assert-That ($null -ne $service) 'Cold start did not produce a service.'
            $statusPath = Join-Path $root 'data\claude-attribution-status.json'
            $deadline = [DateTime]::UtcNow.AddSeconds(12)
            do {
                if (Test-Path -LiteralPath $statusPath) {
                    $status = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($status.serverPid -eq $service.Id -and $status.workerPid) { break }
                }
                Start-Sleep -Milliseconds 200
            } until ([DateTime]::UtcNow -ge $deadline)
            Assert-That ($status.serverPid -eq $service.Id -and $status.workerPid) 'The reconciler did not attach to the isolated owner.'
            $workerPath = Join-Path $root 'claude-attribution\claude_account_reconciler.py'
            $workers = @(Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($workerPath) })
            Assert-That ($workers.Count -eq 1 -and $workers[0].ProcessId -eq $status.workerPid) 'Concurrent or warm starts left duplicate account reconcilers.'
            [pscustomobject]@{ serverProcessId = $status.serverPid; workerProcessId = $status.workerPid; workerCount = $workers.Count }
        }
    }

    if ($Case -in @('all', 'worker-race')) {
        if ([string]::IsNullOrWhiteSpace($AppDirectory)) { throw '-AppDirectory is required for worker-race checks.' }
        $root = New-Fixture 'worker-race' -RealApp
        Invoke-Case 'two concurrent cold launchers and one warm launcher start exactly one worker before its status exists' {
            $workerRoot = Join-Path $root 'claude-attribution'
            $worker = Join-Path $workerRoot 'claude_account_reconciler.py'
            Move-Item -LiteralPath $worker -Destination (Join-Path $workerRoot 'claude_account_reconciler_real.py')
            $harness = @'
from pathlib import Path
import os
import runpy
import time

root = Path(__file__).resolve().parent
with (root / "worker-starts.txt").open("a", encoding="utf-8") as out:
    out.write(f"{os.getpid()}\n")
go = root / "worker-release"
deadline = time.monotonic() + 45
while not go.exists():
    if time.monotonic() >= deadline:
        raise SystemExit("test did not release worker")
    time.sleep(0.04)
runpy.run_path(str(root / "claude_account_reconciler_real.py"), run_name="__main__")
'@
            [IO.File]::WriteAllText($worker, $harness, [Text.UTF8Encoding]::new($false))
            $first = Start-Launcher $root 'race-cold-1' -Isolated
            $second = Start-Launcher $root 'race-cold-2' -Isolated
            Wait-Launcher $first
            Wait-Launcher $second
            $owner = Get-HealthyOwner $root
            $third = Start-Launcher $root 'race-warm' -Isolated
            Wait-Launcher $third
            Assert-That ((Get-HealthyOwner $root).Id -eq $owner.Id) 'The warm launcher replaced the isolated service.'
            $statusPath = Join-Path $root 'data\claude-attribution-status.json'
            Assert-That (-not (Test-Path -LiteralPath $statusPath)) 'The worker race was not exercised before the first status.'
            $processes = @(Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($worker) })
            Assert-That ($processes.Count -eq 1) ('Expected one worker blocked at its startup gate; saw ' + $processes.Count + '.')
            [IO.File]::WriteAllText((Join-Path $workerRoot 'worker-release'), '')
            $status = $null
            $deadline = [DateTime]::UtcNow.AddSeconds(12)
            do {
                if (Test-Path -LiteralPath $statusPath) {
                    $status = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($status.serverPid -eq $owner.Id -and $status.workerPid -eq $processes[0].ProcessId) { break }
                }
                Start-Sleep -Milliseconds 200
            } until ([DateTime]::UtcNow -ge $deadline)
            Assert-That ($status.serverPid -eq $owner.Id -and $status.workerPid -eq $processes[0].ProcessId) 'The sole worker did not publish real attribution status.'
            $starts = @(Get-Content -LiteralPath (Join-Path $workerRoot 'worker-starts.txt'))
            Assert-That ($starts.Count -eq 1 -and [int]$starts[0] -eq $status.workerPid) 'More than one worker actually started.'
            [pscustomobject]@{ serviceProcessId = $owner.Id; workerProcessId = $status.workerPid; starts = $starts.Count; launchers = 3; statusWasInitiallyAbsent = $true }
        }
    }
} finally {
    foreach ($process in $ownedLaunchers) {
        $process.Refresh()
        if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    }
    # Only fixture owners carrying both the exact candidate DLL and isolation flag are stopped.
    foreach ($fixture in 'isolated-app', 'worker-race') {
        $fixtureDll = Join-Path $output "$fixture\app-current\TokenScope.dll"
        Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" | Where-Object {
            $_.CommandLine -and $_.CommandLine.Contains($fixtureDll) -and $_.CommandLine.Contains('--isolated-instance')
        } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
        $fixtureWorker = Join-Path $output "$fixture\claude-attribution\claude_account_reconciler.py"
        Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" | Where-Object {
            $_.CommandLine -and $_.CommandLine.Contains($fixtureWorker)
        } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    }
    $failed = @($results | Where-Object { $_.status -eq 'failed' }).Count
    [pscustomobject]@{
        observedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        status = if ($failed -eq 0 -and $results.Count -gt 0) { 'passed' } else { 'failed' }
        total = $results.Count
        failed = $failed
        results = @($results)
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding UTF8
}
if (@($results | Where-Object { $_.status -eq 'failed' }).Count -gt 0) { exit 1 }
