# Rehearsal for the logon autostart that never registers a task.
#  definition   : Register -DryRun writes the exact task XML; checked field by field;
#                 the Task Scheduler is only queried, never written.
#  retry        : the wrapper against a fake launcher (exit 2, then 0): one retry,
#                 clean environment, log lines.
#  final-notice : fake launcher always exit 2: exactly one retry, then a notification
#                 that carries the launcher receipt (last success, stage, hint).
#  real-app     : the wrapper starts an isolated copy of the real service through the
#                 real launcher (single-instance chain), and a second run reuses it.
#  unregister   : Unregister -DryRun / absent task: nothing is removed.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$RuntimeDirectory,
    [string]$AppDirectory,
    [ValidateSet('all', 'definition', 'retry', 'final-notice', 'real-app', 'unregister')]
    [string]$Case = 'all'
)
$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory; existing evidence is not overwritten.' }
[void][IO.Directory]::CreateDirectory($output)
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$taskName = 'TokenScope 登录自启 演练 ' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$results = [Collections.Generic.List[object]]::new()

function Assert-That([bool]$Condition, [string]$Message) { if (-not $Condition) { throw $Message } }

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

function Invoke-Wrapper([string]$Wrapper, [string[]]$Extra, [hashtable]$Environment) {
    $saved = @{}
    foreach ($key in $Environment.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $Environment[$key])
    }
    try {
        $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $Wrapper + '"')) + $Extra
        $process = Start-Process -FilePath $windowsPowerShell -ArgumentList $arguments -WindowStyle Hidden -PassThru
        $null = $process.Handle
        Assert-That ($process.WaitForExit(120000)) 'The autostart wrapper did not finish.'
        return $process.ExitCode
    } finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    }
}

function New-FakeInstall([string]$Name, [string]$FakeBody) {
    $root = Join-Path $output $Name
    [void][IO.Directory]::CreateDirectory((Join-Path $root 'data'))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'TokenScope-Autostart.ps1') -Destination $root
    [IO.File]::WriteAllText((Join-Path $root 'Start-TokenScope.ps1'), $FakeBody, [Text.UTF8Encoding]::new($true))
    return $root
}

# The fake launcher records what it saw, then exits with the scripted code.
$fakeLauncher = @'
param([switch]$Background, [switch]$IsolatedInstance, [string]$SessionsRoot)
$data = Join-Path $PSScriptRoot 'data'
$calls = Join-Path $data 'fake-calls.txt'
Add-Content -LiteralPath $calls -Value ('call claude=' + [string]$env:CLAUDE_CONFIG_DIR + ' codex=' + [string]$env:CODEX_HOME + ' background=' + [bool]$Background)
$count = @(Get-Content -LiteralPath $calls).Count
$codes = (Get-Content -LiteralPath (Join-Path $data 'fake-codes.txt') -Raw).Trim() -split ','
$code = [int]$codes[[Math]::Min($count, $codes.Count) - 1]
if ($code -ne 0) {
    $status = [ordered]@{ schemaVersion = 1; lastSuccess = [ordered]@{ finishedAt = '2026-12-10T14:47:00Z' };
        lastFailure = [ordered]@{ failureKind = 'code_integrity_blocked'; message = 'Windows 智能应用控制暂时没有放行这个 TokenScope 版本（0x800711C7）。' } }
    [IO.File]::WriteAllText((Join-Path $data 'startup-status.json'), ($status | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
}
exit $code
'@

try {
    if ($Case -in @('all', 'definition')) {
        Invoke-Case 'dry-run definition is a least-privilege per-user logon task with a 90 s delay' {
            $xmlPath = Join-Path $output 'task-definition.xml'
            $result = & (Join-Path $PSScriptRoot 'Register-TokenScopeAutostart.ps1') -TaskName $taskName -DryRun -DefinitionOut $xmlPath
            Assert-That (-not $result.registered) 'Dry run reported a registration.'
            Assert-That ($null -eq (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) 'Dry run registered a scheduled task.'
            [xml]$definition = [IO.File]::ReadAllText($xmlPath, [Text.Encoding]::Unicode)
            $ns = New-Object Xml.XmlNamespaceManager($definition.NameTable)
            $ns.AddNamespace('t', 'http://schemas.microsoft.com/windows/2004/02/mit/task')
            $me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
            Assert-That ($definition.SelectSingleNode('//t:LogonTrigger/t:Delay', $ns).InnerText -eq 'PT90S') 'Logon delay is not 90 seconds.'
            Assert-That ($definition.SelectSingleNode('//t:LogonTrigger/t:UserId', $ns).InnerText -eq $me) 'The trigger is not limited to the current user.'
            Assert-That ($definition.SelectSingleNode('//t:Principal/t:LogonType', $ns).InnerText -eq 'InteractiveToken') 'The task would store a password or run without the user.'
            Assert-That ($definition.SelectSingleNode('//t:Principal/t:RunLevel', $ns).InnerText -eq 'LeastPrivilege') 'The task would run elevated.'
            Assert-That ($definition.SelectSingleNode('//t:MultipleInstancesPolicy', $ns).InnerText -eq 'IgnoreNew') 'Parallel task instances are allowed.'
            $arguments = $definition.SelectSingleNode('//t:Exec/t:Arguments', $ns).InnerText
            Assert-That ($arguments -like '*-File "*TokenScope-Autostart.ps1"*' -and $arguments -notmatch 'TokenScope\.exe') 'The action does not run the wrapper through the launcher chain.'
            Assert-That ($definition.SelectSingleNode('//t:Description', $ns).InnerText -like 'TokenScope-Autostart-v1*') 'The ownership marker is missing.'
            [pscustomobject]@{ definition = $xmlPath; delay = 'PT90S'; runLevel = 'LeastPrivilege'; registered = $false }
        }
    }

    if ($Case -in @('all', 'retry')) {
        Invoke-Case 'a code-integrity refusal is retried once with a clean environment' {
            $root = New-FakeInstall 'retry' $fakeLauncher
            [IO.File]::WriteAllText((Join-Path $root 'data\fake-codes.txt'), '2,0')
            $code = Invoke-Wrapper (Join-Path $root 'TokenScope-Autostart.ps1') @('-RetryDelaySeconds', '2', '-NotificationMode', 'log') @{
                CLAUDE_CONFIG_DIR = 'C:\inherited\t3\claude'; CODEX_HOME = 'C:\inherited\codex' }
            $calls = @(Get-Content -LiteralPath (Join-Path $root 'data\fake-calls.txt'))
            Assert-That ($code -eq 0) ('Wrapper exited with ' + $code + ' after a successful retry.')
            Assert-That ($calls.Count -eq 2) ('Expected exactly one retry, saw ' + $calls.Count + ' launcher calls.')
            Assert-That (@($calls | Where-Object { $_ -match 'claude=\s' -and $_ -match 'codex=\s' }).Count -eq 2) 'An inherited CLAUDE_CONFIG_DIR or CODEX_HOME reached the launcher.'
            $log = Get-Content -LiteralPath (Join-Path $root 'data\autostart.log') -Raw
            Assert-That ($log -match 'code-integrity-blocked retry-once-at=' -and $log -match 'autostart-ready' -and $log -notmatch 'notify') 'The retry was not logged or a notification was raised after success.'
            [pscustomobject]@{ launcherCalls = $calls.Count; wrapperExitCode = $code }
        }
    }

    if ($Case -in @('all', 'final-notice')) {
        Invoke-Case 'a second refusal stops retrying and notifies with the launcher receipt' {
            $root = New-FakeInstall 'final-notice' $fakeLauncher
            [IO.File]::WriteAllText((Join-Path $root 'data\fake-codes.txt'), '2,2,2')
            $code = Invoke-Wrapper (Join-Path $root 'TokenScope-Autostart.ps1') @('-RetryDelaySeconds', '1', '-NotificationMode', 'log') @{}
            $calls = @(Get-Content -LiteralPath (Join-Path $root 'data\fake-calls.txt'))
            $log = Get-Content -LiteralPath (Join-Path $root 'data\autostart.log') -Raw -Encoding UTF8
            Assert-That ($code -eq 2 -and $calls.Count -eq 2) ('Expected two attempts and exit code 2, saw ' + $calls.Count + ' / ' + $code + '.')
            Assert-That ($log -match 'notify .*0x800711C7' -and $log -match '上次成功启动：' -and $log -match '失败阶段：code_integrity_blocked' -and $log -match '不要关闭智能应用控制') 'The notification lacks the last success, failure stage or guidance.'
            [pscustomobject]@{ launcherCalls = $calls.Count; wrapperExitCode = $code }
        }
    }

    if ($Case -in @('all', 'real-app')) {
        if (-not $RuntimeDirectory -or -not $AppDirectory) { throw '-RuntimeDirectory and -AppDirectory are required for real-app.' }
        Invoke-Case 'the wrapper starts an isolated real service through the shared launcher and a rerun reuses it' {
            $root = Join-Path $output 'real-app'
            [void][IO.Directory]::CreateDirectory($root)
            foreach ($file in @('Start-TokenScope.ps1', 'TokenScope-Autostart.ps1')) { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $root }
            Copy-Item -LiteralPath (Resolve-Path -LiteralPath $RuntimeDirectory).Path -Destination (Join-Path $root 'dotnet') -Recurse
            Copy-Item -LiteralPath (Resolve-Path -LiteralPath $AppDirectory).Path -Destination (Join-Path $root 'app-current') -Recurse
            [void][IO.Directory]::CreateDirectory((Join-Path $root 'sessions'))
            [void][IO.Directory]::CreateDirectory((Join-Path $root 'data'))
            [IO.File]::WriteAllText((Join-Path $root 'data\settings.json'), '{"schemaVersion":2,"codexOtelEnabled":false,"startMinimized":true}')
            $wrapper = Join-Path $root 'TokenScope-Autostart.ps1'
            $extra = @('-NotificationMode', 'log', '-RetryDelaySeconds', '1', '-IsolatedInstance', '-SessionsRoot', ('"' + (Join-Path $root 'sessions') + '"'))
            $first = Invoke-Wrapper $wrapper $extra @{ CLAUDE_CONFIG_DIR = (Join-Path $root 'inherited-claude') }
            Assert-That ($first -eq 0) ('The wrapper could not start the isolated service (exit ' + $first + ').')
            $endpoint = Get-Content -LiteralPath (Join-Path $root 'data\dashboard-endpoint.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $owner = Get-Process -Id $endpoint.processId -ErrorAction Stop
            $origin = ([uri]$endpoint.url).GetLeftPart([UriPartial]::Authority)
            $accessToken = [uri]::UnescapeDataString(([uri]$endpoint.url).Fragment.Substring(7))
            $startup = Invoke-RestMethod -Uri ($origin + '/api/v1/reliability/startup') -Headers @{ 'X-TokenScope-Token' = $accessToken } -TimeoutSec 5
            Assert-That (@($startup.service.claudeConfigDirEnvironment).Count -eq 0) 'The service inherited CLAUDE_CONFIG_DIR through the autostart wrapper.'
            Assert-That ($startup.launcher.lastAttempt.outcome -eq 'ready') 'The launcher did not record a ready start.'
            $second = Invoke-Wrapper $wrapper $extra @{}
            $again = Get-Content -LiteralPath (Join-Path $root 'data\dashboard-endpoint.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            $status = Get-Content -LiteralPath (Join-Path $root 'data\startup-status.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            Assert-That ($second -eq 0 -and $again.processId -eq $owner.Id -and $status.lastAttempt.outcome -eq 'reused') 'A second autostart did not reuse the single running service.'
            [pscustomobject]@{ serviceProcessId = $owner.Id; firstExit = $first; secondExit = $second; secondOutcome = $status.lastAttempt.outcome }
        }
    }

    if ($Case -in @('all', 'unregister')) {
        Invoke-Case 'unregister never removes a task it did not create' {
            $absent = & (Join-Path $PSScriptRoot 'Unregister-TokenScopeAutostart.ps1') -TaskName $taskName -DryRun
            Assert-That (-not $absent.found -and -not $absent.removed) 'An absent task was reported as removed.'
            [pscustomobject]@{ found = $absent.found; removed = $absent.removed }
        }
    }
} finally {
    $fixture = Join-Path $output 'real-app\app-current\TokenScope.dll'
    Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" | Where-Object {
        $_.CommandLine -and $_.CommandLine.Contains($fixture) -and $_.CommandLine.Contains('--isolated-instance')
    } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Assert-That ($null -eq (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) 'A rehearsal task was left registered.'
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
