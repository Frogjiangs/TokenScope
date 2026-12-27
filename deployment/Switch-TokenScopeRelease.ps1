# Production switch and rollback under Smart App Control.
# Run only by the release coordinator after all gates passed and the user
# confirmed. Without -Execute it prints the plan and changes nothing.
#
#  switch   : 1) data\ cold backup to data-backup-<ts>\ with a sha256 manifest (copy);
#             2) app-current\  --same-volume move-->  app-backup-<ts>\  (keeps the
#                allow attributes Windows stored on the old files);
#             3) candidate\    --same-volume move-->  app-current\  (the very files
#                the sandbox loaded; never a cross-volume copy).
#  rollback : app-current\ --move--> app-failed-<ts>\, then the newest
#             app-backup-<ts>\ --move--> app-current\.
#
# Durations quoted below (an allow verdict re-checked after about 24 h, a
# refusal kept about 2 h, switching within about 1 h of the sandbox load) are
# measurements on a reference machine, not Microsoft guarantees.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('switch', 'rollback')][string]$Mode,
    [string]$DeploymentRoot = $PSScriptRoot,
    [string]$CandidateDirectory,
    [string]$SandboxValidatedAt,
    [switch]$Execute
)
$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$appCurrent = Join-Path $DeploymentRoot 'app-current'
$data = Join-Path $DeploymentRoot 'data'
$plan = [Collections.Generic.List[string]]::new()

function Get-VolumeRoot([string]$Path) { [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Path)).ToUpperInvariant() }

function Assert-ServiceStopped {
    $app = Join-Path $appCurrent 'TokenScope.dll'
    $running = @(Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" | Where-Object {
            $_.CommandLine -and $_.CommandLine.Contains($app) -and -not $_.CommandLine.Contains('--isolated-instance') })
    if ($running.Count -gt 0) { throw 'TokenScope 正式服务仍在运行；请先平稳停服并完成 WAL 检查点。' }
}

function Invoke-Step([string]$Text, [scriptblock]$Action) {
    $plan.Add($Text)
    if ($Execute) { & $Action }
}

if ($Mode -eq 'switch') {
    if (-not $CandidateDirectory) { throw '-CandidateDirectory 必填：沙箱已加载验证过的同一批文件所在目录。' }
    $candidate = [IO.Path]::GetFullPath($CandidateDirectory)
    if (-not (Test-Path -LiteralPath (Join-Path $candidate 'TokenScope.dll'))) { throw "候选目录缺少 TokenScope.dll：$candidate" }
    if ((Get-VolumeRoot $candidate) -ne (Get-VolumeRoot $appCurrent)) {
        throw '候选目录与 app-current 不在同一卷；跨卷只能复制，复制会丢掉放行属性。请把候选包放到同一卷后在沙箱重新加载验证。'
    }
    if ($SandboxValidatedAt) {
        $age = [DateTimeOffset]::Now - [DateTimeOffset]::Parse($SandboxValidatedAt)
        if ($age -gt [TimeSpan]::FromHours(1)) {
            Write-Warning ('沙箱加载验证已过去 {0:0} 分钟；按本机实测经验建议在 1 小时内切换（不是微软的保证）。' -f $age.TotalMinutes)
        }
    } else {
        Write-Warning '没有提供 -SandboxValidatedAt；切换前请确认候选目录的这批文件刚在沙箱加载成功。'
    }
    Assert-ServiceStopped
    $exe = Join-Path $candidate 'TokenScope.exe'
    if (Test-Path -LiteralPath $exe) {
        Invoke-Step ('不再分发未使用的 TokenScope.exe：从候选目录移除 ' + $exe) { Remove-Item -LiteralPath $exe -Force }
    }
    $dataBackup = Join-Path $DeploymentRoot ('data-backup-' + $stamp)
    Invoke-Step ('数据冷备：复制 ' + $data + ' → ' + $dataBackup + '，并写 sha256 清单') {
        Copy-Item -LiteralPath $data -Destination $dataBackup -Recurse
        $manifest = Get-ChildItem -LiteralPath $dataBackup -File -Recurse | ForEach-Object {
            $source = Join-Path $data ($_.FullName.Substring($dataBackup.Length).TrimStart('\'))
            $copy = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            $original = if (Test-Path -LiteralPath $source) { (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash } else { $null }
            if ($copy -ne $original) { throw ('冷备校验失败：' + $_.FullName) }
            [pscustomobject]@{ path = $_.FullName.Substring($dataBackup.Length).TrimStart('\'); sha256 = $copy }
        }
        $manifest | ConvertTo-Json | Set-Content -LiteralPath ($dataBackup + '.sha256.json') -Encoding UTF8
    }
    $appBackup = Join-Path $DeploymentRoot ('app-backup-' + $stamp)
    Invoke-Step ('同卷移动 app-current → ' + $appBackup + '（保留旧版文件的放行属性）') { Move-Item -LiteralPath $appCurrent -Destination $appBackup }
    Invoke-Step ('同卷移动 候选 ' + $candidate + ' → app-current') { Move-Item -LiteralPath $candidate -Destination $appCurrent }
} else {
    Assert-ServiceStopped
    $backup = Get-ChildItem -LiteralPath $DeploymentRoot -Directory -Filter 'app-backup-*' |
        Sort-Object Name -Descending | Select-Object -First 1
    if (-not $backup) { throw '没有找到 app-backup-<ts> 目录，无法回滚。' }
    $failed = Join-Path $DeploymentRoot ('app-failed-' + $stamp)
    Invoke-Step ('同卷移动 故障 app-current → ' + $failed + '（留作取证）') { Move-Item -LiteralPath $appCurrent -Destination $failed }
    Invoke-Step ('同卷移动 ' + $backup.FullName + ' → app-current') { Move-Item -LiteralPath $backup.FullName -Destination $appCurrent }
    $age = [DateTimeOffset]::Now - [DateTimeOffset]$backup.LastWriteTime
    $plan.Add('提示：旧版本同样受智能应用控制约束。按本机实测经验，旧文件的放行约 24 小时后会被重新判定（不是微软的保证）；若启动器退出码为 2，请约 2 小时 05 分后原样重试，并如实告知用户。')
}

[pscustomobject]@{
    mode = $Mode
    executed = [bool]$Execute
    steps = @($plan)
}
