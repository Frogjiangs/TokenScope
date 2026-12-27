[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExecutablePath,
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory
)

$ErrorActionPreference = "Stop"
$executable = (Resolve-Path -LiteralPath $ExecutablePath).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
$runtime = Join-Path $output "runtime"
$sessions = Join-Path $output "sessions"
New-Item -ItemType Directory -Force -Path $runtime,$sessions | Out-Null
'{"schemaVersion":2,"codexOtelEnabled":false,"startMinimized":false}' |
    Set-Content -Encoding utf8 -LiteralPath (Join-Path $runtime "settings.json")

if (-not ("TokenScopeDesktopSmoke.NativeWindows" -as [type])) {
    Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TokenScopeDesktopSmoke
{
    public static class NativeWindows
    {
        private delegate bool EnumWindowsProc(IntPtr handle, IntPtr state);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr state);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

        public static int CountVisible(int targetProcessId)
        {
            var count = 0;
            EnumWindows(
                (handle, state) =>
                {
                    uint processId;
                    GetWindowThreadProcessId(handle, out processId);
                    if (processId == targetProcessId && IsWindowVisible(handle))
                    {
                        count++;
                    }
                    return true;
                },
                IntPtr.Zero);
            return count;
        }
    }
}
"@
}

$primary = $null
$secondary = $null
try {
    $existing = Get-CimInstance Win32_Process |
        Where-Object {
            $_.ExecutablePath -and
            [string]::Equals(
                [IO.Path]::GetFullPath($_.ExecutablePath),
                $executable,
                [StringComparison]::OrdinalIgnoreCase)
        }
    if ($existing) {
        throw "The candidate executable already has a running process; refusing to interfere."
    }

    $primary = Start-Process `
        -FilePath $executable `
        -ArgumentList @(
            "--startup",
            "--data-dir", ('"{0}"' -f $runtime),
            "--sessions-root", ('"{0}"' -f $sessions),
            "--isolated-instance"
        ) `
        -WindowStyle Hidden `
        -PassThru

    $startupDeadline = (Get-Date).AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 200
        $primary.Refresh()
        $databaseReady = Test-Path -LiteralPath (Join-Path $runtime "tokenscope.db")
    } while (-not $primary.HasExited -and -not $databaseReady -and (Get-Date) -lt $startupDeadline)

    if ($primary.HasExited) {
        throw "The startup primary exited early with code $($primary.ExitCode)."
    }
    if (-not $databaseReady) {
        throw "The startup primary did not initialize its isolated database."
    }
    if ([TokenScopeDesktopSmoke.NativeWindows]::CountVisible($primary.Id) -ne 0) {
        throw "--startup created a visible top-level window."
    }

    $secondary = Start-Process `
        -FilePath $executable `
        -ArgumentList @(
            "--start-view", "compact",
            "--data-dir", ('"{0}"' -f $runtime),
            "--sessions-root", ('"{0}"' -f $sessions),
            "--isolated-instance"
        ) `
        -WindowStyle Hidden `
        -PassThru
    if (-not $secondary.WaitForExit(10000)) {
        throw "The IPC secondary did not exit after delivering its command."
    }
    if ($secondary.ExitCode -ne 0) {
        throw "The IPC secondary exited with code $($secondary.ExitCode)."
    }

    $activationDeadline = (Get-Date).AddSeconds(10)
    do {
        Start-Sleep -Milliseconds 200
        $visibleWindows =
            [TokenScopeDesktopSmoke.NativeWindows]::CountVisible($primary.Id)
    } while ($visibleWindows -eq 0 -and (Get-Date) -lt $activationDeadline)
    if ($visibleWindows -eq 0) {
        throw "The current-user IPC command did not show the compact window."
    }

    $candidateProcesses = Get-CimInstance Win32_Process |
        Where-Object {
            $_.ExecutablePath -and
            [string]::Equals(
                [IO.Path]::GetFullPath($_.ExecutablePath),
                $executable,
                [StringComparison]::OrdinalIgnoreCase)
        }
    if (@($candidateProcesses).Count -ne 1 -or
        @($candidateProcesses)[0].ProcessId -ne $primary.Id) {
        throw "The secondary launch created another candidate collector process."
    }

    [pscustomobject]@{
        status = "passed"
        primaryProcessId = $primary.Id
        startupVisibleWindowCount = 0
        activatedVisibleWindowCount = $visibleWindows
        secondaryExitCode = $secondary.ExitCode
        candidateProcessCount = @($candidateProcesses).Count
        observedAt = [DateTimeOffset]::UtcNow.ToString("O")
    } |
        ConvertTo-Json -Depth 4 |
        Set-Content -Encoding utf8 -LiteralPath (Join-Path $output "result.json")
}
finally {
    if ($secondary -and -not $secondary.HasExited) {
        $secondary.Refresh()
        if (-not $secondary.HasExited -and
            [string]::Equals(
                [IO.Path]::GetFullPath($secondary.Path),
                $executable,
                [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Process -Id $secondary.Id -Force
        }
    }
    if ($primary -and -not $primary.HasExited) {
        $primary.Refresh()
        if (-not $primary.HasExited -and
            [string]::Equals(
                [IO.Path]::GetFullPath($primary.Path),
                $executable,
                [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Process -Id $primary.Id -Force
            $primary.WaitForExit(5000) | Out-Null
        }
    }
}
