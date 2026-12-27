[CmdletBinding(PositionalBinding = $false)]
param(
    [AllowEmptyString()]
    [string]$TestRoot = "",
    [switch]$NonInteractive,
    [switch]$InjectFailureAfterSwap
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$productName = "TokenScope"
$archivePath = Join-Path $PSScriptRoot "TokenScope-win-x64.zip"
$hashPath = Join-Path $PSScriptRoot "TokenScope-win-x64.zip.sha256"
$uninstallerSource = Join-Path $PSScriptRoot "Uninstall-TokenScope.ps1"
$testMode = -not [string]::IsNullOrWhiteSpace($TestRoot)
if ($InjectFailureAfterSwap -and -not $testMode) {
    throw "Failure injection is available only inside an isolated installer test root."
}

if ($testMode) {
    $resolvedTestRoot = [IO.Path]::GetFullPath($TestRoot).TrimEnd("\")
    $testLeaf = Split-Path -Leaf $resolvedTestRoot
    if ($testLeaf -notmatch '\Atokenscope-installer-e2e-[A-Za-z0-9_-]{4,80}\z' -or
        $resolvedTestRoot.Equals(
            [IO.Path]::GetPathRoot($resolvedTestRoot),
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "TestRoot must be a dedicated tokenscope-installer-e2e-* directory."
    }
    $programsRoot = Join-Path $resolvedTestRoot "Programs"
}
else {
    $programsRoot = Join-Path $env:LOCALAPPDATA "Programs"
}

$installDirectory = Join-Path $programsRoot $productName
$expectedInstallDirectory = if ($testMode) {
    Join-Path $resolvedTestRoot "Programs\TokenScope"
}
else {
    Join-Path $env:LOCALAPPDATA "Programs\TokenScope"
}
$expectedInstallDirectory = [IO.Path]::GetFullPath(
    $expectedInstallDirectory).TrimEnd("\")
$resolvedInstallDirectory = [IO.Path]::GetFullPath(
    $installDirectory).TrimEnd("\")
if (-not $resolvedInstallDirectory.Equals(
    $expectedInstallDirectory,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unsafe TokenScope installation target."
}
foreach ($required in @($archivePath, $hashPath, $uninstallerSource)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Required installer payload is missing: $required"
    }
}

function Get-ManifestRecords {
    param([Parameter(Mandatory = $true)][string]$PayloadRoot)

    $manifestPath = Join-Path $PayloadRoot "SHA256SUMS.txt"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "The release payload is missing SHA256SUMS.txt."
    }
    $resolvedPayload = [IO.Path]::GetFullPath($PayloadRoot).TrimEnd("\")
    $seen = New-Object "Collections.Generic.HashSet[string]" (
        [StringComparer]::OrdinalIgnoreCase)
    $records = @()
    foreach ($line in [IO.File]::ReadAllLines($manifestPath)) {
        if ($line -notmatch '\A(?<hash>[0-9a-fA-F]{64})  (?<path>.+)\z') {
            throw "Malformed release manifest entry."
        }
        $relative = $Matches.path.Replace("/", "\")
        if ([IO.Path]::IsPathRooted($relative) -or
            $relative -match '(^|\\)\.\.(\\|$)' -or
            $relative.Contains(":")) {
            throw "Unsafe release manifest path."
        }
        $candidate = [IO.Path]::GetFullPath(
            (Join-Path $resolvedPayload $relative))
        if (-not $candidate.StartsWith(
            $resolvedPayload + "\",
            [StringComparison]::OrdinalIgnoreCase) -or
            -not $seen.Add($relative)) {
            throw "Duplicate or escaping release manifest path."
        }
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            throw "Release manifest file is missing: $relative"
        }
        $actual = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
        if (-not $actual.Equals(
            $Matches.hash,
            [StringComparison]::OrdinalIgnoreCase)) {
            throw "Release manifest hash mismatch: $relative"
        }
        $records += [pscustomobject]@{
            path = $relative.Replace("\", "/")
            sha256 = $actual.ToLowerInvariant()
        }
    }
    $payloadFiles = @(Get-ChildItem -LiteralPath $resolvedPayload -File -Recurse |
        Where-Object {
            -not $_.FullName.Equals(
                $manifestPath,
                [StringComparison]::OrdinalIgnoreCase)
        })
    if ($payloadFiles.Count -ne $records.Count) {
        throw "Release manifest does not describe the complete payload."
    }
    foreach ($file in $payloadFiles) {
        $relative = $file.FullName.Substring(
            $resolvedPayload.Length).TrimStart("\").Replace("\", "/")
        if (-not $seen.Contains($relative.Replace("/", "\"))) {
            throw "Unlisted release payload file: $relative"
        }
    }
    return $records
}

function Write-InstalledTreeManifest {
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [Parameter(Mandatory = $true)][string]$Version,
        [Parameter(Mandatory = $true)][string]$ArchiveSha256
    )

    $manifestPath = Join-Path $Directory "installed-tree.manifest.json"
    $resolvedDirectory = [IO.Path]::GetFullPath($Directory).TrimEnd("\")
    $files = @(Get-ChildItem -LiteralPath $resolvedDirectory -File -Recurse |
        Where-Object {
            -not $_.FullName.Equals(
                $manifestPath,
                [StringComparison]::OrdinalIgnoreCase)
        } |
        Sort-Object FullName |
        ForEach-Object {
            [ordered]@{
                path = $_.FullName.Substring(
                    $resolvedDirectory.Length).TrimStart("\").Replace("\", "/")
                bytes = $_.Length
                sha256 = (
                    Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256
                ).Hash.ToLowerInvariant()
            }
        })
    $document = [ordered]@{
        schemaVersion = "tokenscope.installed-tree/v1"
        productVersion = $Version
        archiveSha256 = $ArchiveSha256
        generatedAt = [DateTimeOffset]::Now.ToString("O")
        files = $files
    }
    [IO.File]::WriteAllText(
        $manifestPath,
        ($document | ConvertTo-Json -Depth 6),
        [Text.UTF8Encoding]::new($false))
    return $manifestPath
}

function Get-NamedRegistryValueSnapshot {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Name
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return [pscustomobject]@{
            exists = $false
            value = $null
            kind = $null
        }
    }
    $key = Get-Item -LiteralPath $Path -ErrorAction Stop
    $matchedName = @($key.GetValueNames() | Where-Object {
        $_.Equals($Name, [StringComparison]::OrdinalIgnoreCase)
    }) | Select-Object -First 1
    if ($null -eq $matchedName) {
        return [pscustomobject]@{
            exists = $false
            value = $null
            kind = $null
        }
    }
    return [pscustomobject]@{
        exists = $true
        value = $key.GetValue(
            $matchedName,
            $null,
            [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        kind = $key.GetValueKind($matchedName)
    }
}

function Restore-NamedRegistryValueSnapshot {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)]$Snapshot
    )

    if (-not $Snapshot.exists) {
        Remove-ItemProperty -LiteralPath $Path -Name $Name `
            -ErrorAction SilentlyContinue
        return
    }
    New-Item -Path $Path -Force | Out-Null
    $key = Get-Item -LiteralPath $Path -ErrorAction Stop
    $key.SetValue($Name, $Snapshot.value, $Snapshot.kind)
}

function Get-RegistryKeySnapshot {
    param([Parameter(Mandatory = $true)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) {
        return [pscustomobject]@{
            exists = $false
            values = @()
        }
    }
    $key = Get-Item -LiteralPath $Path -ErrorAction Stop
    $values = @($key.GetValueNames() | ForEach-Object {
        [pscustomobject]@{
            name = $_
            value = $key.GetValue(
                $_,
                $null,
                [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            kind = $key.GetValueKind($_)
        }
    })
    return [pscustomobject]@{
        exists = $true
        values = $values
    }
}

function Restore-RegistryKeySnapshot {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Snapshot
    )

    Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue
    if (-not $Snapshot.exists) {
        return
    }
    New-Item -Path $Path -Force | Out-Null
    $key = Get-Item -LiteralPath $Path -ErrorAction Stop
    foreach ($entry in $Snapshot.values) {
        $key.SetValue($entry.name, $entry.value, $entry.kind)
    }
}

$declaredHash = ((Get-Content -LiteralPath $hashPath -Raw) -split "\s+")[0].Trim()
if ($declaredHash -notmatch '\A[0-9a-fA-F]{64}\z') {
    throw "Malformed archive SHA-256 sidecar."
}
$actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
if (-not $actualHash.Equals(
    $declaredHash,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "TokenScope release archive SHA-256 verification failed."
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
    throw "Exit the installed TokenScope from its tray icon before upgrading."
}

New-Item -ItemType Directory -Path $programsRoot -Force | Out-Null
$stagingRoot = Join-Path $programsRoot (
    "TokenScope.installing-" + [Guid]::NewGuid().ToString("N"))
$backupDirectory = Join-Path $programsRoot (
    "TokenScope.backup-" + [DateTimeOffset]::Now.ToString("yyyyMMddHHmmssfff"))
$swapped = $false
$hadExistingInstall = Test-Path -LiteralPath $installDirectory -PathType Container
$shellSnapshotCaptured = $false
$runValueSnapshot = $null
$uninstallKeySnapshot = $null
$shortcutExisted = $false
$shortcutBytes = $null
$runPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$uninstallKey =
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TokenScope"
$shortcutPath = Join-Path (
    [Environment]::GetFolderPath("Programs")) "TokenScope.lnk"
try {
    New-Item -ItemType Directory -Path $stagingRoot | Out-Null
    Expand-Archive -LiteralPath $archivePath -DestinationPath $stagingRoot -Force
    $payload = Join-Path $stagingRoot "TokenScope-win-x64"
    if (-not (Test-Path -LiteralPath (Join-Path $payload "TokenScope.exe") -PathType Leaf)) {
        $payload = $stagingRoot
    }
    $payloadExecutable = Join-Path $payload "TokenScope.exe"
    if (-not (Test-Path -LiteralPath $payloadExecutable -PathType Leaf)) {
        throw "The verified archive does not contain TokenScope.exe."
    }
    $releaseManifestRecords = @(Get-ManifestRecords -PayloadRoot $payload)

    $productVersion = (Get-Item -LiteralPath $payloadExecutable).VersionInfo.ProductVersion
    if ([string]::IsNullOrWhiteSpace($productVersion)) {
        $fixtureVersion = Join-Path $payload "version.txt"
        if ($testMode -and (Test-Path -LiteralPath $fixtureVersion -PathType Leaf)) {
            $productVersion = (Get-Content -LiteralPath $fixtureVersion -Raw).Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($productVersion)) {
        throw "The release payload has no product version."
    }

    if ($hadExistingInstall) {
        Move-Item -LiteralPath $installDirectory -Destination $backupDirectory
    }
    Move-Item -LiteralPath $payload -Destination $installDirectory
    $swapped = $true
    Copy-Item -LiteralPath $uninstallerSource `
        -Destination (Join-Path $installDirectory "Uninstall-TokenScope.ps1") `
        -Force
    $installedManifestPath = Write-InstalledTreeManifest `
        -Directory $installDirectory `
        -Version $productVersion `
        -ArchiveSha256 $actualHash.ToLowerInvariant()

    if ($InjectFailureAfterSwap) {
        throw "Injected installer failure after payload swap."
    }

    if (-not $testMode) {
        $runValueSnapshot = Get-NamedRegistryValueSnapshot `
            -Path $runPath `
            -Name $productName
        $uninstallKeySnapshot = Get-RegistryKeySnapshot -Path $uninstallKey
        $shortcutExisted = Test-Path -LiteralPath $shortcutPath -PathType Leaf
        if ($shortcutExisted) {
            $shortcutBytes = [IO.File]::ReadAllBytes($shortcutPath)
        }
        $shellSnapshotCaptured = $true

        New-Item -Path $runPath -Force | Out-Null
        $runCommand = '"' + (Join-Path $installDirectory "TokenScope.exe") +
            '" --startup'
        New-ItemProperty -Path $runPath -Name $productName -Value $runCommand `
            -PropertyType String -Force | Out-Null

        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = Join-Path $installDirectory "TokenScope.exe"
        $shortcut.WorkingDirectory = $installDirectory
        $shortcut.Description = "TokenScope Codex token dashboard"
        $shortcut.Save()

        New-Item -Path $uninstallKey -Force | Out-Null
        $uninstallScript = Join-Path $installDirectory "Uninstall-TokenScope.ps1"
        $uninstallCommand =
            'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "' +
            $uninstallScript + '"'
        $properties = [ordered]@{
            DisplayName = "TokenScope"
            DisplayVersion = $productVersion
            Publisher = "TokenScope Local"
            InstallLocation = $installDirectory
            DisplayIcon = Join-Path $installDirectory "TokenScope.exe"
            UninstallString = $uninstallCommand
        }
        foreach ($entry in $properties.GetEnumerator()) {
            New-ItemProperty -Path $uninstallKey -Name $entry.Key `
                -Value $entry.Value -PropertyType String -Force | Out-Null
        }
        New-ItemProperty -Path $uninstallKey -Name NoModify `
            -Value 1 -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path $uninstallKey -Name NoRepair `
            -Value 1 -PropertyType DWord -Force | Out-Null
    }

    if (Test-Path -LiteralPath $backupDirectory) {
        Remove-Item -LiteralPath $backupDirectory -Recurse -Force
    }
}
catch {
    $originalException = $_.Exception
    $rollbackFailures = New-Object "Collections.Generic.List[string]"
    try {
        if ($swapped -and (Test-Path -LiteralPath $installDirectory)) {
            Remove-Item -LiteralPath $installDirectory -Recurse -Force
        }
        if (Test-Path -LiteralPath $backupDirectory) {
            Move-Item -LiteralPath $backupDirectory -Destination $installDirectory
        }
    }
    catch {
        $rollbackFailures.Add("payload: " + $_.Exception.Message)
    }
    if ($shellSnapshotCaptured) {
        try {
            Restore-NamedRegistryValueSnapshot `
                -Path $runPath `
                -Name $productName `
                -Snapshot $runValueSnapshot
        }
        catch {
            $rollbackFailures.Add("startup registration: " + $_.Exception.Message)
        }
        try {
            Restore-RegistryKeySnapshot `
                -Path $uninstallKey `
                -Snapshot $uninstallKeySnapshot
        }
        catch {
            $rollbackFailures.Add("uninstall registration: " + $_.Exception.Message)
        }
        try {
            Remove-Item -LiteralPath $shortcutPath -Force `
                -ErrorAction SilentlyContinue
            if ($shortcutExisted) {
                [IO.File]::WriteAllBytes($shortcutPath, $shortcutBytes)
            }
        }
        catch {
            $rollbackFailures.Add("Start menu shortcut: " + $_.Exception.Message)
        }
    }
    if ($rollbackFailures.Count -gt 0) {
        throw (
            "Installation failed and rollback was incomplete (" +
            ($rollbackFailures -join "; ") +
            "). Original failure: " +
            $originalException.Message)
    }
    throw $originalException
}
finally {
    if (Test-Path -LiteralPath $stagingRoot) {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force
    }
}

$result = [pscustomobject]@{
    status = "passed"
    testMode = $testMode
    installDirectory = $resolvedInstallDirectory
    productVersion = $productVersion
    archiveSha256 = $actualHash.ToLowerInvariant()
    releaseManifestEntries = $releaseManifestRecords.Count
    installedTreeManifest = $installedManifestPath
    executableSha256 = (
        Get-FileHash -LiteralPath $installedExecutable -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    upgradedExistingInstall = $hadExistingInstall
    shellIntegrationApplied = -not $testMode
}
if (-not $NonInteractive -and -not $testMode) {
    Add-Type -AssemblyName System.Windows.Forms
    [Windows.Forms.MessageBox]::Show(
        "TokenScope was installed successfully. It will start hidden at the next sign-in.",
        "TokenScope Setup",
        [Windows.Forms.MessageBoxButtons]::OK,
        [Windows.Forms.MessageBoxIcon]::Information) | Out-Null
}
$result
