[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReleaseRoot,
    [ValidateSet("TokenScope-win-x64")]
    [string]$ReleaseName = "TokenScope-win-x64"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Assert-SamePath {
    param(
        [Parameter(Mandatory = $true)][string]$Observed,
        [Parameter(Mandatory = $true)][string]$Expected,
        [Parameter(Mandatory = $true)][string]$Description
    )

    $resolvedObserved = [IO.Path]::GetFullPath($Observed).TrimEnd("\")
    $resolvedExpected = [IO.Path]::GetFullPath($Expected).TrimEnd("\")
    if (-not $resolvedObserved.Equals(
        $resolvedExpected,
        [StringComparison]::OrdinalIgnoreCase)) {
        throw "$Description does not identify this release candidate."
    }
}

function Assert-ClosedWorldManifest {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)][string]$ExpectedManifestSha256,
        [Parameter(Mandatory = $true)][int]$ExpectedEntries,
        [switch]$ManifestIsInsideRoot,
        [switch]$IgnoreBuildArtifacts
    )

    if ($ExpectedEntries -le 0 -or
        -not (Test-Path -LiteralPath $Root -PathType Container) -or
        -not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "A verified closed-world input is missing or empty."
    }
    $actualManifestHash = (
        Get-FileHash -LiteralPath $ManifestPath -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    if (-not $actualManifestHash.Equals(
        $ExpectedManifestSha256,
        [StringComparison]::OrdinalIgnoreCase)) {
        throw "A verified closed-world manifest changed after portable verification."
    }

    $resolvedRoot = [IO.Path]::GetFullPath($Root).TrimEnd("\")
    $resolvedManifest = [IO.Path]::GetFullPath($ManifestPath)
    $seen = New-Object "Collections.Generic.HashSet[string]" (
        [StringComparer]::OrdinalIgnoreCase)
    $strictUtf8 = [Text.UTF8Encoding]::new($false, $true)
    $lines = @([IO.File]::ReadAllLines($resolvedManifest, $strictUtf8))
    if ($lines.Count -ne $ExpectedEntries) {
        throw "A verified closed-world manifest entry count changed."
    }
    foreach ($line in $lines) {
        if ($line -notmatch '\A(?<hash>[0-9a-f]{64})  (?<path>.+)\z') {
            throw "Malformed closed-world SHA-256 manifest entry."
        }
        $relative = $Matches.path.Replace("/", "\")
        if ([IO.Path]::IsPathRooted($relative)) {
            throw "Closed-world manifest path must be relative."
        }
        $candidate = [IO.Path]::GetFullPath((Join-Path $resolvedRoot $relative))
        if (-not $candidate.StartsWith(
            $resolvedRoot + "\",
            [StringComparison]::OrdinalIgnoreCase) -or
            $candidate.Equals(
                $resolvedManifest,
                [StringComparison]::OrdinalIgnoreCase)) {
            throw "Closed-world manifest path escapes its root or lists itself."
        }
        $normalized = $candidate.Substring(
            $resolvedRoot.Length).TrimStart("\").Replace("\", "/")
        if (-not $seen.Add($normalized) -or
            -not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            throw "Closed-world manifest has a duplicate or missing file."
        }
        $actualFileHash = (
            Get-FileHash -LiteralPath $candidate -Algorithm SHA256
        ).Hash.ToLowerInvariant()
        if (-not $actualFileHash.Equals(
            $Matches.hash,
            [StringComparison]::OrdinalIgnoreCase)) {
            throw "Closed-world file changed after portable verification: $normalized"
        }
    }

    $observed = @(Get-ChildItem -LiteralPath $resolvedRoot -File -Recurse -Force |
        Where-Object {
            if ($ManifestIsInsideRoot -and $_.FullName.Equals(
                    $resolvedManifest,
                    [StringComparison]::OrdinalIgnoreCase)) {
                return $false
            }
            if ($IgnoreBuildArtifacts -and
                $_.FullName -match '\\(bin|obj)\\') {
                return $false
            }
            return $true
        })
    if ($observed.Count -ne $seen.Count) {
        throw "Closed-world file count changed after portable verification."
    }
    foreach ($file in $observed) {
        $relative = $file.FullName.Substring(
            $resolvedRoot.Length).TrimStart("\").Replace("\", "/")
        if (-not $seen.Contains($relative)) {
            throw "Closed-world root gained an unmanifested file: $relative"
        }
    }
    return $actualManifestHash
}

$workspaceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\..\.."))
$outputsRoot = [IO.Path]::GetFullPath(
    (Join-Path $workspaceRoot "outputs")).TrimEnd("\")
$resolvedReleaseRoot = [IO.Path]::GetFullPath($ReleaseRoot).TrimEnd("\")
if (-not $resolvedReleaseRoot.StartsWith(
    $outputsRoot + "\",
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "ReleaseRoot must be a child of the workspace outputs directory."
}

$archivePath = Join-Path $resolvedReleaseRoot "$ReleaseName.zip"
$hashPath = Join-Path $resolvedReleaseRoot "$ReleaseName.zip.sha256"
$verificationPath = Join-Path $resolvedReleaseRoot "$ReleaseName.verification.json"
$sbomPath = Join-Path $resolvedReleaseRoot "$ReleaseName.sbom.cdx.json"
$provenancePath = Join-Path $resolvedReleaseRoot "$ReleaseName.provenance.json"
$releaseDirectory = Join-Path $resolvedReleaseRoot $ReleaseName
foreach ($required in @(
        $archivePath,
        $hashPath,
        $verificationPath,
        $sbomPath,
        $provenancePath)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Verified release input is missing: $required"
    }
}
$verification = Get-Content -LiteralPath $verificationPath -Raw -Encoding UTF8 |
    ConvertFrom-Json
$expectedLiveRuntimeExclusions = @(
    "runtime.log",
    "runtime.log.previous",
    "tokenscope.db",
    "tokenscope.db-shm",
    "tokenscope.db-wal",
    "tokenscope.db.writer.lock",
    "WebView2"
) | Sort-Object
[string[]]$requiredLiveRuntimeExclusions =
    if ($verification.realUserDataVerificationMode -eq
        "immutable-files-sha256-with-live-runtime-exclusions") {
        @($expectedLiveRuntimeExclusions)
    }
    elseif ($verification.realUserDataVerificationMode -eq
        "full-tree-sha256") {
        @()
    }
    else {
        throw "Portable verification declared an unknown real-user-data verification mode."
    }
[string[]]$observedLiveRuntimeExclusions = @(
    $verification.realUserDataVolatileTopLevelNames |
        Where-Object { $null -ne $_ }) | Sort-Object
$observedLiveRuntimeExclusionsCount =
    ($observedLiveRuntimeExclusions | Measure-Object).Count
$requiredLiveRuntimeExclusionsCount =
    ($requiredLiveRuntimeExclusions | Measure-Object).Count
$observedLiveRuntimeExclusionsText =
    if ($observedLiveRuntimeExclusionsCount -eq 0) {
        ""
    }
    else {
        [string]::Join("`n", $observedLiveRuntimeExclusions)
    }
$requiredLiveRuntimeExclusionsText =
    if ($requiredLiveRuntimeExclusionsCount -eq 0) {
        ""
    }
    else {
        [string]::Join("`n", $requiredLiveRuntimeExclusions)
    }
$liveRuntimeExclusionsValid =
    $observedLiveRuntimeExclusionsCount -eq
        $requiredLiveRuntimeExclusionsCount -and
    $observedLiveRuntimeExclusionsText.Equals(
        $requiredLiveRuntimeExclusionsText,
        [StringComparison]::OrdinalIgnoreCase)
if ($verification.verificationSchema -ne
        "tokenscope.portable-verification/v3" -or
    $verification.internalSmokeStatus -ne "passed" -or
    $verification.smokeExitCode -ne 0 -or
    -not $verification.smokeProcessStopped -or
    $verification.manifestPassed -ne $verification.manifestEntries -or
    $verification.manifestEntries -le 0 -or
    $verification.sourceManifestPassed -ne $verification.sourceManifestEntries -or
    $verification.sourceManifestEntries -le 0 -or
    $verification.sbomSha256 -notmatch '\A[0-9a-f]{64}\z' -or
    $verification.provenanceSha256 -notmatch '\A[0-9a-f]{64}\z' -or
    $verification.thirdPartyNoticesContract -ne
        "tokenscope.third_party_notices/v1" -or
    $verification.thirdPartyNoticesSha256 -notmatch '\A[0-9a-f]{64}\z' -or
    -not $verification.thirdPartyNoticesRegeneratedByteIdentical -or
    -not $verification.thirdPartyNoticesPublishInventoryIncluded -or
    $verification.firstPartyBinaryManifestContract -ne
        "tokenscope.first_party_binary_inventory/v1" -or
    $verification.firstPartyBinaryManifestSha256 -notmatch
        '\A[0-9a-f]{64}\z' -or
    $verification.firstPartyBinaryManifestEntries -ne 5 -or
    -not $verification.firstPartyBinaryManifestExactMatch -or
    $verification.sourceRevision -notmatch '\A[0-9a-f]{40}\z' -or
    $verification.sourceTreeState -ne "clean" -or
    -not $verification.archiveContainsExecutable -or
    -not $verification.archiveContainsCli -or
    $verification.cliRequiredFileCount -ne 4 -or
    $verification.cliPublishLogSuccessEvidenceLines -le 0 -or
    $verification.cliProductVersion -ne $verification.expectedProductVersion -or
    $verification.cliFileVersion -ne $verification.expectedFileVersion -or
    $verification.cliMissingStatusExitCode -ne 2 -or
    -not $verification.cliMissingStatusDidNotCreateDataDirectory -or
    $verification.cliStatusExitCode -ne 0 -or
    $verification.cliDoctorExitCode -ne 0 -or
    -not $verification.cliReadOnlyContractPassed -or
    -not $verification.cliDataTreeFileHashMtimeSizeUnchanged -or
    $verification.productFullDashboardSurface -ne "system-browser" -or
    $verification.productFullDashboardSurfaceEvidence -notmatch
        '\Asource-snapshot:src/TokenScope\.App/App\.xaml\.cs@sha256:[0-9a-f]{64}\z' -or
    -not $verification.compactNative.nativeWindowHandleFound -or
    $verification.compactNative.webView2ProcessCount -ne 0 -or
    -not $verification.compactNative.processStopped -or
    -not $verification.overlayNative.nativeWindowHandleFound -or
    $verification.overlayNative.webView2ProcessCount -ne 0 -or
    -not $verification.overlayNative.processStopped -or
    -not $verification.idleHiddenProcessStopped -or
    -not $verification.idleHiddenOtelSecretOwnerIsCurrentUser -or
    -not $verification.idleHiddenOtelSecretAclProtected -or
    $verification.idleHiddenOtelSecretUnapprovedSensitiveAceCount -ne 0 -or
    -not $verification.realUserDataMetadataUnchanged -or
    $verification.preExistingTokenScopeProcessCount -lt 0 -or
    -not $verification.preExistingTokenScopeProcessesPreserved -or
    ($verification.preExistingTokenScopeProcessCount -gt 0 -and
        $verification.realUserDataVerificationMode -ne
            "immutable-files-sha256-with-live-runtime-exclusions") -or
    ($verification.preExistingTokenScopeProcessCount -gt 0 -and
        -not $liveRuntimeExclusionsValid) -or
    ($verification.preExistingTokenScopeProcessCount -eq 0 -and
        ($verification.realUserDataVerificationMode -ne
            "full-tree-sha256" -or
         $observedLiveRuntimeExclusionsCount -ne 0))) {
    throw "The release has not passed the current portable verification contract."
}

Assert-SamePath `
    -Observed $verification.releaseDirectory `
    -Expected $releaseDirectory `
    -Description "Verified release directory"
Assert-SamePath `
    -Observed $verification.archivePath `
    -Expected $archivePath `
    -Description "Verified release archive"
Assert-SamePath `
    -Observed $verification.archiveSha256File `
    -Expected $hashPath `
    -Description "Verified archive SHA-256 sidecar"
Assert-SamePath `
    -Observed $verification.releaseManifestPath `
    -Expected (Join-Path $releaseDirectory "SHA256SUMS.txt") `
    -Description "Verified release manifest"
$sourceSnapshotRoot = Join-Path $resolvedReleaseRoot ".build\source"
$sourceManifestPath = Join-Path `
    $resolvedReleaseRoot `
    "$ReleaseName.source-SHA256SUMS.txt"
$publishLogPath = Join-Path $resolvedReleaseRoot "$ReleaseName.publish.log"
Assert-SamePath `
    -Observed $verification.sourceSnapshotDirectory `
    -Expected $sourceSnapshotRoot `
    -Description "Verified source snapshot"
Assert-SamePath `
    -Observed $verification.sourceManifestPath `
    -Expected $sourceManifestPath `
    -Description "Verified source manifest"
Assert-SamePath `
    -Observed $verification.publishLogPath `
    -Expected $publishLogPath `
    -Description "Verified publish log"
[void](Assert-ClosedWorldManifest `
    -Root $sourceSnapshotRoot `
    -ManifestPath $sourceManifestPath `
    -ExpectedManifestSha256 $verification.sourceManifestSha256 `
    -ExpectedEntries $verification.sourceManifestEntries `
    -IgnoreBuildArtifacts)
[void](Assert-ClosedWorldManifest `
    -Root $releaseDirectory `
    -ManifestPath (Join-Path $releaseDirectory "SHA256SUMS.txt") `
    -ExpectedManifestSha256 $verification.releaseManifestSha256 `
    -ExpectedEntries $verification.manifestEntries `
    -ManifestIsInsideRoot)
$portableEvidenceSources = [ordered]@{
    "LICENSE" = Join-Path $sourceSnapshotRoot "LICENSE"
    "THIRD-PARTY-NOTICES.md" = Join-Path $releaseDirectory "THIRD-PARTY-NOTICES.md"
    "FIRST-PARTY-BINARIES.json" = Join-Path $releaseDirectory "FIRST-PARTY-BINARIES.json"
    "SOURCE-SHA256SUMS.txt" = $sourceManifestPath
    "$ReleaseName.sbom.cdx.json" = $sbomPath
    "$ReleaseName.provenance.json" = $provenancePath
}
foreach ($evidence in $portableEvidenceSources.GetEnumerator()) {
    $publishedEvidencePath = Join-Path $releaseDirectory $evidence.Key
    if (-not (Test-Path -LiteralPath $evidence.Value -PathType Leaf) -or
        -not (Test-Path -LiteralPath $publishedEvidencePath -PathType Leaf)) {
        throw "Verified portable release is missing required evidence: $($evidence.Key)"
    }
    $sourceEvidenceHash = (Get-FileHash -LiteralPath $evidence.Value -Algorithm SHA256).Hash
    $publishedEvidenceHash = (Get-FileHash -LiteralPath $publishedEvidencePath -Algorithm SHA256).Hash
    if (-not $sourceEvidenceHash.Equals(
            $publishedEvidenceHash,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Verified portable evidence differs from its source: $($evidence.Key)"
    }
}
$sbomSha256 = (Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash.ToLowerInvariant()
$provenanceSha256 = (Get-FileHash -LiteralPath $provenancePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($sbomSha256 -ne $verification.sbomSha256 -or
    $provenanceSha256 -ne $verification.provenanceSha256) {
    throw "Release SBOM or provenance sidecar changed after portable verification."
}
$provenance = Get-Content -LiteralPath $provenancePath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($provenance.schemaVersion -ne "tokenscope.portable-provenance/v2" -or
    $provenance.sourceRevision -ne $verification.sourceRevision -or
    $provenance.sourceTreeState -ne $verification.sourceTreeState -or
    $provenance.sourceManifest.fileName -ne "SOURCE-SHA256SUMS.txt" -or
    $provenance.sourceManifest.sha256 -ne $verification.sourceManifestSha256 -or
    $provenance.sbom.fileName -ne "$ReleaseName.sbom.cdx.json" -or
    $provenance.sbom.sha256 -ne $verification.sbomSha256 -or
    $provenance.thirdPartyNotices.contract -ne
        "tokenscope.third_party_notices/v1" -or
    $provenance.thirdPartyNotices.fileName -ne "THIRD-PARTY-NOTICES.md" -or
    $provenance.thirdPartyNotices.sha256 -ne
        $verification.thirdPartyNoticesSha256 -or
    -not $provenance.thirdPartyNotices.publishInventoryIncluded -or
    $provenance.thirdPartyNotices.selfContainedRuntimeIncluded -ne
        $verification.selfContained -or
    $provenance.firstPartyBinaryManifest.contract -ne
        "tokenscope.first_party_binary_inventory/v1" -or
    $provenance.firstPartyBinaryManifest.fileName -ne
        "FIRST-PARTY-BINARIES.json" -or
    $provenance.firstPartyBinaryManifest.sha256 -ne
        $verification.firstPartyBinaryManifestSha256 -or
    $provenance.firstPartyBinaryManifest.entries -ne 5 -or
    $provenance.cli.project -ne "src/TokenScope.Cli/TokenScope.Cli.csproj" -or
    $provenance.cli.files.executable.fileName -ne "TokenScope.Cli.exe" -or
    $provenance.cli.files.executable.sha256 -notmatch '\A[0-9a-f]{64}\z' -or
    $provenance.cli.files.managedAssembly.fileName -ne "TokenScope.Cli.dll" -or
    $provenance.cli.files.managedAssembly.sha256 -notmatch '\A[0-9a-f]{64}\z' -or
    $provenance.cli.files.dependencyManifest.fileName -ne "TokenScope.Cli.deps.json" -or
    $provenance.cli.files.dependencyManifest.sha256 -notmatch '\A[0-9a-f]{64}\z' -or
    $provenance.cli.files.runtimeConfig.fileName -ne "TokenScope.Cli.runtimeconfig.json" -or
    $provenance.cli.files.runtimeConfig.sha256 -notmatch '\A[0-9a-f]{64}\z') {
    throw "Release provenance sidecar does not match the verified portable evidence."
}
$publishLogHash = (
    Get-FileHash -LiteralPath $publishLogPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if (-not $publishLogHash.Equals(
    $verification.publishLogSha256,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "The verified publish log changed after portable verification."
}
$archiveSidecarHash = (
    Get-FileHash -LiteralPath $hashPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if (-not $archiveSidecarHash.Equals(
    $verification.archiveSha256FileSha256,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "The archive SHA-256 sidecar changed after portable verification."
}
$productShapeSourcePath = Join-Path `
    $sourceSnapshotRoot `
    "src\TokenScope.App\App.xaml.cs"
$productShapeSourceHash = (
    Get-FileHash -LiteralPath $productShapeSourcePath -Algorithm SHA256
).Hash.ToLowerInvariant()
$evidenceSourceHash = (
    $verification.productFullDashboardSurfaceEvidence -split '@sha256:'
)[-1]
if (-not $productShapeSourceHash.Equals(
    $evidenceSourceHash,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "The system-browser product-shape evidence does not match App.xaml.cs."
}
$verificationSha256 = (
    Get-FileHash -LiteralPath $verificationPath -Algorithm SHA256
).Hash.ToLowerInvariant()

$archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
if (-not $archiveHash.Equals(
    $verification.archiveSha256,
    [StringComparison]::OrdinalIgnoreCase)) {
    throw "The release archive changed after portable verification."
}
$declaredArchiveHash = (
    (Get-Content -LiteralPath $hashPath -Raw -Encoding UTF8) -split "\s+"
)[0].Trim()
if ($declaredArchiveHash -notmatch '\A[0-9a-fA-F]{64}\z' -or
    -not $archiveHash.Equals(
        $declaredArchiveHash,
        [StringComparison]::OrdinalIgnoreCase)) {
    throw "The release archive SHA-256 sidecar is malformed or stale."
}
$releaseExecutable = Join-Path $releaseDirectory "TokenScope.exe"
if (-not (Test-Path -LiteralPath $releaseExecutable -PathType Leaf)) {
    throw "The verified release directory is missing TokenScope.exe."
}
$productVersion = (Get-Item -LiteralPath $releaseExecutable).VersionInfo.ProductVersion
$fileVersion = (Get-Item -LiteralPath $releaseExecutable).VersionInfo.FileVersion
if ([string]::IsNullOrWhiteSpace($productVersion) -or
    [string]::IsNullOrWhiteSpace($fileVersion) -or
    -not $productVersion.Equals(
        [string]$verification.productVersion,
        [StringComparison]::Ordinal) -or
    -not $fileVersion.Equals(
        [string]$verification.fileVersion,
        [StringComparison]::Ordinal) -or
    -not $productVersion.Equals(
        [string]$verification.expectedProductVersion,
        [StringComparison]::Ordinal) -or
    -not $fileVersion.Equals(
        [string]$verification.expectedFileVersion,
        [StringComparison]::Ordinal)) {
    throw "The verified executable version metadata is missing or inconsistent."
}
if (-not $productVersion.Equals(
        [string]$provenance.productVersion,
        [StringComparison]::Ordinal)) {
    throw "The portable provenance product version does not match the verified executable."
}

$installerRoot = Join-Path ([IO.Path]::GetTempPath()) (
    "tokenscope-installer-" + [Guid]::NewGuid().ToString("N"))
$targetPath = Join-Path $resolvedReleaseRoot "TokenScope-Setup.exe"
$setupVerificationPath = Join-Path `
    $resolvedReleaseRoot `
    "TokenScope-Setup.verification.json"
foreach ($freshTarget in @($targetPath, $setupVerificationPath)) {
    if (Test-Path -LiteralPath $freshTarget) {
        throw (
            "Refusing to overwrite an existing final installer artifact; " +
            "use a fresh release root.")
    }
}
$iexpressTarget = Join-Path $installerRoot "TokenScope-Setup.exe"
New-Item -ItemType Directory -Path $installerRoot | Out-Null
try {
    $embeddedFileNames = @(
        "TokenScope-win-x64.zip",
        "TokenScope-win-x64.zip.sha256",
        "Install-TokenScope.ps1",
        "Uninstall-TokenScope.ps1",
        "INSTALL.cmd",
        "LICENSE",
        "THIRD-PARTY-NOTICES.md",
        "FIRST-PARTY-BINARIES.json",
        "SOURCE-SHA256SUMS.txt",
        "$ReleaseName.sbom.cdx.json",
        "$ReleaseName.provenance.json")
    Copy-Item -LiteralPath $archivePath `
        -Destination (Join-Path $installerRoot "TokenScope-win-x64.zip")
    Copy-Item -LiteralPath $hashPath `
        -Destination (Join-Path $installerRoot "TokenScope-win-x64.zip.sha256")
    foreach ($name in @(
        "Install-TokenScope.ps1",
        "Uninstall-TokenScope.ps1",
        "INSTALL.cmd")) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "installer\$name") `
            -Destination $installerRoot
    }
    foreach ($name in $portableEvidenceSources.Keys) {
        Copy-Item -LiteralPath (Join-Path $releaseDirectory $name) `
            -Destination $installerRoot
    }

    $sedPath = Join-Path $installerRoot "TokenScope.sed"
    $source = $installerRoot.TrimEnd("\") + "\"
    $sed = @"
[Version]
Class=IEXPRESS
SEDVersion=3
[Options]
PackagePurpose=InstallApp
ShowInstallProgramWindow=1
HideExtractAnimation=0
UseLongFileName=1
InsideCompressed=0
CAB_FixedSize=0
CAB_ResvCodeSigning=0
RebootMode=N
InstallPrompt=%InstallPrompt%
DisplayLicense=LICENSE
FinishMessage=
TargetName=%TargetName%
FriendlyName=%FriendlyName%
AppLaunched=INSTALL.cmd
PostInstallCmd=<None>
AdminQuietInstCmd=
UserQuietInstCmd=
SourceFiles=SourceFiles
[Strings]
InstallPrompt=Install TokenScope $productVersion for the current Windows user?
TargetName=$iexpressTarget
FriendlyName=TokenScope $productVersion Setup
FILE0=TokenScope-win-x64.zip
FILE1=TokenScope-win-x64.zip.sha256
FILE2=Install-TokenScope.ps1
FILE3=Uninstall-TokenScope.ps1
FILE4=INSTALL.cmd
FILE5=LICENSE
FILE6=THIRD-PARTY-NOTICES.md
FILE7=FIRST-PARTY-BINARIES.json
FILE8=SOURCE-SHA256SUMS.txt
FILE9=$ReleaseName.sbom.cdx.json
FILE10=$ReleaseName.provenance.json
[SourceFiles]
SourceFiles0=$source
[SourceFiles0]
%FILE0%=
%FILE1%=
%FILE2%=
%FILE3%=
%FILE4%=
%FILE5%=
%FILE6%=
%FILE7%=
%FILE8%=
%FILE9%=
%FILE10%=
"@
    [IO.File]::WriteAllText(
        $sedPath,
        $sed,
        [Text.UTF8Encoding]::new($false))

    $iexpress = Join-Path $env:WINDIR "System32\iexpress.exe"
    if (-not (Test-Path -LiteralPath $iexpress -PathType Leaf)) {
        throw "Windows IExpress is unavailable."
    }
    $iexpressProcess = Start-Process -FilePath $iexpress `
        -ArgumentList @("/N", "/Q", $sedPath) `
        -WindowStyle Hidden -PassThru -Wait
    if ($iexpressProcess.ExitCode -ne 0) {
        throw "IExpress exited with code $($iexpressProcess.ExitCode)."
    }
    $deadline = [DateTimeOffset]::Now.AddMinutes(5)
    $stableLength = -1L
    $stableSamples = 0
    while ([DateTimeOffset]::Now -lt $deadline) {
        if (Test-Path -LiteralPath $iexpressTarget -PathType Leaf) {
            $length = (Get-Item -LiteralPath $iexpressTarget).Length
            if ($length -eq $stableLength) {
                $stableSamples++
            }
            else {
                $stableLength = $length
                $stableSamples = 0
            }
            if ($stableSamples -ge 4) {
                break
            }
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not (Test-Path -LiteralPath $iexpressTarget -PathType Leaf) -or
        $stableSamples -lt 4) {
        throw "IExpress output was missing or never stabilized."
    }

    $extractRoot = Join-Path $installerRoot "verification-extract"
    New-Item -ItemType Directory -Path $extractRoot | Out-Null
    $extract = Start-Process -FilePath $iexpressTarget `
        -ArgumentList @("/Q", "/T:$extractRoot", "/C") `
        -WindowStyle Hidden -PassThru -Wait
    if ($extract.ExitCode -ne 0) {
        throw "Installer extraction verification failed with code $($extract.ExitCode)."
    }
    foreach ($embeddedFileName in $embeddedFileNames) {
        $sourceFile = Join-Path $installerRoot $embeddedFileName
        $extractedFile = Join-Path $extractRoot $embeddedFileName
        if (-not (Test-Path -LiteralPath $extractedFile -PathType Leaf)) {
            throw "Installer extraction is missing $embeddedFileName."
        }
        $sourceFileHash = (
            Get-FileHash -LiteralPath $sourceFile -Algorithm SHA256
        ).Hash
        $extractedFileHash = (
            Get-FileHash -LiteralPath $extractedFile -Algorithm SHA256
        ).Hash
        if (-not $sourceFileHash.Equals(
            $extractedFileHash,
            [StringComparison]::OrdinalIgnoreCase)) {
            throw "Installer extraction changed $embeddedFileName."
        }
    }
    $embeddedArchive = Join-Path $extractRoot "TokenScope-win-x64.zip"
    $embeddedHash = (Get-FileHash -LiteralPath $embeddedArchive -Algorithm SHA256).Hash
    if (-not $embeddedHash.Equals(
        $archiveHash,
        [StringComparison]::OrdinalIgnoreCase)) {
        throw "Installer embedded archive hash does not match the verified release."
    }
    Move-Item -LiteralPath $iexpressTarget -Destination $targetPath -Force

    $result = [ordered]@{
        status = "passed"
        productVersion = $productVersion
        setupPath = $targetPath
        setupBytes = (Get-Item -LiteralPath $targetPath).Length
        setupSha256 = (
            Get-FileHash -LiteralPath $targetPath -Algorithm SHA256
        ).Hash.ToLowerInvariant()
        releaseArchiveSha256 = $archiveHash.ToLowerInvariant()
        embeddedArchiveSha256 = $embeddedHash.ToLowerInvariant()
        embeddedPayloadVerified = $true
        embeddedPayloadFiles = $embeddedFileNames.Count
        portableVerification = $verificationPath
        portableVerificationSha256 = $verificationSha256
        sourceManifestSha256 =
            $verification.sourceManifestSha256.ToLowerInvariant()
        sbomSha256 = $sbomSha256
        provenanceSha256 = $provenanceSha256
        thirdPartyNoticesSha256 =
            $verification.thirdPartyNoticesSha256.ToLowerInvariant()
        thirdPartyNoticesRegeneratedByteIdentical = $true
        firstPartyBinaryManifestSha256 =
            $verification.firstPartyBinaryManifestSha256.ToLowerInvariant()
        firstPartyBinaryManifestExactMatch = $true
        sourceRevision = $verification.sourceRevision
        sourceTreeState = $verification.sourceTreeState
        portableCliVerified = $true
        portableCliStatusExitCode = $verification.cliStatusExitCode
        portableCliDoctorExitCode = $verification.cliDoctorExitCode
        portableCliReadOnlyDataUnchanged =
            $verification.cliDataTreeFileHashMtimeSizeUnchanged
        releaseManifestSha256 =
            $verification.releaseManifestSha256.ToLowerInvariant()
        publishLogSha256 = $publishLogHash
        startupCommand = '"%LOCALAPPDATA%\Programs\TokenScope\TokenScope.exe" --startup'
        uninstallPreservesUserData = $true
    }
    [IO.File]::WriteAllText(
        $setupVerificationPath,
        ($result | ConvertTo-Json -Depth 4),
        [Text.UTF8Encoding]::new($false))
    [pscustomobject]$result
}
finally {
    $resolvedInstallerRoot = [IO.Path]::GetFullPath($installerRoot).TrimEnd("\")
    $resolvedTemporaryRoot = [IO.Path]::GetFullPath(
        [IO.Path]::GetTempPath()).TrimEnd("\")
    if ((Test-Path -LiteralPath $resolvedInstallerRoot -PathType Container) -and
        $resolvedInstallerRoot.StartsWith(
            $resolvedTemporaryRoot + "\tokenscope-installer-",
            [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedInstallerRoot -Recurse -Force
    }
}
