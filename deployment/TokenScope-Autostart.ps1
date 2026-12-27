# TokenScope logon autostart wrapper (run by the per-user scheduled task that
# Register-TokenScopeAutostart.ps1 creates; never registered by this file).
#
# - Uses the same launcher and single-instance chain as a manual double-click.
# - Starts from a clean environment: an inherited CLAUDE_CONFIG_DIR or
#   CODEX_HOME would silently change which sources the service reads.
# - The launcher writes data\startup-status.json for every attempt.
# - Smart App Control refusal (launcher exit code 2): on this machine the
#   negative verdict was observed to stay cached for about two hours (a local
#   measurement, not a Microsoft guarantee), so the same, unchanged files are
#   retried once after RetryDelaySeconds (default 2 h 05 min). No bypass.
# - When the last attempt still fails, the user is told once (popup), with
#   the launcher's own receipt: last success, failure stage, what to do.
param(
    [string]$LauncherPath,
    [int]$RetryDelaySeconds = 7500,
    [ValidateSet('popup', 'log')]
    [string]$NotificationMode = 'popup',
    [switch]$IsolatedInstance,
    [string]$SessionsRoot
)
$ErrorActionPreference = 'Stop'
if (-not $LauncherPath) { $LauncherPath = Join-Path $PSScriptRoot 'Start-TokenScope.ps1' }
$installRoot = Split-Path -Parent $LauncherPath
$dataPath = Join-Path $installRoot 'data'
$autostartLog = Join-Path $dataPath 'autostart.log'
$statusPath = Join-Path $dataPath 'startup-status.json'
[void][IO.Directory]::CreateDirectory($dataPath)

function Write-AutostartLog([string]$Message) {
    try {
        Add-Content -LiteralPath $autostartLog -Value ([DateTimeOffset]::UtcNow.ToString('o') + ' ' + $Message) -Encoding UTF8
    } catch { }
}

# Variables that must not leak from whoever started this process.
foreach ($name in @('CLAUDE_CONFIG_DIR', 'CODEX_HOME', 'T3CODE_HOME', 'TOKENSCOPE_ENDPOINT_FILE', 'TOKENSCOPE_BROWSER_PATH')) {
    if (Test-Path -LiteralPath ('Env:' + $name)) {
        Remove-Item -LiteralPath ('Env:' + $name)
        Write-AutostartLog ('cleared-environment ' + $name)
    }
}

function Invoke-TokenScopeLauncher([int]$Attempt) {
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden', '-File', ('"' + $LauncherPath + '"'), '-Background')
    if ($IsolatedInstance) { $arguments += '-IsolatedInstance' }
    if ($SessionsRoot) { $arguments += @('-SessionsRoot', ('"' + $SessionsRoot + '"')) }
    $process = Start-Process -FilePath $powershell -ArgumentList $arguments -WindowStyle Hidden -PassThru
    $null = $process.Handle
    $process.WaitForExit()
    $code = $process.ExitCode
    Write-AutostartLog ('launcher-attempt ' + $Attempt + ' exitCode=' + $(if ($null -eq $code) { 'unknown' } else { $code }))
    return $code
}

function Get-StartupReceipt {
    try {
        $status = Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $failure = $status.lastFailure
        $parts = @()
        if ($failure -and $failure.message) { $parts += [string]$failure.message }
        if ($status.lastSuccess -and $status.lastSuccess.finishedAt) {
            $parts += ('上次成功启动：' + ([DateTimeOffset]::Parse($status.lastSuccess.finishedAt).ToLocalTime().ToString('yyyy-MM-dd HH:mm')) + '。')
        } else {
            $parts += '没有找到此前成功启动的记录。'
        }
        if ($failure -and $failure.failureKind) { $parts += ('失败阶段：' + [string]$failure.failureKind + '。') }
        return ($parts -join ' ')
    } catch {
        return '启动器没有留下可读的启动记录（data\startup-status.json）。'
    }
}

function Send-AutostartNotification([string]$Message) {
    Write-AutostartLog ('notify ' + $Message)
    if ($NotificationMode -ne 'popup') { return }
    try {
        Add-Type -AssemblyName PresentationFramework
        [void][System.Windows.MessageBox]::Show($Message, 'TokenScope 登录自启')
    } catch { }
}

Write-AutostartLog ('autostart-begin launcher=' + $LauncherPath)
$exitCode = Invoke-TokenScopeLauncher 1
if ($exitCode -eq 2) {
    $retryAt = [DateTimeOffset]::Now.AddSeconds($RetryDelaySeconds)
    Write-AutostartLog ('code-integrity-blocked retry-once-at=' + $retryAt.ToUniversalTime().ToString('o'))
    Start-Sleep -Seconds $RetryDelaySeconds
    $exitCode = Invoke-TokenScopeLauncher 2
}

if ($exitCode -eq 0) {
    Write-AutostartLog 'autostart-ready'
    exit 0
}

$receipt = Get-StartupReceipt
$headline = if ($exitCode -eq 2) {
    'TokenScope 登录自启两次都被 Windows 智能应用控制拦截（相隔约 2 小时，这个间隔是本机实测经验，不是微软的保证），已停止自动重试。'
} else {
    'TokenScope 登录自启失败。'
}
Send-AutostartNotification ($headline + ' ' + $receipt + ' 可以稍后双击桌面快捷方式再试；不要关闭智能应用控制。')
exit $(if ($null -eq $exitCode) { 1 } else { $exitCode })
