[CmdletBinding(PositionalBinding = $false)]
param(
    [AllowEmptyString()]
    [string]$TestRoot = "",
    [switch]$NonInteractive
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$testMode = -not [string]::IsNullOrWhiteSpace($TestRoot)
if ($testMode) {
    $resolvedTestRoot = [IO.Path]::GetFullPath($TestRoot).TrimEnd("\")
    $testLeaf = Split-Path -Leaf $resolvedTestRoot
    if ($testLeaf -notmatch '\Atokenscope-installer-e2e-[A-Za-z0-9_-]{4,80}\z') {
        throw "TestRoot must be a dedicated tokenscope-installer-e2e-* directory."
    }
    $installDirectory = Join-Path $resolvedTestRoot "Programs\TokenScope"
}
else {
    $installDirectory = Join-Path $env:LOCALAPPDATA "Programs\TokenScope"
}
$expected = if ($testMode) {
    Join-Path $resolvedTestRoot "Programs\TokenScope"
}
else {
    Join-Path $env:LOCALAPPDATA "Programs\TokenScope"
}
$expected = [IO.Path]::GetFullPath($expected).TrimEnd("\")
$resolved = [IO.Path]::GetFullPath($installDirectory).TrimEnd("\")
if (-not $resolved.Equals($expected, [StringComparison]::OrdinalIgnoreCase) -or
    $resolved.Equals(
        [IO.Path]::GetPathRoot($resolved),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unsafe TokenScope uninstall target."
}

$installedExecutable = Join-Path $installDirectory "TokenScope.exe"
$runningInstalled = @(Get-CimInstance Win32_Process `
    -Filter "Name = 'TokenScope.exe'" -ErrorAction SilentlyContinue |
    Where-Object {
        -not [string]::IsNullOrWhiteSpace($_.ExecutablePath) -and
        $_.ExecutablePath.Equals(
            $installedExecutable,
            [StringComparison]::OrdinalIgnoreCase)
    })
if ($runningInstalled.Count -gt 0) {
    throw "Exit TokenScope from its tray icon before uninstalling."
}

if (-not $testMode) {
    Remove-ItemProperty `
        -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" `
        -Name "TokenScope" `
        -ErrorAction SilentlyContinue
    Remove-Item `
        -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TokenScope" `
        -Recurse `
        -Force `
        -ErrorAction SilentlyContinue
    $shortcutPath = Join-Path (
        [Environment]::GetFolderPath("Programs")) "TokenScope.lnk"
    Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue

    $runValue = Get-ItemProperty `
        -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" `
        -Name "TokenScope" `
        -ErrorAction SilentlyContinue
    if ($null -ne $runValue -or
        (Test-Path -LiteralPath `
            "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TokenScope") -or
        (Test-Path -LiteralPath $shortcutPath)) {
        throw "TokenScope shell integration could not be removed."
    }
}

if (Test-Path -LiteralPath $installDirectory) {
    Remove-Item -LiteralPath $installDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $installDirectory) {
    throw "TokenScope installation directory could not be removed."
}

[pscustomobject]@{
    status = "passed"
    testMode = $testMode
    installDirectory = $resolved
    installDirectoryRemoved = -not (Test-Path -LiteralPath $resolved)
    userDataRetained = $true
}

# User data in %LOCALAPPDATA%\TokenScope, or TestRoot\UserData\TokenScope
# during isolation testing, is intentionally retained.
