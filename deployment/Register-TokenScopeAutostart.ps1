# Registers the per-user logon task that starts TokenScope.
# Run by the release coordinator after the user confirms; never during review.
#
# The task: current user only, at logon + 90 s, least privilege, no stored
# password (interactive token), runs TokenScope-Autostart.ps1, which calls the
# same launcher and single-instance chain as the desktop shortcut. Nothing
# about Smart App Control, execution policy or other security settings is
# touched. -DryRun writes the exact task XML for review and registers nothing.
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$DeploymentRoot = $PSScriptRoot,
    [string]$TaskName = 'TokenScope 登录自启',
    [int]$LogonDelaySeconds = 90,
    [switch]$DryRun,
    [string]$DefinitionOut
)
$ErrorActionPreference = 'Stop'
$marker = 'TokenScope-Autostart-v1'
$wrapper = Join-Path $DeploymentRoot 'TokenScope-Autostart.ps1'
$launcher = Join-Path $DeploymentRoot 'Start-TokenScope.ps1'
foreach ($path in @($wrapper, $launcher)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "缺少文件：$path" }
}
if ($LogonDelaySeconds -lt 0 -or $LogonDelaySeconds -gt 3600) { throw 'LogonDelaySeconds 超出 0–3600。' }

function ConvertTo-XmlText([string]$Value) { [Security.SecurityElement]::Escape($Value) }

$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $wrapper + '"'
$description = $marker + '：登录约 ' + $LogonDelaySeconds + ' 秒后启动本地 TokenScope 服务（与桌面快捷方式同一启动器、同一单实例）；' +
    'Windows 智能应用控制拦截时约 2 小时后原样重试一次，仍失败则弹窗说明；不提权，不修改任何安全策略。'
$xml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>TokenScope</Author>
    <Description>$(ConvertTo-XmlText $description)</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>$(ConvertTo-XmlText $user)</UserId>
      <Delay>PT$($LogonDelaySeconds)S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>$(ConvertTo-XmlText $user)</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT4H</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$(ConvertTo-XmlText $powershell)</Command>
      <Arguments>$(ConvertTo-XmlText $arguments)</Arguments>
      <WorkingDirectory>$(ConvertTo-XmlText $DeploymentRoot)</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@

if ($DefinitionOut) {
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($DefinitionOut), $xml, [Text.Encoding]::Unicode)
}
if ($DryRun) {
    [pscustomobject]@{ taskName = $TaskName; registered = $false; user = $user; delaySeconds = $LogonDelaySeconds; wrapper = $wrapper; definition = $DefinitionOut }
    return
}

$existing = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($existing -and ($existing.Description -notlike ($marker + '*'))) {
    throw "已存在同名但不是 TokenScope 创建的计划任务：$TaskName。未做任何修改。"
}
if ($PSCmdlet.ShouldProcess($TaskName, '为当前用户注册登录自启计划任务')) {
    Register-ScheduledTask -TaskName $TaskName -Xml $xml -Force | Out-Null
    $task = Get-ScheduledTask -TaskName $TaskName
    [pscustomobject]@{ taskName = $TaskName; registered = $true; state = [string]$task.State; user = $user; delaySeconds = $LogonDelaySeconds }
}
