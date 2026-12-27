param(
    [switch]$Background,
    [switch]$IsolatedInstance,
    [string]$SessionsRoot,
    [Guid]$DesktopRequest = [Guid]::Empty
)
$ErrorActionPreference = 'Stop'
$env:DOTNET_ROOT = Join-Path $PSScriptRoot 'dotnet'
$env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$chromeCandidates = @(
    (Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Google\Chrome\Application\chrome.exe'),
    (Join-Path $env:LOCALAPPDATA 'Google\Chrome\Application\chrome.exe')
)
$chromePath = $chromeCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
$env:TOKENSCOPE_BROWSER_PATH = $chromePath
$env:TOKENSCOPE_ENDPOINT_FILE = Join-Path $PSScriptRoot 'data\dashboard-endpoint.json'
$runtimePath = Join-Path $PSScriptRoot 'dotnet\dotnet.exe'
$appPath = Join-Path $PSScriptRoot 'app-current\TokenScope.dll'
$dataPath = Join-Path $PSScriptRoot 'data'
$diagnosticPath = Join-Path $dataPath 'startup.log'
$stdoutPath = Join-Path $dataPath 'startup.stdout.log'
$stderrPath = Join-Path $dataPath 'startup.stderr.log'
$startupLock = $null
$lastReadinessFailure = '尚未发布服务地址。'
# Every launch attempt is recorded in data\startup-status.json (latest attempt,
# last success, last failure, recent history) so the dashboard and diagnostics
# can explain why an earlier start failed. Writing it never blocks a launch.
$statusPath = Join-Path $dataPath 'startup-status.json'
$attemptStartedAt = [DateTimeOffset]::UtcNow
$launchedService = $null
$launchOutcome = 'failed'

# A desktop child can retain an inherited stdout/stderr handle after the
# service has exited. Never rotate or truncate a log still held by that child.
function Get-TokenScopeOutputPath([string]$Path) {
    foreach ($suffix in @('', '.alternate', '.alternate2', '.alternate3')) {
        $candidate = $Path + $suffix
        $busy = $false
        foreach ($file in @($candidate, ($candidate + '.previous'))) {
            if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { continue }
            try {
                $stream = [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
                $stream.Dispose()
            } catch [IO.IOException] {
                if (($_.Exception.HResult -band 0xffff) -notin @(32, 33)) { throw }
                $busy = $true
                break
            }
        }
        if (-not $busy) { return $candidate }
    }
    throw '启动输出日志均被占用。'
}

function Protect-TokenScopeDiagnosticText([string]$Text) {
    return [regex]::Replace($Text, '(https?://[^\s"''<>#]+)#[^\s"''<>]*', '$1#[REDACTED]')
}

function Write-StartupDiagnostic([string]$Message) {
    $line = [DateTimeOffset]::UtcNow.ToString('O') + ' ' + (Protect-TokenScopeDiagnosticText $Message)
    Add-Content -LiteralPath $diagnosticPath -Value $line -Encoding UTF8
}

function Get-TokenScopeExitCodeText([object]$ExitCode) {
    # Start-Process -PassThru only reports ExitCode when the process handle was
    # opened before exit. A missing value is unknown, never "0".
    if ($null -eq $ExitCode -or [string]::IsNullOrWhiteSpace([string]$ExitCode)) {
        return '未知（未能读取进程退出码）'
    }
    $code = [int64]$ExitCode
    if ($code -lt 0 -or $code -gt 0xFFFF) {
        return ('{0}（0x{1:X8}）' -f $code, ([int64]$code -band 0xFFFFFFFFL))
    }
    return [string]$code
}

function Get-TokenScopeStartupFailure([object]$ExitCode, [string]$Diagnostics, [string]$ErrorText) {
    if ($ErrorText -match '0x800711[cC]7|应用程序控制策略|application control policy|Enterprise signing level') {
        return 'Windows 智能应用控制暂时没有放行这个 TokenScope 版本（0x800711C7）。原因：TokenScope 的程序文件没有受信签名，Windows 会向微软云端查询它的信誉，同一个文件也可能这次被拒、下次放行。按本机实测经验（不是微软的保证），放行结论约 24 小时后会重新判定，被拒结论会在本机保留约 2 小时，所以几分钟内重试通常无效，建议约 2 小时后再打开。这不是 TokenScope 文件损坏，也请不要关闭智能应用控制。彻底解决需要为 TokenScope 做受信签名，这需要您来决定。诊断：' + $Diagnostics
    }
    return 'TokenScope 服务启动后退出（退出码 ' + (Get-TokenScopeExitCodeText $ExitCode) + '）。诊断：' + $Diagnostics
}

function Get-TokenScopeCodeIntegrityEvidence([DateTimeOffset]$Since) {
    # Read-only: recent Code Integrity refusals of files under this install.
    try {
        $root = $PSScriptRoot
        if ($root.Length -gt 2 -and $root[1] -eq ':') { $root = $root.Substring(2) }
        $events = Get-WinEvent -FilterHashtable @{
            LogName = 'Microsoft-Windows-CodeIntegrity/Operational'; Id = @(3077, 3033)
            StartTime = $Since.LocalDateTime.AddMinutes(-1)
        } -MaxEvents 50 -ErrorAction Stop
        return @($events | Where-Object {
                $_.Message -and $_.Message.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0
            } | Select-Object -First 10 | ForEach-Object {
                $loaded = [regex]::Match($_.Message, 'load\s+(\S+?\.(?:dll|exe))', 'IgnoreCase').Groups[1].Value
                [ordered]@{
                    time = $_.TimeCreated.ToUniversalTime().ToString('o')
                    id = $_.Id
                    file = if ($loaded) { Split-Path -Leaf $loaded } else { $null }
                }
            })
    } catch {
        return @()
    }
}

function Write-TokenScopeStartupStatus([System.Collections.Specialized.OrderedDictionary]$Attempt) {
    try {
        $previous = $null
        if (Test-Path -LiteralPath $statusPath) {
            $previous = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        $succeeded = $Attempt.outcome -in @('ready', 'reused')
        $recent = @($Attempt)
        if ($previous -and $previous.recent) { $recent += @($previous.recent | Select-Object -First 19) }
        $document = [ordered]@{
            schemaVersion = 1
            writer = 'Start-TokenScope.ps1'
            updatedAt = [DateTimeOffset]::UtcNow.ToString('o')
            lastAttempt = $Attempt
            lastSuccess = if ($succeeded) { $Attempt } elseif ($previous) { $previous.lastSuccess } else { $null }
            lastFailure = if (-not $succeeded) { $Attempt } elseif ($previous) { $previous.lastFailure } else { $null }
            recent = $recent
        }
        $json = $document | ConvertTo-Json -Depth 8
        $temporary = $statusPath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        [IO.File]::WriteAllText($temporary, $json, [Text.UTF8Encoding]::new($false))
        if (Test-Path -LiteralPath $statusPath) {
            [IO.File]::Replace($temporary, $statusPath, [NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $statusPath)
        }
    } catch {
        try { Write-StartupDiagnostic ('startup-status-write-failed ' + $_.Exception.Message) } catch { }
    }
}

function New-TokenScopeStartupAttempt([string]$Outcome, [string]$FailureKind, [object]$ExitCode, [string]$Message) {
    $finishedAt = [DateTimeOffset]::UtcNow
    $evidence = @()
    $retryAfter = $null
    if ($FailureKind -eq 'code_integrity_blocked') {
        $evidence = @(Get-TokenScopeCodeIntegrityEvidence $attemptStartedAt)
        $retryAfter = $finishedAt.AddMinutes(125).ToString('o')
    }
    return [ordered]@{
        attemptId = if ($DesktopRequest -ne [Guid]::Empty) { $DesktopRequest.ToString('N') } else { [Guid]::NewGuid().ToString('N') }
        desktopHandoff = ($DesktopRequest -ne [Guid]::Empty)
        startedAt = $attemptStartedAt.ToString('o')
        finishedAt = $finishedAt.ToString('o')
        elapsedMs = [int64]($finishedAt - $attemptStartedAt).TotalMilliseconds
        mode = if ($Background) { 'background' } else { 'interactive' }
        isolatedInstance = [bool]$IsolatedInstance
        outcome = $Outcome
        failureKind = if ($FailureKind) { $FailureKind } else { $null }
        exitCode = if ($null -ne $ExitCode -and -not [string]::IsNullOrWhiteSpace([string]$ExitCode)) { [int64]$ExitCode } else { $null }
        exitCodeKnown = $null -ne $ExitCode -and -not [string]::IsNullOrWhiteSpace([string]$ExitCode)
        exitCodeText = if ($Outcome -eq 'failed' -and $FailureKind -eq 'service_exited') { Get-TokenScopeExitCodeText $ExitCode } else { $null }
        serviceProcessId = if ($launchedService) { $launchedService.Id } else { $null }
        message = if ($Message) { Protect-TokenScopeDiagnosticText $Message } else { $null }
        retryAfter = $retryAfter
        codeIntegrityEvents = $evidence
        claudeConfigDir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { $null }
        diagnosticPath = $diagnosticPath
    }
}

function Get-TokenScopeLastSuccessText {
    try {
        $status = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($status.lastSuccess -and $status.lastSuccess.finishedAt) {
            $at = [DateTimeOffset]::Parse($status.lastSuccess.finishedAt).ToLocalTime()
            return '上次成功启动：' + $at.ToString('yyyy-MM-dd HH:mm') + '。'
        }
        return '没有找到此前成功启动的记录。'
    } catch {
        return $null
    }
}

function Get-TokenScopeFailureKind([string]$Message) {
    if ($Message -match '0x800711[cC]7|应用程序控制策略|application control policy|Enterprise signing level|智能应用控制') { return 'code_integrity_blocked' }
    if ($Message -match '安装文件缺失') { return 'missing_files' }
    if ($Message -match '另一次 TokenScope 启动仍未完成') { return 'startup_lock_timeout' }
    if ($Message -match '60 秒内未就绪') { return 'readiness_timeout' }
    if ($Message -match '服务启动后退出') { return 'service_exited' }
    if ($Message -match '未找到 Google Chrome') { return 'browser_missing' }
    return 'launcher_error'
}

function Get-ReadyTokenScopeEndpoint {
    try {
        $candidate = Get-Content -LiteralPath $env:TOKENSCOPE_ENDPOINT_FILE -Raw -Encoding UTF8 | ConvertFrom-Json
        $owner = Get-Process -Id $candidate.processId -ErrorAction Stop
        $address = [uri]$candidate.url
        $ownerCommand = (Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $owner.Id)).CommandLine
        if ($owner.Path -ne $runtimePath -or -not $ownerCommand -or
            $ownerCommand.IndexOf($appPath, [StringComparison]::OrdinalIgnoreCase) -lt 0 -or
            $address.Scheme -ne 'http' -or $address.Host -ne '127.0.0.1') {
            $script:lastReadinessFailure = '保存的服务地址不属于此安装目录的本地运行实例。'
            return
        }
        $healthUrl = $address.GetLeftPart([System.UriPartial]::Authority) + '/health'
        $health = Invoke-RestMethod -Uri $healthUrl -TimeoutSec 2
        if ($health.status -eq 'ok') { return $address }
        $script:lastReadinessFailure = '服务健康检查未通过。'
    } catch {
        $script:lastReadinessFailure = Protect-TokenScopeDiagnosticText $_.Exception.Message
    }
}

function Start-ClaudeAccountReconciler([int]$ServerPid) {
    $worker = Join-Path $PSScriptRoot 'claude-attribution\claude_account_reconciler.py'
    $db = Join-Path $dataPath 'claude-code.db'
    if (!(Test-Path -LiteralPath $worker -PathType Leaf)) { return }
    $lease = $null
    try {
        # Shared with ClaudeAttributionWorkerSupervisor. The worker's status
        # does not exist when simultaneous cold launchers first need a PID.
        try {
            $lease = [IO.File]::Open((Join-Path $dataPath '.claude-attribution-start.lock'), [IO.FileMode]::OpenOrCreate,
                [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        } catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -in @(32, 33)) { return }
            throw
        }
        if ($lease.Length -gt 0) {
            $reader = [IO.StreamReader]::new($lease, [Text.Encoding]::UTF8, $true, 1024, $true)
            try { $receipt = $reader.ReadToEnd() | ConvertFrom-Json -ErrorAction SilentlyContinue }
            finally { $reader.Dispose() }
            if ($receipt.workerPid -gt 0 -and $receipt.startedUtcTicks) {
                $claimed = Get-Process -Id ([int]$receipt.workerPid) -ErrorAction SilentlyContinue
                if ($claimed -and $claimed.ProcessName -like 'python*' -and
                    $claimed.StartTime.ToUniversalTime().Ticks -eq [long]$receipt.startedUtcTicks) { return }
            }
        }
        $statusFile = Join-Path $dataPath 'claude-attribution-status.json'
        if (Test-Path -LiteralPath $statusFile) {
            $status = Get-Content -LiteralPath $statusFile -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($status.serverPid -eq $ServerPid -and $status.workerPid) {
                $workerProcess = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + [int]$status.workerPid)
                if ($workerProcess.CommandLine -and $workerProcess.CommandLine.Contains($worker)) { return }
            }
        }
        $python = Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
        $arguments = @('-B', ('"' + $worker + '"'), ('"' + $db + '"'), '--server-pid', [string]$ServerPid,
            '--endpoint', ('"' + $env:TOKENSCOPE_ENDPOINT_FILE + '"'))
        $started = Start-Process -FilePath $python.Source -ArgumentList $arguments -WorkingDirectory (Split-Path $worker) -WindowStyle Hidden -PassThru
        try {
            $receipt = @{ workerPid = $started.Id; startedUtcTicks = $started.StartTime.ToUniversalTime().Ticks }
            $bytes = [Text.Encoding]::UTF8.GetBytes(($receipt | ConvertTo-Json -Compress))
            $lease.SetLength(0)
            $lease.Position = 0
            $lease.Write($bytes, 0, $bytes.Length)
            $lease.Flush()
        } finally {
            $started.Dispose()
        }
    } catch {
        Write-Warning 'Claude 账户证据采集暂未启动。TokenScope 仪表盘仍可打开。'
    } finally {
        if ($lease) { $lease.Dispose() }
    }
}

# The service, collector and guard must have a different lifetime from a
# terminal session. A CREATE_BREAKAWAY_FROM_JOB child can still be in an
# outer job. Delegate the whole ordinary launch to the desktop before taking
# the startup lock. Keep fixture, custom-root and production paths unchanged.
function Invoke-DesktopLaunch([string]$GuardPath) {
    $python = Get-Command python.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $python) {
        if ($DesktopRequest -ne [Guid]::Empty) { throw '无法验证桌面启动进程。' }
        Write-Warning '找不到 Python；无法验证日用监测是否独立，也无法自动恢复。请直接从桌面打开日用入口。'
        return $false
    }
    $hostScope = & $python.Source -IB $GuardPath --lifetime $PID
    if ($LASTEXITCODE -ne 0 -or $hostScope -notin @('desktop','job')) {
        throw '无法核对启动进程的归属。请从 Windows 桌面重新启动 TokenScope。'
    }
    if ($hostScope -eq 'desktop') { return $false }
    if ($DesktopRequest -ne [Guid]::Empty) {
        throw '桌面启动仍受临时任务组控制，已停止重复转发。'
    }

    $request = [Guid]::NewGuid().ToString('N')
    # SWC_DESKTOP=8, SWFO_NEEDDISPATCH=1. This is Explorer's desktop
    # document, not the in-process Shell.Application object or a folder tab.
    $shell = New-Object -ComObject Shell.Application
    $loc = 0; $root = $null; $hwnd = 0
    $desktop = $shell.Windows().FindWindowSW([ref]$loc, [ref]$root, 8, [ref]$hwnd, 1)
    if (-not $desktop -or -not $hwnd) { throw '没有可用于常驻监测的 Windows 桌面。' }
    $exe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $argsLine = '-NoProfile -WindowStyle Hidden'
    if ((Get-ExecutionPolicy) -eq 'Bypass') { $argsLine += ' -ExecutionPolicy Bypass' }
    $argsLine += ' -File "' + $PSCommandPath + '" -IsolatedInstance -DesktopRequest ' + $request
    if ($Background) { $argsLine += ' -Background' }
    $desktop.Document.Application.ShellExecute($exe, $argsLine, $PSScriptRoot, 'open', 0)

    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 90) {
        Start-Sleep -Milliseconds 250
        try {
            $receipt = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 -ErrorAction Stop | ConvertFrom-Json
        } catch [IO.IOException] { continue }
          catch [System.Management.Automation.ItemNotFoundException] { continue }
        $result = $receipt.recent | Where-Object { $_.attemptId -eq $request } | Select-Object -First 1
        if (-not $result) { continue }
        if ($result.outcome -notin @('ready','reused')) {
            if ($result.failureKind -eq 'code_integrity_blocked') { exit 2 }
            throw '日用桌面启动失败，请检查 data\startup.log。'
        }
        if (-not (Get-ReadyTokenScopeEndpoint)) { throw '桌面启动的日用服务未通过健康检查。' }
        $lifetime = & $python.Source -IB $GuardPath --lifetime ([int]$result.serviceProcessId)
        if ($LASTEXITCODE -ne 0 -or $lifetime -ne 'desktop') { throw '当前服务仍随临时任务运行；请从托盘退出后用日用入口重新打开。' }
        return $true
    }
    throw '90 秒内未收到本次桌面启动回执。请从 Windows 桌面重新启动 TokenScope。'
}

$guard = Join-Path $PSScriptRoot 'TokenScope-SessionGuard.py'
if ($IsolatedInstance -and -not $SessionsRoot) {
    if (Test-Path -LiteralPath $guard -PathType Leaf) {
        if (Invoke-DesktopLaunch $guard) { return }
    } else {
        Write-Warning '缺少 TokenScope-SessionGuard.py；本次日用监测没有独立守护，不能自动恢复。'
    }
}

try {
    [void][IO.Directory]::CreateDirectory($dataPath)
    if (-not $Background -and -not $chromePath) { throw '未找到 Google Chrome。' }
    # Keep readiness and receipt read/replace under the same lock, including
    # warm reuse. Chrome opens after the lock is released.
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (-not $startupLock -and $watch.Elapsed.TotalSeconds -lt 60) {
        try {
            $startupLock = [IO.File]::Open((Join-Path $dataPath '.startup.lock'), [IO.FileMode]::OpenOrCreate,
                [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        } catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -notin @(32, 33)) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
    if (-not $startupLock) { throw '另一次 TokenScope 启动仍未完成。诊断：' + $diagnosticPath }
    # Recheck inside the lock so simultaneous launch requests reuse the new service.
    $endpoint = Get-ReadyTokenScopeEndpoint
    if (-not $endpoint) {
        $stdoutPath = Get-TokenScopeOutputPath $stdoutPath
        $stderrPath = Get-TokenScopeOutputPath $stderrPath
        foreach ($path in @($diagnosticPath, $stdoutPath, $stderrPath)) {
            if (Test-Path -LiteralPath $path) {
                Move-Item -LiteralPath $path -Destination ($path + '.previous') -Force
            }
        }
        Write-StartupDiagnostic ('launch-request runtime=' + $runtimePath + ' app=' + $appPath)
        foreach ($path in @($runtimePath, $appPath)) {
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'TokenScope 安装文件缺失：' + $path }
        }
        $arguments = @(('"' + $appPath + '"'), '--data-dir', ('"' + $dataPath + '"'), '--startup')
        if ($IsolatedInstance) { $arguments += '--isolated-instance' }
        if ($SessionsRoot) {
            $arguments += @('--sessions-root', ('"' + [IO.Path]::GetFullPath($SessionsRoot) + '"'))
        }
        $service = Start-Process -FilePath $runtimePath -ArgumentList $arguments -WorkingDirectory (Split-Path $appPath) `
            -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
        # Opening the handle now keeps ExitCode readable after the process exits.
        $null = $service.Handle
        $launchedService = $service
        Write-StartupDiagnostic ('service-started processId=' + $service.Id)
        $reportedSecondaryExit = $false
        do {
            $endpoint = Get-ReadyTokenScopeEndpoint
            if ($endpoint) { break }
            $service.Refresh()
            if ($service.HasExited) {
                $service.WaitForExit()
                $exitCode = $service.ExitCode
                if (-not $reportedSecondaryExit) {
                    Write-StartupDiagnostic ('service-exited processId=' + $service.Id + ' exitCode=' + (Get-TokenScopeExitCodeText $exitCode))
                    $reportedSecondaryExit = $true
                }
                $stderrHasText = (Test-Path -LiteralPath $stderrPath) -and (Get-Item -LiteralPath $stderrPath).Length -gt 0
                if (($null -ne $exitCode -and $exitCode -ne 0) -or ($null -eq $exitCode -and $stderrHasText)) {
                    $detail = Get-Content -LiteralPath $stderrPath -Tail 40 -Encoding UTF8 | Out-String
                    Write-StartupDiagnostic $detail
                    throw (Get-TokenScopeStartupFailure -ExitCode $exitCode -Diagnostics $diagnosticPath -ErrorText $detail)
                }
                # A successful secondary may have activated a primary that
                # is still publishing its endpoint. Keep waiting for it.
            }
            Start-Sleep -Milliseconds 250
        } until ($watch.Elapsed.TotalSeconds -ge 60)
        if (-not $endpoint) {
            throw ('TokenScope 服务在 60 秒内未就绪。诊断：' + $diagnosticPath + '。' + $lastReadinessFailure)
        }
        $active = Get-Content -LiteralPath $env:TOKENSCOPE_ENDPOINT_FILE -Raw -Encoding UTF8 | ConvertFrom-Json
        Write-StartupDiagnostic ('service-ready processId=' + $active.processId + ' elapsedMs=' + $watch.ElapsedMilliseconds)
        $launchOutcome = 'ready'
    } else {
        $launchOutcome = 'reused'
    }
    $active = Get-Content -LiteralPath $env:TOKENSCOPE_ENDPOINT_FILE -Raw -Encoding UTF8 | ConvertFrom-Json
    $readyAttempt = New-TokenScopeStartupAttempt $launchOutcome $null $null $null
    if ($active.processId) { $readyAttempt.serviceProcessId = [int]$active.processId }
    Write-TokenScopeStartupStatus $readyAttempt
    if ($active.processId) { Start-ClaudeAccountReconciler ([int]$active.processId) }
    # A background shell belongs to its provider session. Keep the isolated
    # desktop service recoverable even when that session is later torn down.
    if ($IsolatedInstance -and -not $SessionsRoot -and $active.processId -and (Test-Path -LiteralPath $guard -PathType Leaf)) {
        try {
            $guardPython = Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
            & $guardPython.Source -IB $guard --start ([int]$active.processId)
            if ($LASTEXITCODE -ne 0) { Write-StartupDiagnostic 'session-guard-unavailable' }
        } catch {
            Write-StartupDiagnostic 'session-guard-not-started'
        }
    }
    $startupLock.Dispose()
    $startupLock = $null
    if (-not $Background) {
        Start-Process -FilePath $chromePath -ArgumentList @(('"' + $endpoint.AbsoluteUri + '"'))
    }
} catch {
    $message = Protect-TokenScopeDiagnosticText $_.Exception.Message
    if ($message -match '0x800711[cC]7|应用程序控制策略|application control policy|Enterprise signing level' -and
        $message -notmatch '受信签名') {
        $message = Get-TokenScopeStartupFailure -ExitCode 1 -Diagnostics $diagnosticPath -ErrorText $message
    }
    try { Write-StartupDiagnostic ('launch-failed ' + $message) } catch { }
    $failureKind = Get-TokenScopeFailureKind $message
    $failedExitCode = $null
    if ($launchedService -and $launchedService.HasExited) { $failedExitCode = $launchedService.ExitCode }
    $failedAttempt = New-TokenScopeStartupAttempt 'failed' $failureKind $failedExitCode $message
    Write-TokenScopeStartupStatus $failedAttempt
    if ($startupLock) {
        $startupLock.Dispose()
        $startupLock = $null
    }
    if ($failureKind -eq 'code_integrity_blocked' -and $failedAttempt.codeIntegrityEvents.Count -gt 0) {
        $blockedFiles = @($failedAttempt.codeIntegrityEvents | ForEach-Object { $_.file } | Where-Object { $_ } | Select-Object -Unique)
        if ($blockedFiles.Count -gt 0) { $message += ' 被拦截的文件：' + ($blockedFiles -join '、') + '。' }
    }
    $lastSuccessText = Get-TokenScopeLastSuccessText
    if ($lastSuccessText) { $message += ' ' + $lastSuccessText }
    if (-not $Background) {
        Add-Type -AssemblyName PresentationFramework
        [void][System.Windows.MessageBox]::Show($message, 'TokenScope')
    }
    if ($failureKind -eq 'code_integrity_blocked') {
        # Exit code 2 = retryable policy refusal (a scheduled retry should wait about two hours).
        [Console]::Error.WriteLine($message)
        exit 2
    }
    throw $message
} finally {
    if ($startupLock) { $startupLock.Dispose() }
}
