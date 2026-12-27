[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputRoot
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$workspaceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\..\.."))
$outputsRoot = [IO.Path]::GetFullPath(
    (Join-Path $workspaceRoot "outputs")).TrimEnd("\")
$resolvedOutput = [IO.Path]::GetFullPath($OutputRoot).TrimEnd("\")
if (-not $resolvedOutput.StartsWith(
    $outputsRoot + "\",
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "OutputRoot must be a strict child of the workspace outputs directory."
}

$testRoot = Join-Path $resolvedOutput (
    "tokenscope-installer-e2e-" + [Guid]::NewGuid().ToString("N"))
$packageRoot = Join-Path $testRoot "Package"
$payloadRoot = Join-Path $testRoot "Payload\TokenScope-win-x64"
$userDataRoot = Join-Path $testRoot "UserData\TokenScope"
New-Item -ItemType Directory -Force -Path `
    $packageRoot, $payloadRoot, $userDataRoot | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "installer\Install-TokenScope.ps1") `
    -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "installer\Uninstall-TokenScope.ps1") `
    -Destination $packageRoot
$sentinelPath = Join-Path $userDataRoot "preserve-me.txt"
[IO.File]::WriteAllText($sentinelPath, "user-data-sentinel-v1")

function Write-TestArchive {
    param([Parameter(Mandatory = $true)][string]$Version)

    if (Test-Path -LiteralPath $payloadRoot) {
        Remove-Item -LiteralPath $payloadRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
    [IO.File]::WriteAllText(
        (Join-Path $payloadRoot "TokenScope.exe"),
        "TokenScope installer fixture $Version")
    [IO.File]::WriteAllText(
        (Join-Path $payloadRoot "version.txt"),
        $Version)
    $manifestLines = @(Get-ChildItem -LiteralPath $payloadRoot -File |
        Sort-Object Name |
        ForEach-Object {
            $hash = (
                Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256
            ).Hash.ToLowerInvariant()
            "$hash  $($_.Name)"
        })
    [IO.File]::WriteAllLines(
        (Join-Path $payloadRoot "SHA256SUMS.txt"),
        $manifestLines,
        [Text.UTF8Encoding]::new($false))

    $archivePath = Join-Path $packageRoot "TokenScope-win-x64.zip"
    if (Test-Path -LiteralPath $archivePath) {
        Remove-Item -LiteralPath $archivePath -Force
    }
    Compress-Archive `
        -LiteralPath (Join-Path $testRoot "Payload\TokenScope-win-x64") `
        -DestinationPath $archivePath `
        -CompressionLevel Optimal
    $hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
    [IO.File]::WriteAllText(
        (Join-Path $packageRoot "TokenScope-win-x64.zip.sha256"),
        $hash.ToLowerInvariant() + "  TokenScope-win-x64.zip`n")
    return $hash.ToLowerInvariant()
}

$runKeyPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$uninstallKeyPath =
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TokenScope"
function Get-RunValue {
    $item = Get-ItemProperty -Path $runKeyPath -Name "TokenScope" `
        -ErrorAction SilentlyContinue
    if ($null -eq $item) {
        return $null
    }
    $property = $item.PSObject.Properties["TokenScope"]
    if ($null -eq $property) {
        return $null
    }
    return $property.Value
}

$runBefore = Get-RunValue
$uninstallBefore = Test-Path -LiteralPath $uninstallKeyPath
$shortcutPath = Join-Path (
    [Environment]::GetFolderPath("Programs")) "TokenScope.lnk"
$shortcutBefore = Test-Path -LiteralPath $shortcutPath

$installScript = Join-Path $packageRoot "Install-TokenScope.ps1"
$uninstallScript = Join-Path $packageRoot "Uninstall-TokenScope.ps1"
$v1ArchiveHash = Write-TestArchive -Version "6.6.1-test-v1"
$v1 = & $installScript -TestRoot $testRoot -NonInteractive
if ($v1.releaseManifestEntries -ne 2) {
    throw "Fresh install reported an incorrect verified payload entry count."
}
$installedVersionPath = Join-Path $testRoot "Programs\TokenScope\version.txt"
if ((Get-Content -LiteralPath $installedVersionPath -Raw).Trim() -ne
    "6.6.1-test-v1") {
    throw "Fresh install did not deploy v1."
}

$v2ArchiveHash = Write-TestArchive -Version "6.6.1-test-v2"
$v2 = & $installScript -TestRoot $testRoot -NonInteractive
if ($v2.releaseManifestEntries -ne 2) {
    throw "Upgrade reported an incorrect verified payload entry count."
}
if ((Get-Content -LiteralPath $installedVersionPath -Raw).Trim() -ne
    "6.6.1-test-v2") {
    throw "Upgrade did not deploy v2."
}

$unlistedArchiveHash = Write-TestArchive -Version "6.6.1-test-unlisted"
[IO.File]::WriteAllText(
    (Join-Path $payloadRoot "unlisted.txt"),
    "must be rejected")
$archivePath = Join-Path $packageRoot "TokenScope-win-x64.zip"
Remove-Item -LiteralPath $archivePath -Force
Compress-Archive `
    -LiteralPath (Join-Path $testRoot "Payload\TokenScope-win-x64") `
    -DestinationPath $archivePath `
    -CompressionLevel Optimal
$unlistedArchiveHash = (
    Get-FileHash -LiteralPath $archivePath -Algorithm SHA256
).Hash.ToLowerInvariant()
[IO.File]::WriteAllText(
    (Join-Path $packageRoot "TokenScope-win-x64.zip.sha256"),
    $unlistedArchiveHash + "  TokenScope-win-x64.zip`n")
$unlistedPayloadRejected = $false
try {
    & $installScript -TestRoot $testRoot -NonInteractive | Out-Null
}
catch {
    $unlistedPayloadRejected =
        $_.Exception.Message -match "does not describe the complete payload"
}
if (-not $unlistedPayloadRejected -or
    (Get-Content -LiteralPath $installedVersionPath -Raw).Trim() -ne
    "6.6.1-test-v2") {
    throw "Closed-world manifest did not reject an unlisted payload file."
}

$rejectedArchiveHash = Write-TestArchive -Version "6.6.1-test-invalid"
$archiveBytes = [IO.File]::ReadAllBytes($archivePath)
$archiveBytes[0] = $archiveBytes[0] -bxor 0xFF
[IO.File]::WriteAllBytes($archivePath, $archiveBytes)
$tamperRejected = $false
try {
    & $installScript -TestRoot $testRoot -NonInteractive | Out-Null
}
catch {
    $tamperRejected = $_.Exception.Message -match "SHA-256 verification failed"
}
if (-not $tamperRejected -or
    (Get-Content -LiteralPath $installedVersionPath -Raw).Trim() -ne
    "6.6.1-test-v2") {
    throw "Tampered archive was not rejected before installation."
}

$v3ArchiveHash = Write-TestArchive -Version "6.6.1-test-v3"
$rollbackObserved = $false
try {
    & $installScript -TestRoot $testRoot -NonInteractive `
        -InjectFailureAfterSwap | Out-Null
}
catch {
    $rollbackObserved = $_.Exception.Message -match "Injected installer failure"
}
if (-not $rollbackObserved -or
    (Get-Content -LiteralPath $installedVersionPath -Raw).Trim() -ne
    "6.6.1-test-v2") {
    throw "Injected upgrade failure did not restore v2."
}

$installedTreeManifest = Join-Path (
    $testRoot) "Programs\TokenScope\installed-tree.manifest.json"
if (-not (Test-Path -LiteralPath $installedTreeManifest -PathType Leaf)) {
    throw "Installed-tree manifest was not generated."
}
$installedUninstallScript = Join-Path (
    $testRoot) "Programs\TokenScope\Uninstall-TokenScope.ps1"
$uninstall = & $installedUninstallScript -TestRoot $testRoot -NonInteractive
$runAfter = Get-RunValue
$uninstallAfter = Test-Path -LiteralPath $uninstallKeyPath
$shortcutAfter = Test-Path -LiteralPath $shortcutPath
$userDataRetained =
    (Test-Path -LiteralPath $sentinelPath -PathType Leaf) -and
    (Get-Content -LiteralPath $sentinelPath -Raw) -eq "user-data-sentinel-v1"
$installRemoved =
    -not (Test-Path -LiteralPath (Join-Path $testRoot "Programs\TokenScope"))
$shellStateUnchanged =
    $runBefore -eq $runAfter -and
    $uninstallBefore -eq $uninstallAfter -and
    $shortcutBefore -eq $shortcutAfter
if (-not $userDataRetained -or -not $installRemoved -or
    -not $shellStateUnchanged) {
    throw "Installer lifecycle isolation or preservation gate failed."
}

$result = [ordered]@{
    status = "passed"
    testRoot = $testRoot
    freshInstallPassed = $v1.status -eq "passed"
    upgradePassed = $v2.status -eq "passed"
    unlistedPayloadRejected = $unlistedPayloadRejected
    tamperedArchiveRejected = $tamperRejected
    failureRollbackPassed = $rollbackObserved
    installedTreeManifestPassed = $true
    uninstallPassed = $uninstall.status -eq "passed" -and $installRemoved
    userDataRetained = $userDataRetained
    shellStateUnchanged = $shellStateUnchanged
    v1ArchiveSha256 = $v1ArchiveHash
    v2ArchiveSha256 = $v2ArchiveHash
    unlistedArchiveSha256 = $unlistedArchiveHash
    rejectedArchiveOriginalSha256 = $rejectedArchiveHash
    rollbackFixtureArchiveSha256 = $v3ArchiveHash
    verifiedAt = [DateTimeOffset]::Now.ToString("O")
}
New-Item -ItemType Directory -Force -Path $resolvedOutput | Out-Null
$resultPath = Join-Path $resolvedOutput "installer-lifecycle.json"
[IO.File]::WriteAllText(
    $resultPath,
    ($result | ConvertTo-Json -Depth 4),
    [Text.UTF8Encoding]::new($false))
[pscustomobject]$result
