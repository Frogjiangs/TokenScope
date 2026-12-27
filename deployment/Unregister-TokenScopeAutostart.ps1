# Removes the per-user TokenScope logon task created by
# Register-TokenScopeAutostart.ps1. Only a task carrying the TokenScope marker
# is removed; anything else with the same name is left untouched. The running
# TokenScope service is not stopped. -DryRun reports what would be removed.
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [string]$TaskName = 'TokenScope 登录自启',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$marker = 'TokenScope-Autostart-v1'
$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if (-not $task) {
    [pscustomobject]@{ taskName = $TaskName; found = $false; removed = $false }
    return
}
if ($task.Description -notlike ($marker + '*')) {
    throw "计划任务 $TaskName 不是 TokenScope 创建的（缺少标记），未删除。"
}
if ($DryRun) {
    [pscustomobject]@{ taskName = $TaskName; found = $true; removed = $false; dryRun = $true }
    return
}
if ($PSCmdlet.ShouldProcess($TaskName, '删除 TokenScope 登录自启计划任务')) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    [pscustomobject]@{ taskName = $TaskName; found = $true; removed = $true }
}
