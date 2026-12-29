[CmdletBinding(PositionalBinding = $false)]
param(
    [AllowEmptyString()]
    [string]$ReleaseRoot = "",
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z')]
    [string]$ReleaseName = "TokenScope-win-x64",
    [ValidateRange(1, 300)]
    [int]$StartupTimeoutSeconds = 75
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ([System.IO.Path]::IsPathRooted($ReleaseName) -or
    $ReleaseName -in @(".", "..") -or
    $ReleaseName.Contains([System.IO.Path]::DirectorySeparatorChar) -or
    $ReleaseName.Contains([System.IO.Path]::AltDirectorySeparatorChar) -or
    $ReleaseName -notmatch '\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z' -or
    $ReleaseName -match '\A(?i:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z') {
    throw "ReleaseName must be a safe single path segment containing only ASCII letters, digits, underscore, or hyphen."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
if (-not ("TokenScopePackaging.NativeWindows" -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TokenScopePackaging
{
    public static class NativeWindows
    {
        private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int maximumCount);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr window, int command);

        public static IntPtr FindTokenScopeWindow(int processId)
        {
            IntPtr result = IntPtr.Zero;
            EnumWindows(
                delegate(IntPtr window, IntPtr parameter)
                {
                    uint owner;
                    GetWindowThreadProcessId(window, out owner);
                    if (owner != processId)
                    {
                        return true;
                    }

                    var text = new StringBuilder(512);
                    GetWindowText(window, text, text.Capacity);
                    if (text.ToString().IndexOf("TokenScope", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return true;
                    }

                    result = window;
                    return false;
                },
                IntPtr.Zero);
            return result;
        }
    }
}
"@
}

$packagingRoot = Split-Path -Parent $PSCommandPath
$projectRoot = Split-Path -Parent $packagingRoot
$workspaceRoot = Split-Path -Parent (Split-Path -Parent $projectRoot)
$outputsRoot = Join-Path $workspaceRoot "outputs"
if ([string]::IsNullOrWhiteSpace($ReleaseRoot)) {
    $ReleaseRoot = Join-Path $workspaceRoot "outputs\tokenscope_release_rc1_20260726"
}
$ReleaseRoot = [System.IO.Path]::GetFullPath($ReleaseRoot)

$releaseDirectory = Join-Path $ReleaseRoot $ReleaseName
$archivePath = Join-Path $ReleaseRoot "$ReleaseName.zip"
$archiveHashPath = Join-Path $ReleaseRoot "$ReleaseName.zip.sha256"
$sourceManifestPath = Join-Path $ReleaseRoot "$ReleaseName.source-SHA256SUMS.txt"
$sbomPath = Join-Path $ReleaseRoot "$ReleaseName.sbom.cdx.json"
$provenancePath = Join-Path $ReleaseRoot "$ReleaseName.provenance.json"
$publishLogPath = Join-Path $ReleaseRoot "$ReleaseName.publish.log"
$manifestPath = Join-Path $releaseDirectory "SHA256SUMS.txt"
$verificationPath = Join-Path $ReleaseRoot "$ReleaseName.verification.json"
$publishedLicensePath = Join-Path $releaseDirectory "LICENSE"
$publishedThirdPartyNoticesPath = Join-Path $releaseDirectory "THIRD-PARTY-NOTICES.md"
$publishedSourceManifestPath = Join-Path $releaseDirectory "SOURCE-SHA256SUMS.txt"
$publishedSbomPath = Join-Path $releaseDirectory "$ReleaseName.sbom.cdx.json"
$publishedProvenancePath = Join-Path $releaseDirectory "$ReleaseName.provenance.json"
$sourceSnapshotRoot = Join-Path $ReleaseRoot ".build\source"
$testWorkspaceRoot = Join-Path $ReleaseRoot ".tokenscope-test"
$extractDirectory = Join-Path $testWorkspaceRoot (
    "$ReleaseName-$PID-$([System.Guid]::NewGuid().ToString('N'))")
$fixtureSessionsRoot = Join-Path $packagingRoot "fixtures\codex-sessions"
$nativeSettingsFixture = Join-Path $packagingRoot "fixtures\native-settings.json"
$hiddenSettingsFixture = Join-Path $packagingRoot "fixtures\hidden-settings.json"
$isolatedDataDirectory = Join-Path $extractDirectory "isolated-data"
$compactDataDirectory = Join-Path $extractDirectory "compact-data"
$overlayDataDirectory = Join-Path $extractDirectory "overlay-data"
$hiddenDataDirectory = Join-Path $extractDirectory "hidden-data"
$startedProcess = $null
$compactProcess = $null
$overlayProcess = $null
$idleProcess = $null
$verification = $null
$smokeMutex = $null
$smokeMutexAcquired = $false

$resolvedWorkspace = [System.IO.Path]::GetFullPath($workspaceRoot).TrimEnd('\')
$resolvedOutputsRoot = [System.IO.Path]::GetFullPath($outputsRoot).TrimEnd('\')
$resolvedReleaseRoot = [System.IO.Path]::GetFullPath($ReleaseRoot).TrimEnd('\')
if (-not $resolvedOutputsRoot.StartsWith($resolvedWorkspace + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "The workspace outputs directory is outside the workspace: $resolvedOutputsRoot"
}
if ($resolvedReleaseRoot.Equals($resolvedOutputsRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $resolvedReleaseRoot.StartsWith($resolvedOutputsRoot + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ReleaseRoot must be a strict child of the workspace outputs directory: $resolvedReleaseRoot"
}
$resolvedExtract = [System.IO.Path]::GetFullPath($extractDirectory).TrimEnd('\')
if ($resolvedExtract.Equals($resolvedReleaseRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $resolvedExtract.StartsWith($resolvedReleaseRoot + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to manage a smoke directory outside the release root: $resolvedExtract"
}

function Assert-NoReparsePointInPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $resolvedPath = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $pathRoot = [System.IO.Path]::GetPathRoot($resolvedPath)
    $currentPath = $pathRoot
    $rootItem = Get-Item -LiteralPath $pathRoot -Force -ErrorAction Stop
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing a path beneath a reparse-point root: $($rootItem.FullName)"
    }

    $relativePath = $resolvedPath.Substring($pathRoot.Length)
    foreach ($segment in @($relativePath -split '\\' | Where-Object { -not [string]::IsNullOrEmpty($_) })) {
        $currentPath = [System.IO.Path]::Combine($currentPath, $segment)
        if (-not (Test-Path -LiteralPath $currentPath)) {
            break
        }

        $item = Get-Item -LiteralPath $currentPath -Force -ErrorAction Stop
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing a path containing a reparse point: $($item.FullName)"
        }
    }

    return $resolvedPath
}

function Assert-NoReparsePointInTree {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $rootItem = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing to traverse a reparse point: $($rootItem.FullName)"
    }
    if (-not $rootItem.PSIsContainer) {
        return
    }

    $pending = New-Object "System.Collections.Generic.Stack[string]"
    $pending.Push($rootItem.FullName)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        $directoryItem = Get-Item -LiteralPath $directory -Force -ErrorAction Stop
        if (($directoryItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to traverse a directory that became a reparse point: $($directoryItem.FullName)"
        }
        foreach ($child in @(Get-ChildItem -LiteralPath $directory -Force -ErrorAction Stop)) {
            if (($child.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to traverse a tree containing a reparse point: $($child.FullName)"
            }
            if ($child.PSIsContainer) {
                $pending.Push($child.FullName)
            }
        }
    }
}

function Get-GitRevisionTreeEntries {
    param(
        [Parameter(Mandatory = $true)]
        [string]$ProjectRoot,
        [Parameter(Mandatory = $true)]
        [string]$Revision
    )

    $gitCandidates = @(Get-Command -Name "git" -CommandType Application -ErrorAction Stop)
    $git = $gitCandidates[0]
    $treeOutput = @(& $git.Source `
        -C $ProjectRoot `
        -c core.quotepath=false `
        ls-tree -r --full-tree $Revision 2>&1 |
        ForEach-Object { $_.ToString() })
    if ($LASTEXITCODE -ne 0) {
        throw "Portable verification could not enumerate the recorded Git revision."
    }

    $paths = New-Object "System.Collections.Generic.HashSet[string]" (
        [System.StringComparer]::OrdinalIgnoreCase)
    $entries = New-Object System.Collections.Generic.List[object]
    foreach ($line in $treeOutput) {
        if ($line -notmatch '\A(?<mode>[0-9]{6}) (?<type>[a-z]+) (?<object>[0-9a-f]{40})\t(?<path>.+)\z') {
            throw "Recorded Git revision contains an unsupported tree entry."
        }
        $entryMode = $Matches.mode
        $entryType = $Matches.type
        $entryObjectId = $Matches.object
        $relativePath = $Matches.path
        if ($entryType -ne "blob" -or $entryMode -notin @("100644", "100755")) {
            throw "Recorded Git revision contains a non-file source entry: $relativePath"
        }
        if ([System.IO.Path]::IsPathRooted($relativePath) -or
            $relativePath.Contains("\") -or
            $relativePath -match '[\x00-\x1f]' -or
            @($relativePath.Split('/') | Where-Object { $_ -in @("", ".", "..") }).Count -gt 0) {
            throw "Recorded Git revision contains an unsafe source path."
        }
        if (-not $paths.Add($relativePath)) {
            throw "Recorded Git revision contains a case-insensitive duplicate path: $relativePath"
        }
        $entries.Add([pscustomobject]@{
            Path = $relativePath
            ObjectId = $entryObjectId
        })
    }
    if ($entries.Count -eq 0) {
        throw "Recorded Git revision contains no source files."
    }
    return @($entries | ForEach-Object { $_ })
}

function Get-GitObjectIdForFile {
    param(
        [Parameter(Mandatory = $true)]
        [string]$ProjectRoot,
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $gitCandidates = @(Get-Command -Name "git" -CommandType Application -ErrorAction Stop)
    $git = $gitCandidates[0]
    $objectOutput = @(& $git.Source `
        -C $ProjectRoot `
        hash-object --no-filters -- $Path 2>&1 |
        ForEach-Object { $_.ToString().Trim() })
    if ($LASTEXITCODE -ne 0 -or
        $objectOutput.Count -ne 1 -or
        $objectOutput[0] -notmatch '\A[0-9a-f]{40}\z') {
        throw "Portable verification could not hash a snapshotted source file as a Git blob."
    }
    return $objectOutput[0]
}

function Get-LocalIgnoredSourcePaths {
    param([Parameter(Mandatory = $true)][string]$ProjectRoot)

    $gitCandidates = @(Get-Command -Name "git" -CommandType Application -ErrorAction Stop)
    $git = $gitCandidates[0]
    $ignoredOutput = @(& $git.Source `
        -C $ProjectRoot `
        -c core.quotepath=false `
        ls-files --others --ignored --exclude-standard --directory 2>&1 |
        ForEach-Object { $_.ToString() })
    if ($LASTEXITCODE -ne 0) {
        throw "Portable verification could not enumerate local ignored source canaries."
    }
    return @($ignoredOutput | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

function Assert-StrictReleaseChild {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $resolvedTarget = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($resolvedTarget.Equals($resolvedReleaseRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
        -not $resolvedTarget.StartsWith($resolvedReleaseRoot + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to manage a path outside the release root: $resolvedTarget"
    }

    return $resolvedTarget
}

function Assert-PathsDoNotOverlap {
    param(
        [Parameter(Mandatory = $true)]
        [string]$FirstPath,
        [Parameter(Mandatory = $true)]
        [string]$SecondPath,
        [Parameter(Mandatory = $true)]
        [string]$Description
    )

    $first = [System.IO.Path]::GetFullPath($FirstPath).TrimEnd('\')
    $second = [System.IO.Path]::GetFullPath($SecondPath).TrimEnd('\')
    if ($first.Equals($second, [System.StringComparison]::OrdinalIgnoreCase) -or
        $first.StartsWith($second + "\", [System.StringComparison]::OrdinalIgnoreCase) -or
        $second.StartsWith($first + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Packaging paths must not overlap ($Description): '$first' and '$second'."
    }
}

function Assert-SafeRecursiveDeleteTarget {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $resolvedTarget = Assert-StrictReleaseChild -Path $Path
    [void](Assert-NoReparsePointInPath -Path $resolvedTarget)
    Assert-NoReparsePointInTree -Path $resolvedTarget
    [void](Assert-NoReparsePointInPath -Path (Split-Path -Parent $resolvedTarget))
    [void](Assert-NoReparsePointInPath -Path $resolvedTarget)
    return $resolvedTarget
}

function Test-ByteArraysEqual {
    param(
        [Parameter(Mandatory = $true)]
        [byte[]]$First,
        [Parameter(Mandatory = $true)]
        [byte[]]$Second
    )

    if ($First.Length -ne $Second.Length) {
        return $false
    }
    for ($index = 0; $index -lt $First.Length; $index++) {
        if ($First[$index] -ne $Second[$index]) {
            return $false
        }
    }
    return $true
}

function Get-StreamSha256 {
    param(
        [Parameter(Mandatory = $true)]
        [System.IO.Stream]$Stream
    )

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hashBytes = $sha256.ComputeHash($Stream)
        return [System.BitConverter]::ToString($hashBytes).Replace("-", "").ToLowerInvariant()
    }
    finally {
        $sha256.Dispose()
    }
}

function Read-ZipEntryBytes {
    param(
        [Parameter(Mandatory = $true)]
        [System.IO.Compression.ZipArchiveEntry]$Entry
    )

    $entryStream = $Entry.Open()
    $memory = New-Object System.IO.MemoryStream
    try {
        $entryStream.CopyTo($memory)
        return ,$memory.ToArray()
    }
    finally {
        $entryStream.Dispose()
        $memory.Dispose()
    }
}

function Write-NewUtf8FileAtomically {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [string]$Content
    )

    $resolvedDestination = Assert-StrictReleaseChild -Path $Path
    $destinationParent = Split-Path -Parent $resolvedDestination
    [void](Assert-NoReparsePointInPath -Path $destinationParent)
    if (Test-Path -LiteralPath $resolvedDestination) {
        throw "Refusing to overwrite an existing verification target; it could be a reparse point or hard link: $resolvedDestination"
    }

    $temporaryPath = Join-Path $destinationParent (
        ".$([System.IO.Path]::GetFileName($resolvedDestination)).$PID-$([System.Guid]::NewGuid().ToString('N')).tmp")
    [void](Assert-StrictReleaseChild -Path $temporaryPath)
    $stream = $null
    $writer = $null
    # Residual TOCTOU: PowerShell cannot pin every parent component with a no-follow handle.
    # CreateNew plus a non-overwriting atomic move prevents destination-link overwrite races.
    try {
        $stream = [System.IO.FileStream]::new(
            $temporaryPath,
            [System.IO.FileMode]::CreateNew,
            [System.IO.FileAccess]::Write,
            [System.IO.FileShare]::None)
        $writer = [System.IO.StreamWriter]::new(
            $stream,
            [System.Text.UTF8Encoding]::new($false))
        $writer.Write($Content)
        $writer.Flush()
        $stream.Flush($true)
        $writer.Dispose()
        $writer = $null
        $stream.Dispose()
        $stream = $null

        [void](Assert-NoReparsePointInPath -Path $destinationParent)
        if (Test-Path -LiteralPath $resolvedDestination) {
            throw "Verification target appeared before atomic installation: $resolvedDestination"
        }
        [System.IO.File]::Move($temporaryPath, $resolvedDestination)
    }
    finally {
        if ($null -ne $writer) {
            $writer.Dispose()
        }
        if ($null -ne $stream) {
            $stream.Dispose()
        }
        if (Test-Path -LiteralPath $temporaryPath) {
            [System.IO.File]::Delete($temporaryPath)
        }
    }
}

function Assert-OtelSecretAcl {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "OTLP secret file is missing: $Path"
    }
    $secretItem = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (($secretItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "OTLP secret file is a reparse point: $Path"
    }

    $secretAcl = Get-Acl -LiteralPath $Path
    $secretOwner = $secretAcl.GetOwner(
        [System.Security.Principal.SecurityIdentifier]).Value
    $currentUserSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    if ($secretOwner -ne $currentUserSid) {
        throw "OTLP secret file is not owned by the current Windows user."
    }
    if (-not $secretAcl.AreAccessRulesProtected) {
        throw "OTLP secret file inherits Windows access rules."
    }

    $allowedSecretSids = New-Object "System.Collections.Generic.HashSet[string]" (
        [System.StringComparer]::Ordinal)
    [void]$allowedSecretSids.Add($currentUserSid)
    [void]$allowedSecretSids.Add(
        ([System.Security.Principal.SecurityIdentifier]::new(
            [System.Security.Principal.WellKnownSidType]::LocalSystemSid,
            $null)).Value)
    [void]$allowedSecretSids.Add(
        ([System.Security.Principal.SecurityIdentifier]::new(
            [System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid,
            $null)).Value)
    $sensitiveSecretRights =
        [System.Security.AccessControl.FileSystemRights]::ReadData -bor
        [System.Security.AccessControl.FileSystemRights]::Read -bor
        [System.Security.AccessControl.FileSystemRights]::WriteData -bor
        [System.Security.AccessControl.FileSystemRights]::Write -bor
        [System.Security.AccessControl.FileSystemRights]::FullControl -bor
        [System.Security.AccessControl.FileSystemRights]::Modify
    $unapprovedSensitiveSecretAceCount = 0
    $secretRules = $secretAcl.GetAccessRules(
        $true,
        $true,
        [System.Security.Principal.SecurityIdentifier])
    foreach ($secretRule in $secretRules) {
        if ($secretRule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow -or
            $allowedSecretSids.Contains($secretRule.IdentityReference.Value)) {
            continue
        }
        if (($secretRule.FileSystemRights -band $sensitiveSecretRights) -ne 0) {
            $unapprovedSensitiveSecretAceCount++
        }
    }
    if ($unapprovedSensitiveSecretAceCount -ne 0) {
        throw "OTLP secret file grants sensitive access to an unapproved Windows principal."
    }

    return [pscustomobject]@{
        ownerSid = $secretOwner
        currentUserSid = $currentUserSid
        ownerIsCurrentUser = $secretOwner -eq $currentUserSid
        aclProtected = $secretAcl.AreAccessRulesProtected
        unapprovedSensitiveAceCount = $unapprovedSensitiveSecretAceCount
    }
}

$testMutex = $null
$testMutexAcquired = $false
try {
    $mutexMaterial = $resolvedReleaseRoot.ToUpperInvariant()
    $mutexHasher = [System.Security.Cryptography.SHA256]::Create()
    try {
        $mutexHashBytes = $mutexHasher.ComputeHash(
            [System.Text.Encoding]::UTF8.GetBytes($mutexMaterial))
    }
    finally {
        $mutexHasher.Dispose()
    }
    $mutexHash = [System.BitConverter]::ToString($mutexHashBytes).Replace("-", "")
    $mutexName = "Global\TokenScope-Packaging-$mutexHash"
    $testMutex = [System.Threading.Mutex]::new($false, $mutexName)
    try {
        $testMutexAcquired = $testMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $testMutexAcquired = $true
    }
    if (-not $testMutexAcquired) {
        throw "Another TokenScope packaging operation is already using this release root."
    }

[void](Assert-NoReparsePointInPath -Path $resolvedOutputsRoot)
[void](Assert-NoReparsePointInPath -Path $resolvedReleaseRoot)
$releaseDirectory = Assert-StrictReleaseChild -Path $releaseDirectory
$archivePath = Assert-StrictReleaseChild -Path $archivePath
$archiveHashPath = Assert-StrictReleaseChild -Path $archiveHashPath
$sourceManifestPath = Assert-StrictReleaseChild -Path $sourceManifestPath
$sbomPath = Assert-StrictReleaseChild -Path $sbomPath
$provenancePath = Assert-StrictReleaseChild -Path $provenancePath
$publishLogPath = Assert-StrictReleaseChild -Path $publishLogPath
$manifestPath = Assert-StrictReleaseChild -Path $manifestPath
$verificationPath = Assert-StrictReleaseChild -Path $verificationPath
$sourceSnapshotRoot = Assert-StrictReleaseChild -Path $sourceSnapshotRoot
$testWorkspaceRoot = Assert-StrictReleaseChild -Path $testWorkspaceRoot
$extractDirectory = Assert-StrictReleaseChild -Path $extractDirectory

Assert-PathsDoNotOverlap -FirstPath $releaseDirectory -SecondPath $extractDirectory -Description "release and test extraction roots"
Assert-PathsDoNotOverlap -FirstPath $releaseDirectory -SecondPath $sourceSnapshotRoot -Description "release and source snapshot roots"
Assert-PathsDoNotOverlap -FirstPath $sourceSnapshotRoot -SecondPath $extractDirectory -Description "source snapshot and test extraction roots"
foreach ($artifactPath in @(
        $archivePath,
        $archiveHashPath,
        $sourceManifestPath,
        $sbomPath,
        $provenancePath,
        $publishLogPath,
        $verificationPath)) {
    Assert-PathsDoNotOverlap -FirstPath $releaseDirectory -SecondPath $artifactPath -Description "release directory and root sidecar"
    Assert-PathsDoNotOverlap -FirstPath $extractDirectory -SecondPath $artifactPath -Description "test extraction root and sidecar"
    Assert-PathsDoNotOverlap -FirstPath $sourceSnapshotRoot -SecondPath $artifactPath -Description "source snapshot and root sidecar"
}

Assert-NoReparsePointInTree -Path $releaseDirectory

if (-not (Test-Path -LiteralPath $releaseDirectory -PathType Container)) {
    throw "Release directory is missing: $releaseDirectory"
}
if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf)) {
    throw "Release archive is missing: $archivePath"
}
if (-not (Test-Path -LiteralPath $archiveHashPath -PathType Leaf)) {
    throw "Archive SHA256 file is missing: $archiveHashPath"
}
if (-not (Test-Path -LiteralPath $sourceManifestPath -PathType Leaf)) {
    throw "Source SHA256 manifest is missing: $sourceManifestPath"
}
if (-not (Test-Path -LiteralPath $sbomPath -PathType Leaf)) {
    throw "Release SBOM is missing: $sbomPath"
}
if (-not (Test-Path -LiteralPath $provenancePath -PathType Leaf)) {
    throw "Release provenance manifest is missing: $provenancePath"
}
if (-not (Test-Path -LiteralPath $publishLogPath -PathType Leaf)) {
    throw "Publish log is missing: $publishLogPath"
}
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "SHA256 manifest is missing: $manifestPath"
}
if (-not (Test-Path -LiteralPath $sourceSnapshotRoot -PathType Container)) {
    throw "Build source snapshot is missing: $sourceSnapshotRoot"
}
if (-not (Test-Path -LiteralPath $fixtureSessionsRoot -PathType Container)) {
    throw "Fixture sessions directory is missing: $fixtureSessionsRoot"
}
if (-not (Test-Path -LiteralPath $hiddenSettingsFixture -PathType Leaf)) {
    throw "Hidden-mode settings fixture is missing: $hiddenSettingsFixture"
}
if (-not (Test-Path -LiteralPath $nativeSettingsFixture -PathType Leaf)) {
    throw "Native-view settings fixture is missing: $nativeSettingsFixture"
}
foreach ($requiredArtifactPath in @(
        $archivePath,
        $archiveHashPath,
        $sourceManifestPath,
        $sbomPath,
        $provenancePath,
        $publishLogPath,
        $manifestPath)) {
    [void](Assert-NoReparsePointInPath -Path $requiredArtifactPath)
}
Assert-NoReparsePointInTree -Path $sourceSnapshotRoot
[void](Assert-NoReparsePointInPath -Path $testWorkspaceRoot)
[void](Assert-NoReparsePointInPath -Path $extractDirectory)
if (Test-Path -LiteralPath $extractDirectory) {
    throw "Unique test extraction directory already exists: $extractDirectory"
}
[void](Assert-NoReparsePointInPath -Path (Split-Path -Parent $verificationPath))
if (Test-Path -LiteralPath $verificationPath) {
    throw "Refusing to overwrite an existing verification target; publish a fresh package or remove it explicitly after inspection: $verificationPath"
}

$strictUtf8Encoding = [System.Text.UTF8Encoding]::new($false, $true)
$archiveHashInfo = Get-Item -LiteralPath $archiveHashPath -Force -ErrorAction Stop
if ($archiveHashInfo.Length -le 0) {
    throw "Archive SHA256 sidecar is empty: $archiveHashPath"
}
$archiveHashFileHash = (
    Get-FileHash -LiteralPath $archiveHashPath -Algorithm SHA256
).Hash.ToLowerInvariant()
$archiveHashLines = @([System.IO.File]::ReadAllLines(
    $archiveHashPath,
    $strictUtf8Encoding))
if ($archiveHashLines.Count -ne 1) {
    throw "Archive SHA256 sidecar must contain exactly one line: $archiveHashPath"
}
$archiveHashLine = $archiveHashLines[0]
if ($archiveHashLine -notmatch '^(?<hash>[0-9a-f]{64})  (?<name>.+)$') {
    throw "Malformed archive SHA256 file: $archiveHashPath"
}
$expectedArchiveHash = $Matches.hash
$expectedArchiveName = "$ReleaseName.zip"
$recordedArchiveName = $Matches.name
if (-not $recordedArchiveName.Equals(
    $expectedArchiveName,
    [System.StringComparison]::Ordinal)) {
    throw "Archive SHA256 file names '$recordedArchiveName' instead of '$expectedArchiveName'."
}
$archiveInfo = Get-Item -LiteralPath $archivePath -Force -ErrorAction Stop
$actualArchiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($expectedArchiveHash -ne $actualArchiveHash) {
    throw "Archive SHA256 mismatch: $archivePath"
}

$sourceManifestInfo = Get-Item -LiteralPath $sourceManifestPath -Force -ErrorAction Stop
if ($sourceManifestInfo.Length -le 0) {
    throw "Source SHA256 manifest is empty: $sourceManifestPath"
}
$sourceManifestHash = (
    Get-FileHash -LiteralPath $sourceManifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
$sourceManifestLines = [System.IO.File]::ReadAllLines(
    $sourceManifestPath,
    $strictUtf8Encoding)
if ($sourceManifestLines.Count -eq 0) {
    throw "Source SHA256 manifest contains no entries: $sourceManifestPath"
}
$sourceManifestResults = New-Object System.Collections.Generic.List[object]
$sourceManifestPathSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$sourceManifestHashByPath = New-Object "System.Collections.Generic.Dictionary[string,string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$resolvedSourceSnapshot = [System.IO.Path]::GetFullPath(
    $sourceSnapshotRoot).TrimEnd('\')
foreach ($line in $sourceManifestLines) {
    if ($line -notmatch '^(?<hash>[0-9a-f]{64})  (?<path>.+)$') {
        throw "Malformed source SHA256 manifest line: $line"
    }

    $expectedSourceHash = $Matches.hash
    $sourceRelativePath = $Matches.path.Replace('/', '\')
    if ([System.IO.Path]::IsPathRooted($sourceRelativePath)) {
        throw "Source manifest path must be relative: $sourceRelativePath"
    }
    $sourceCandidate = [System.IO.Path]::GetFullPath(
        (Join-Path $sourceSnapshotRoot $sourceRelativePath))
    if (-not $sourceCandidate.StartsWith(
        $resolvedSourceSnapshot + "\",
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Source manifest path escapes the build snapshot: $sourceRelativePath"
    }
    $normalizedSourceRelativePath = $sourceCandidate.Substring(
        $resolvedSourceSnapshot.Length).TrimStart('\').Replace('\', '/')
    if (-not $sourceManifestPathSet.Add($normalizedSourceRelativePath)) {
        throw "Duplicate source SHA256 manifest path: $normalizedSourceRelativePath"
    }
    $sourceManifestHashByPath.Add(
        $normalizedSourceRelativePath,
        $expectedSourceHash)
    if (-not (Test-Path -LiteralPath $sourceCandidate -PathType Leaf)) {
        throw "Source manifest file is missing from the build snapshot: $sourceRelativePath"
    }

    $actualSourceHash = (
        Get-FileHash -LiteralPath $sourceCandidate -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    $sourcePassed = $actualSourceHash -eq $expectedSourceHash
    $sourceManifestResults.Add([pscustomobject]@{
        Path = $normalizedSourceRelativePath
        Passed = $sourcePassed
    })
    if (-not $sourcePassed) {
        throw "Source snapshot SHA256 mismatch: $sourceRelativePath"
    }
}

$sourceSnapshotPathSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$sourceSnapshotFiles = @(Get-ChildItem -LiteralPath $sourceSnapshotRoot -File -Recurse -ErrorAction Stop)
foreach ($sourceSnapshotFile in $sourceSnapshotFiles) {
    $sourceSnapshotRelativePath = $sourceSnapshotFile.FullName.Substring(
        $resolvedSourceSnapshot.Length).TrimStart('\').Replace('\', '/')
    if (-not $sourceSnapshotPathSet.Add($sourceSnapshotRelativePath)) {
        throw "Build source snapshot contains a case-insensitive duplicate path: $sourceSnapshotRelativePath"
    }
    if (-not $sourceManifestPathSet.Contains($sourceSnapshotRelativePath)) {
        throw "Build source snapshot file is not listed in the source manifest: $sourceSnapshotRelativePath"
    }
}
foreach ($listedSourcePath in $sourceManifestPathSet) {
    if (-not $sourceSnapshotPathSet.Contains($listedSourcePath)) {
        throw "Source manifest lists a file absent from the build snapshot: $listedSourcePath"
    }
}
if ($sourceSnapshotPathSet.Count -ne $sourceManifestPathSet.Count) {
    throw "Source manifest and build snapshot do not form the same closed-world file set."
}

$requiredPublishedEvidence = @(
    [pscustomobject]@{
        name = "LICENSE"
        source = Join-Path $sourceSnapshotRoot "LICENSE"
        published = $publishedLicensePath
    },
    [pscustomobject]@{
        name = "SOURCE-SHA256SUMS.txt"
        source = $sourceManifestPath
        published = $publishedSourceManifestPath
    },
    [pscustomobject]@{
        name = "$ReleaseName.sbom.cdx.json"
        source = $sbomPath
        published = $publishedSbomPath
    },
    [pscustomobject]@{
        name = "$ReleaseName.provenance.json"
        source = $provenancePath
        published = $publishedProvenancePath
    }
)
foreach ($evidence in $requiredPublishedEvidence) {
    if (-not (Test-Path -LiteralPath $evidence.source -PathType Leaf) -or
        -not (Test-Path -LiteralPath $evidence.published -PathType Leaf)) {
        throw "Published release evidence is missing: $($evidence.name)"
    }
    $sourceHash = (Get-FileHash -LiteralPath $evidence.source -Algorithm SHA256).Hash.ToLowerInvariant()
    $publishedHash = (Get-FileHash -LiteralPath $evidence.published -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sourceHash -ne $publishedHash) {
        throw "Published release evidence does not match its verified source: $($evidence.name)"
    }
}
$sbomSha256 = (Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash.ToLowerInvariant()
$provenanceSha256 = (Get-FileHash -LiteralPath $provenancePath -Algorithm SHA256).Hash.ToLowerInvariant()
$provenance = Get-Content -LiteralPath $provenancePath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($provenance.schemaVersion -ne "tokenscope.portable-provenance/v2" -or
    [string]::IsNullOrWhiteSpace([string]$provenance.productVersion) -or
    $provenance.sourceRevision -notmatch '\A[0-9a-f]{40}\z' -or
    $provenance.sourceTreeState -ne "clean" -or
    $provenance.sourceManifest.fileName -ne "SOURCE-SHA256SUMS.txt" -or
    $provenance.sourceManifest.sha256 -ne $sourceManifestHash -or
    $provenance.sbom.fileName -ne "$ReleaseName.sbom.cdx.json" -or
    $provenance.sbom.sha256 -ne $sbomSha256 -or
    $provenance.thirdPartyNotices.contract -ne "tokenscope.third_party_notices/v1" -or
    $provenance.thirdPartyNotices.fileName -ne "THIRD-PARTY-NOTICES.md" -or
    $provenance.thirdPartyNotices.sha256 -notmatch '\A[0-9a-f]{64}\z' -or
    -not $provenance.thirdPartyNotices.publishInventoryIncluded -or
    $provenance.thirdPartyNotices.selfContainedRuntimeIncluded -ne
        $provenance.selfContained -or
    $provenance.firstPartyBinaryManifest.contract -ne
        "tokenscope.first_party_binary_inventory/v1" -or
    $provenance.firstPartyBinaryManifest.fileName -ne
        "FIRST-PARTY-BINARIES.json" -or
    $provenance.firstPartyBinaryManifest.sha256 -notmatch
        '\A[0-9a-f]{64}\z' -or
    [int]$provenance.firstPartyBinaryManifest.entries -ne 5 -or
    $provenance.cli.project -ne "src/TokenScope.Cli/TokenScope.Cli.csproj" -or
    $provenance.cli.sourceFiles -lt 4 -or
    $provenance.cli.addedFiles -lt 4 -or
    $provenance.cli.identicalSharedFiles -lt 0) {
    throw "Portable provenance manifest does not bind the source manifest, SBOM, and source revision."
}

$sourceRevisionTreeEntries = @(Get-GitRevisionTreeEntries `
    -ProjectRoot $projectRoot `
    -Revision $provenance.sourceRevision)
$sourceRevisionTreeByPath = New-Object "System.Collections.Generic.Dictionary[string,string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
foreach ($sourceRevisionTreeEntry in $sourceRevisionTreeEntries) {
    $sourceRevisionTreeByPath.Add(
        $sourceRevisionTreeEntry.Path,
        $sourceRevisionTreeEntry.ObjectId)
}
if ($sourceRevisionTreeByPath.Count -ne $sourceManifestHashByPath.Count) {
    throw "Source manifest file count does not match the recorded Git revision tree."
}
foreach ($sourcePath in $sourceManifestHashByPath.Keys) {
    if (-not $sourceRevisionTreeByPath.ContainsKey($sourcePath)) {
        throw "Source manifest contains a file absent from the recorded Git revision: $sourcePath"
    }
    $snapshotSourcePath = [System.IO.Path]::GetFullPath((Join-Path `
        $sourceSnapshotRoot `
        $sourcePath.Replace('/', '\')))
    $snapshotObjectId = Get-GitObjectIdForFile `
        -ProjectRoot $projectRoot `
        -Path $snapshotSourcePath
    if ($snapshotObjectId -ne $sourceRevisionTreeByPath[$sourcePath]) {
        throw "Source snapshot content differs from the recorded Git revision: $sourcePath"
    }
}
foreach ($sourceRevisionPath in $sourceRevisionTreeByPath.Keys) {
    if (-not $sourceManifestHashByPath.ContainsKey($sourceRevisionPath)) {
        throw "Recorded Git revision contains a file absent from the source manifest: $sourceRevisionPath"
    }
}

$ignoredLocalSourcePaths = @(Get-LocalIgnoredSourcePaths -ProjectRoot $projectRoot)
foreach ($ignoredLocalSourcePath in $ignoredLocalSourcePaths) {
    $normalizedIgnoredPath = $ignoredLocalSourcePath.Replace('\', '/')
    $isIgnoredDirectory = $normalizedIgnoredPath.EndsWith('/')
    $ignoredPathIncluded = if ($isIgnoredDirectory) {
        @($sourceManifestHashByPath.Keys | Where-Object {
            $_.StartsWith(
                $normalizedIgnoredPath,
                [System.StringComparison]::OrdinalIgnoreCase)
        }).Count -gt 0
    }
    else {
        $sourceManifestHashByPath.ContainsKey($normalizedIgnoredPath)
    }
    if ($ignoredPathIncluded) {
        throw "A local ignored source canary entered the source snapshot: $normalizedIgnoredPath"
    }
}

$sourceSbomTestPath = Join-Path $sourceSnapshotRoot "tools\ci\Test-NuGetLockSbom.ps1"
if (-not (Test-Path -LiteralPath $sourceSbomTestPath -PathType Leaf)) {
    throw "Source snapshot is missing the SBOM contract test."
}
& $sourceSbomTestPath -ArtifactPath $sbomPath | Out-Null

$productShapeSourcePath = Join-Path `
    $sourceSnapshotRoot `
    "src\TokenScope.App\App.xaml.cs"
if (-not (Test-Path -LiteralPath $productShapeSourcePath -PathType Leaf)) {
    throw "Snapshotted App.xaml.cs is missing; product surface cannot be verified."
}
$productShapeSource = [System.IO.File]::ReadAllText(
    $productShapeSourcePath,
    $strictUtf8Encoding)
$showMainWindowPattern =
    '(?s)public\s+void\s+ShowMainWindow\s*\(\s*\)\s*\{.*?' +
    'if\s*\(\s*!_smokeTest\s*\|\|\s*_startView\s+is\s+not\s+null\s*\)\s*\{' +
    '\s*OpenInBrowser\s*\(\s*\)\s*;\s*return\s*;'
$browserLaunchPattern =
    '(?s)private\s+async\s+Task\s+OpenInBrowserSafelyAsync\s*\(\s*\).*?' +
    'var\s+dashboardUri\s*=\s*_dashboardHost\.GetDashboardUri\s*\(\s*"full"\s*\)\s*;.*?' +
    'var\s+browserUri\s*=\s*new\s+UriBuilder\s*\(\s*dashboardUri\s*\).*?' +
    '"&instance=".*?_browserInstanceId.*?' +
    'Process\.Start\s*\(\s*new\s+ProcessStartInfo\s*\(' +
    'browserUri\.AbsoluteUri\s*\)' +
    '\s*\{\s*UseShellExecute\s*=\s*true'
if ($productShapeSource -notmatch $showMainWindowPattern -or
    $productShapeSource -notmatch $browserLaunchPattern) {
    throw (
        "The snapshotted production dashboard entry is not the required " +
        "system-browser surface.")
}
$productShapeRelativePath = $productShapeSourcePath.Substring(
    $resolvedSourceSnapshot.Length).TrimStart('\').Replace('\', '/')
$productShapeSourceHash = (
    Get-FileHash -LiteralPath $productShapeSourcePath -Algorithm SHA256
).Hash.ToLowerInvariant()

$publishLogInfo = Get-Item -LiteralPath $publishLogPath -Force -ErrorAction Stop
if ($publishLogInfo.Length -le 0) {
    throw "Publish log is empty: $publishLogPath"
}
$publishLogText = [System.IO.File]::ReadAllText(
    $publishLogPath,
    $strictUtf8Encoding)
if ([string]::IsNullOrWhiteSpace($publishLogText)) {
    throw "Publish log contains no readable evidence: $publishLogPath"
}
$publishLogLines = @([System.IO.File]::ReadAllLines(
    $publishLogPath,
    $strictUtf8Encoding))
$publishFieldOrder = @(
    "schema",
    "started_at",
    "source_project",
    "cli_source_project",
    "output",
    "cli_output",
    "configuration",
    "runtime_identifier",
    "cli_target_framework",
    "self_contained",
    "restore_locked",
    "command",
    "cli_command",
    "exit_code",
    "cli_exit_code",
    "finished_at"
)
if ($publishLogLines.Count -lt ($publishFieldOrder.Count + 2)) {
    throw "Publish log is missing its structured header or output delimiters."
}
$publishFields = [ordered]@{}
for ($fieldIndex = 0; $fieldIndex -lt $publishFieldOrder.Count; $fieldIndex++) {
    $fieldName = $publishFieldOrder[$fieldIndex]
    $fieldPrefix = "$fieldName="
    if (-not $publishLogLines[$fieldIndex].StartsWith(
        $fieldPrefix,
        [System.StringComparison]::Ordinal)) {
        throw "Publish log field is missing or out of order: $fieldName"
    }
    $matchingFieldLines = @($publishLogLines | Where-Object {
        $_.StartsWith($fieldPrefix, [System.StringComparison]::Ordinal)
    })
    if ($matchingFieldLines.Count -ne 1) {
        throw "Publish log field must occur exactly once: $fieldName"
    }
    $publishFields[$fieldName] = $publishLogLines[$fieldIndex].Substring(
        $fieldPrefix.Length)
}

$outputBeginIndex = $publishFieldOrder.Count
$outputEndIndex = $publishLogLines.Count - 1
if (-not $publishLogLines[$outputBeginIndex].Equals(
        "output_begin",
        [System.StringComparison]::Ordinal) -or
    -not $publishLogLines[$outputEndIndex].Equals(
        "output_end",
        [System.StringComparison]::Ordinal) -or
    @($publishLogLines | Where-Object {
        $_.Equals("output_begin", [System.StringComparison]::Ordinal)
    }).Count -ne 1 -or
    @($publishLogLines | Where-Object {
        $_.Equals("output_end", [System.StringComparison]::Ordinal)
    }).Count -ne 1) {
    throw "Publish log output delimiters are missing, duplicated, or out of order."
}
$publishOutputLines = if ($outputEndIndex -gt ($outputBeginIndex + 1)) {
    @($publishLogLines[($outputBeginIndex + 1)..($outputEndIndex - 1)])
}
else {
    @()
}

if (-not $publishFields["schema"].Equals(
        "TokenScope.PortablePublishLog.v2",
        [System.StringComparison]::Ordinal)) {
    throw "Publish log schema is unsupported."
}
$expectedSnapshotProjectPath = [System.IO.Path]::GetFullPath(
    (Join-Path $sourceSnapshotRoot "src\TokenScope.App\TokenScope.App.csproj"))
$expectedSnapshotCliProjectPath = [System.IO.Path]::GetFullPath(
    (Join-Path $sourceSnapshotRoot "src\TokenScope.Cli\TokenScope.Cli.csproj"))
if (-not $publishFields["source_project"].Equals(
        $expectedSnapshotProjectPath,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish log source_project does not match the snapshotted application project."
}
if (-not $publishFields["cli_source_project"].Equals(
        $expectedSnapshotCliProjectPath,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish log cli_source_project does not match the snapshotted CLI project."
}
if (-not $publishFields["output"].Equals(
        $releaseDirectory,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish log output does not match this release directory."
}
$expectedCliPublishDirectory = Join-Path $ReleaseRoot ".build\cli-publish"
if (-not $publishFields["cli_output"].Equals(
        $expectedCliPublishDirectory,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish log cli_output does not match the isolated CLI staging directory."
}
if (-not $publishFields["configuration"].Equals(
        "Release",
        [System.StringComparison]::Ordinal) -or
    -not $publishFields["runtime_identifier"].Equals(
        "win-x64",
        [System.StringComparison]::Ordinal) -or
    -not $publishFields["cli_target_framework"].Equals(
        "net8.0-windows10.0.19041.0",
        [System.StringComparison]::Ordinal) -or
    -not $publishFields["restore_locked"].Equals(
        "true",
        [System.StringComparison]::Ordinal) -or
    $publishFields["self_contained"] -notin @("true", "false") -or
    (($publishFields["self_contained"] -eq "true") -ne
        [bool]$provenance.selfContained) -or
    -not $publishFields["exit_code"].Equals(
        "0",
        [System.StringComparison]::Ordinal) -or
    -not $publishFields["cli_exit_code"].Equals(
        "0",
        [System.StringComparison]::Ordinal)) {
    throw "Publish log structured build settings do not match the portable release contract."
}
$publishedReadmePath = Join-Path $releaseDirectory "README.txt"
if (-not (Test-Path -LiteralPath $publishedReadmePath -PathType Leaf)) {
    throw "Published README is missing."
}
$publishedReadme = Get-Content -Raw -Encoding UTF8 -LiteralPath $publishedReadmePath
if ($publishedReadme.Contains("{{PACKAGE_RUNTIME_REQUIREMENT}}")) {
    throw "Published README retained its runtime-mode placeholder."
}
$expectedRuntimeDescription = if ($publishFields["self_contained"] -eq "true") {
    "self-contained (.NET 8 x64 runtime included"
}
else {
    "framework-dependent (Microsoft .NET 8 Desktop Runtime x64 required"
}
if (-not $publishedReadme.Contains($expectedRuntimeDescription)) {
    throw "Published README does not match the actual self-contained build mode."
}
try {
    $loggedPublishStartedAt = [DateTimeOffset]::ParseExact(
        $publishFields["started_at"],
        "O",
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::None)
    $loggedPublishFinishedAt = [DateTimeOffset]::ParseExact(
        $publishFields["finished_at"],
        "O",
        [System.Globalization.CultureInfo]::InvariantCulture,
        [System.Globalization.DateTimeStyles]::None)
}
catch {
    throw "Publish log started_at or finished_at is not a strict round-trip timestamp."
}
if ($loggedPublishFinishedAt -lt $loggedPublishStartedAt) {
    throw "Publish log finished_at precedes started_at."
}
$expectedPublishArguments = @(
    "publish",
    $expectedSnapshotProjectPath,
    "--configuration", "Release",
    "--runtime", "win-x64",
    "--self-contained", $publishFields["self_contained"],
    "--output", $releaseDirectory,
    "--artifacts-path", (Join-Path $ReleaseRoot ".build\dotnet-artifacts"),
    "--nologo",
    "-p:RestoreLockedMode=true",
    "-p:RestorePackagesWithLockFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-p:PublishReadyToRun=false"
)
$expectedPublishCommand = "dotnet " + ($expectedPublishArguments -join " ")
if (-not $publishFields["command"].Equals(
        $expectedPublishCommand,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish log command does not exactly match the locked portable publish contract."
}
$expectedCliPublishArguments = @(
    "publish",
    $expectedSnapshotCliProjectPath,
    "--configuration", "Release",
    "--framework", $publishFields["cli_target_framework"],
    "--runtime", "win-x64",
    "--self-contained", $publishFields["self_contained"],
    "--output", $expectedCliPublishDirectory,
    "--artifacts-path", (Join-Path $ReleaseRoot ".build\dotnet-artifacts"),
    "--nologo",
    "-p:RestoreLockedMode=true",
    "-p:RestorePackagesWithLockFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-p:PublishReadyToRun=false"
)
$expectedCliPublishCommand = "dotnet " + ($expectedCliPublishArguments -join " ")
if (-not $publishFields["cli_command"].Equals(
        $expectedCliPublishCommand,
        [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish log CLI command does not match the locked portable publish contract."
}

$publishSuccessLines = @($publishOutputLines | Where-Object {
    $_ -match '^\s*TokenScope\.App\s+->\s+\S' -and
    $_.IndexOf(
        $releaseDirectory,
        [System.StringComparison]::OrdinalIgnoreCase) -ge 0
})
if ($publishSuccessLines.Count -eq 0) {
    throw "Publish log lacks TokenScope.App success output for this release directory."
}
$cliPublishSuccessLines = @($publishOutputLines | Where-Object {
    $_ -match '^\s*TokenScope\.Cli\s+->\s+\S' -and
    $_.IndexOf(
        $expectedCliPublishDirectory,
        [System.StringComparison]::OrdinalIgnoreCase) -ge 0
})
if ($cliPublishSuccessLines.Count -eq 0) {
    throw "Publish log lacks TokenScope.Cli success output for the CLI staging directory."
}
$publishOutputText = [string]::Join("`n", $publishOutputLines)
if ($publishOutputText -match '(?im)^\s*(?:Build|Publish)\s+FAILED\.?\s*$' -or
    $publishOutputText -match '(?im):\s*error\s+[A-Z]+\d+\s*:' -or
    $publishOutputText -match '(?im)^\s*(?:\u751F\u6210|\u53D1\u5E03).*\u5931\u8D25\s*$') {
    throw "Publish log contains a failure marker despite exit_code=0."
}
$publishLogHash = (
    Get-FileHash -LiteralPath $publishLogPath -Algorithm SHA256
).Hash.ToLowerInvariant()

$manifestResults = New-Object System.Collections.Generic.List[object]
$manifestPathSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$manifestHashByPath = New-Object "System.Collections.Generic.Dictionary[string,string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$resolvedDirectory = [System.IO.Path]::GetFullPath($releaseDirectory).TrimEnd('\')
$manifestInfo = Get-Item -LiteralPath $manifestPath -Force -ErrorAction Stop
$releaseManifestHash = (
    Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
$manifestBytes = [System.IO.File]::ReadAllBytes($manifestPath)
$manifestLines = @([System.IO.File]::ReadAllLines(
    $manifestPath,
    $strictUtf8Encoding))
if ($manifestLines.Count -eq 0) {
    throw "Release SHA256 manifest contains no entries."
}
foreach ($line in $manifestLines) {
    if ($line -notmatch '^(?<hash>[0-9a-f]{64})  (?<path>.+)$') {
        throw "Malformed SHA256 manifest line: $line"
    }

    $expectedFileHash = $Matches.hash
    $relativePath = $Matches.path.Replace('/', '\')
    if ([System.IO.Path]::IsPathRooted($relativePath)) {
        throw "Manifest path must be relative: $relativePath"
    }
    $candidate = [System.IO.Path]::GetFullPath((Join-Path $releaseDirectory $relativePath))
    if (-not $candidate.StartsWith($resolvedDirectory + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Manifest path escapes the release directory: $relativePath"
    }
    if ($candidate.Equals(
        [System.IO.Path]::GetFullPath($manifestPath),
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "The SHA256 manifest must not list itself."
    }
    $normalizedRelativePath = $candidate.Substring($resolvedDirectory.Length).TrimStart('\').Replace('\', '/')
    if (-not $manifestPathSet.Add($normalizedRelativePath)) {
        throw "Duplicate SHA256 manifest path: $normalizedRelativePath"
    }
    $manifestHashByPath.Add($normalizedRelativePath, $expectedFileHash)
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "Manifest file is missing: $relativePath"
    }

    $actualHash = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash.ToLowerInvariant()
    $passed = $actualHash -eq $expectedFileHash
    $manifestResults.Add([pscustomobject]@{
        Path = $normalizedRelativePath
        Passed = $passed
    })
    if (-not $passed) {
        throw "SHA256 mismatch: $relativePath"
    }
}

$publishedPathSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$publishedFiles = @(Get-ChildItem -LiteralPath $releaseDirectory -File -Recurse -ErrorAction Stop |
    Where-Object {
        -not $_.FullName.Equals(
            [System.IO.Path]::GetFullPath($manifestPath),
            [System.StringComparison]::OrdinalIgnoreCase)
    })
foreach ($publishedFile in $publishedFiles) {
    $publishedRelativePath = $publishedFile.FullName.Substring($resolvedDirectory.Length).TrimStart('\').Replace('\', '/')
    if (-not $publishedPathSet.Add($publishedRelativePath)) {
        throw "Published directory contains a case-insensitive duplicate path: $publishedRelativePath"
    }
    if (-not $manifestPathSet.Contains($publishedRelativePath)) {
        throw "Published file is not listed in the SHA256 manifest: $publishedRelativePath"
    }
}
foreach ($listedPath in $manifestPathSet) {
    if (-not $publishedPathSet.Contains($listedPath)) {
        throw "SHA256 manifest lists a file absent from the published directory: $listedPath"
    }
}
if ($publishedPathSet.Count -ne $manifestPathSet.Count) {
    throw "SHA256 manifest and published directory do not form the same closed-world file set."
}

$requiredCliFiles = [ordered]@{
    executable = "TokenScope.Cli.exe"
    managedAssembly = "TokenScope.Cli.dll"
    dependencyManifest = "TokenScope.Cli.deps.json"
    runtimeConfig = "TokenScope.Cli.runtimeconfig.json"
}
foreach ($cliFileRole in $requiredCliFiles.Keys) {
    $cliFileName = $requiredCliFiles[$cliFileRole]
    $cliFileEvidence = $provenance.cli.files.$cliFileRole
    if ($null -eq $cliFileEvidence -or
        $cliFileEvidence.fileName -ne $cliFileName -or
        $cliFileEvidence.sha256 -notmatch '\A[0-9a-f]{64}\z' -or
        -not $manifestHashByPath.ContainsKey($cliFileName) -or
        $manifestHashByPath[$cliFileName] -ne $cliFileEvidence.sha256) {
        throw "CLI provenance or release manifest is invalid for: $cliFileName"
    }
}
$firstPartyBinaryManifestName = "FIRST-PARTY-BINARIES.json"
$firstPartyBinaryManifestPath = Join-Path `
    $releaseDirectory `
    $firstPartyBinaryManifestName
if (-not (Test-Path -LiteralPath $firstPartyBinaryManifestPath -PathType Leaf)) {
    throw "Portable payload is missing its controlled first-party binary inventory."
}
$firstPartyBinaryManifestSha256 = (Get-FileHash `
    -LiteralPath $firstPartyBinaryManifestPath `
    -Algorithm SHA256).Hash.ToLowerInvariant()
if (-not $manifestHashByPath.ContainsKey($firstPartyBinaryManifestName) -or
    $manifestHashByPath[$firstPartyBinaryManifestName] -ne
        $firstPartyBinaryManifestSha256 -or
    $provenance.firstPartyBinaryManifest.sha256 -ne
        $firstPartyBinaryManifestSha256) {
    throw "First-party binary inventory is not bound by provenance and the release manifest."
}
$firstPartyBinaryManifest = Get-Content `
    -LiteralPath $firstPartyBinaryManifestPath `
    -Raw `
    -Encoding UTF8 | ConvertFrom-Json
$expectedFirstPartyProjects = [ordered]@{
    "TokenScope.exe" = "TokenScope.App"
    "TokenScope.dll" = "TokenScope.App"
    "TokenScope.Core.dll" = "TokenScope.Core"
    "TokenScope.Cli.exe" = "TokenScope.Cli"
    "TokenScope.Cli.dll" = "TokenScope.Cli"
}
$firstPartyEntries = @($firstPartyBinaryManifest.entries)
if ($firstPartyBinaryManifest.contract -ne
        "tokenscope.first_party_binary_inventory/v1" -or
    $firstPartyBinaryManifest.sourceRevision -ne $provenance.sourceRevision -or
    $firstPartyEntries.Count -ne $expectedFirstPartyProjects.Count) {
    throw "First-party binary inventory contract, revision, or entry count is invalid."
}
$observedFirstPartyPaths = New-Object `
    "System.Collections.Generic.HashSet[string]" `
    ([System.StringComparer]::OrdinalIgnoreCase)
foreach ($firstPartyEntry in $firstPartyEntries) {
    $firstPartyRelativePath = [string]$firstPartyEntry.relativePath
    if (-not $expectedFirstPartyProjects.Contains($firstPartyRelativePath) -or
        -not $observedFirstPartyPaths.Add($firstPartyRelativePath) -or
        [string]$firstPartyEntry.project -ne
            $expectedFirstPartyProjects[$firstPartyRelativePath] -or
        [string]$firstPartyEntry.sha256 -notmatch '\A[0-9a-f]{64}\z') {
        throw "First-party binary inventory contains an unknown or invalid entry."
    }
    $firstPartyBinaryPath = Join-Path $releaseDirectory $firstPartyRelativePath
    if (-not (Test-Path -LiteralPath $firstPartyBinaryPath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $firstPartyBinaryPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne
            [string]$firstPartyEntry.sha256) {
        throw "First-party binary inventory hash does not match: $firstPartyRelativePath"
    }
}
foreach ($expectedFirstPartyPath in $expectedFirstPartyProjects.Keys) {
    if (-not $observedFirstPartyPaths.Contains($expectedFirstPartyPath)) {
        throw "First-party binary inventory is missing: $expectedFirstPartyPath"
    }
}
$publishedFirstPartyBinaries = @(Get-ChildItem `
    -LiteralPath $releaseDirectory `
    -File `
    -Recurse `
    -ErrorAction Stop |
    Where-Object {
        $_.Name.StartsWith(
            "TokenScope",
            [System.StringComparison]::OrdinalIgnoreCase) -and
        $_.Extension -in @(".exe", ".dll")
    })
if ($publishedFirstPartyBinaries.Count -ne $expectedFirstPartyProjects.Count) {
    throw "Portable payload contains an unknown TokenScope first-party binary."
}
foreach ($publishedFirstPartyBinary in $publishedFirstPartyBinaries) {
    $publishedFirstPartyRelativePath = $publishedFirstPartyBinary.FullName.Substring(
        $resolvedDirectory.Length).TrimStart('\').Replace('\', '/')
    if (-not $observedFirstPartyPaths.Contains($publishedFirstPartyRelativePath)) {
        throw "Portable payload contains an unlisted TokenScope first-party binary: $publishedFirstPartyRelativePath"
    }
}
if (-not $manifestHashByPath.ContainsKey("THIRD-PARTY-NOTICES.md") -or
    $manifestHashByPath["THIRD-PARTY-NOTICES.md"] -ne
        $provenance.thirdPartyNotices.sha256) {
    throw "Generated third-party notices are not bound by provenance and the release manifest."
}

$archive = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $archiveEntryCount = $archive.Entries.Count
    $archiveFilePathSet = New-Object "System.Collections.Generic.HashSet[string]" (
        [System.StringComparer]::OrdinalIgnoreCase)
    $archivePrefix = "$ReleaseName/"
    foreach ($entry in $archive.Entries) {
        $entryPath = $entry.FullName.Replace('\', '/')
        if ([string]::IsNullOrWhiteSpace($entryPath) -or
            $entryPath.StartsWith("/", [System.StringComparison]::Ordinal) -or
            $entryPath -match '\A[A-Za-z]:' -or
            @($entryPath.Split('/') | Where-Object { $_ -in @(".", "..") }).Count -gt 0) {
            throw "Archive contains an unsafe entry path: $entryPath"
        }
        if (-not $entryPath.StartsWith($archivePrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Archive entry is outside the expected release directory: $entryPath"
        }
        if ($entryPath.EndsWith("/", [System.StringComparison]::Ordinal)) {
            continue
        }

        $archiveRelativePath = $entryPath.Substring($archivePrefix.Length)
        if ([string]::IsNullOrWhiteSpace($archiveRelativePath) -or
            -not $archiveFilePathSet.Add($archiveRelativePath)) {
            throw "Archive contains an empty or duplicate file path: $entryPath"
        }

        if ($archiveRelativePath.Equals(
            "SHA256SUMS.txt",
            [System.StringComparison]::OrdinalIgnoreCase)) {
            if ($entry.Length -ne $manifestBytes.LongLength) {
                throw "Archive SHA256SUMS.txt length does not match the published manifest."
            }
            $archiveManifestBytes = Read-ZipEntryBytes -Entry $entry
            if (-not (Test-ByteArraysEqual -First $archiveManifestBytes -Second $manifestBytes)) {
                throw "Archive SHA256SUMS.txt does not exactly match the published manifest."
            }
            continue
        }

        if (-not $manifestHashByPath.ContainsKey($archiveRelativePath)) {
            throw "Archive contains a file without a published manifest hash: $archiveRelativePath"
        }
        $entryStream = $entry.Open()
        try {
            $archiveEntryHash = Get-StreamSha256 -Stream $entryStream
        }
        finally {
            $entryStream.Dispose()
        }
        if ($archiveEntryHash -ne $manifestHashByPath[$archiveRelativePath]) {
            throw "Archive entry SHA256 does not match the published manifest: $archiveRelativePath"
        }
    }

    $expectedArchiveFilePathSet = New-Object "System.Collections.Generic.HashSet[string]" (
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($manifestFilePath in $manifestPathSet) {
        [void]$expectedArchiveFilePathSet.Add($manifestFilePath)
    }
    if (-not $expectedArchiveFilePathSet.Add("SHA256SUMS.txt")) {
        throw "Archive file-set construction unexpectedly contained SHA256SUMS.txt."
    }
    foreach ($archiveFilePath in $archiveFilePathSet) {
        if (-not $expectedArchiveFilePathSet.Contains($archiveFilePath)) {
            throw "Archive contains a file outside the published closed-world set: $archiveFilePath"
        }
    }
    foreach ($expectedArchiveFilePath in $expectedArchiveFilePathSet) {
        if (-not $archiveFilePathSet.Contains($expectedArchiveFilePath)) {
            throw "Archive is missing a published file: $expectedArchiveFilePath"
        }
    }
    if ($archiveFilePathSet.Count -ne $expectedArchiveFilePathSet.Count) {
        throw "Archive and published directory do not form the same closed-world file set."
    }

    $archiveHasExecutable = $archiveFilePathSet.Contains("TokenScope.exe")
    if (-not $archiveHasExecutable) {
        throw "Archive does not contain TokenScope.exe"
    }
    $archiveHasCli = @($requiredCliFiles.Values | Where-Object {
        -not $archiveFilePathSet.Contains($_)
    }).Count -eq 0
    if (-not $archiveHasCli) {
        throw "Archive does not contain the required TokenScope.Cli payload."
    }
}
finally {
    $archive.Dispose()
}

[void](Assert-NoReparsePointInPath -Path $testWorkspaceRoot)
[void](Assert-NoReparsePointInPath -Path $extractDirectory)
if (Test-Path -LiteralPath $extractDirectory) {
    throw "Test extraction target appeared before expansion: $extractDirectory"
}
Expand-Archive -LiteralPath $archivePath -DestinationPath $extractDirectory
Assert-NoReparsePointInTree -Path $extractDirectory
$expectedExtractedReleaseDirectory = Join-Path $extractDirectory $ReleaseName
$expectedExecutablePath = Join-Path $expectedExtractedReleaseDirectory "TokenScope.exe"
if (-not (Test-Path -LiteralPath $expectedExecutablePath -PathType Leaf)) {
    throw "Extracted archive does not contain TokenScope.exe"
}
$executable = Get-Item -LiteralPath $expectedExecutablePath -Force -ErrorAction Stop
$expectedCliExecutablePath = Join-Path `
    $expectedExtractedReleaseDirectory `
    "TokenScope.Cli.exe"
foreach ($requiredCliFileName in $requiredCliFiles.Values) {
    $requiredCliPath = Join-Path `
        $expectedExtractedReleaseDirectory `
        $requiredCliFileName
    if (-not (Test-Path -LiteralPath $requiredCliPath -PathType Leaf)) {
        throw "Extracted archive is missing required CLI file: $requiredCliFileName"
    }
}
$cliExecutable = Get-Item `
    -LiteralPath $expectedCliExecutablePath `
    -Force `
    -ErrorAction Stop
$versionPropsPath = Join-Path $sourceSnapshotRoot "Directory.Build.props"
if (-not (Test-Path -LiteralPath $versionPropsPath -PathType Leaf)) {
    throw "Source snapshot does not contain Directory.Build.props."
}
[xml]$versionProps = Get-Content -LiteralPath $versionPropsPath -Raw -Encoding UTF8
$versionPropertyGroup = @($versionProps.Project.PropertyGroup |
    Where-Object {
        -not [string]::IsNullOrWhiteSpace($_.Version)
    }) | Select-Object -First 1
if ($null -eq $versionPropertyGroup) {
    throw "Source snapshot does not declare release version metadata."
}
# Directory.Build.props states the version once and derives the file version the same way.
$expectedProductVersion = [string]$versionPropertyGroup.Version
$expectedFileVersion = $expectedProductVersion.Replace("-beta.", ".")
if (-not $provenance.productVersion.Equals(
        $expectedProductVersion,
        [System.StringComparison]::Ordinal)) {
    throw "Portable provenance productVersion does not match Directory.Build.props."
}
$observedProductVersion = $executable.VersionInfo.ProductVersion
$observedFileVersion = $executable.VersionInfo.FileVersion
if (-not $observedProductVersion.Equals(
        $expectedProductVersion,
        [System.StringComparison]::Ordinal) -or
    -not $observedFileVersion.Equals(
        $expectedFileVersion,
        [System.StringComparison]::Ordinal)) {
    throw "Packaged executable version metadata does not match Directory.Build.props."
}
$observedCliProductVersion = $cliExecutable.VersionInfo.ProductVersion
$observedCliFileVersion = $cliExecutable.VersionInfo.FileVersion
if (-not $observedCliProductVersion.Equals(
        $expectedProductVersion,
        [System.StringComparison]::Ordinal) -or
    -not $observedCliFileVersion.Equals(
        $expectedFileVersion,
        [System.StringComparison]::Ordinal)) {
    throw "Packaged CLI version metadata does not match Directory.Build.props."
}

$sourceThirdPartyNoticesGeneratorPath = Join-Path `
    $sourceSnapshotRoot `
    "tools\ci\New-ThirdPartyNotices.ps1"
if (-not (Test-Path `
        -LiteralPath $sourceThirdPartyNoticesGeneratorPath `
        -PathType Leaf)) {
    throw "Source snapshot is missing the third-party notice generator."
}
$extractedThirdPartyNoticesPath = Join-Path `
    $expectedExtractedReleaseDirectory `
    "THIRD-PARTY-NOTICES.md"
$extractedFirstPartyBinaryManifestPath = Join-Path `
    $expectedExtractedReleaseDirectory `
    $firstPartyBinaryManifestName
$regeneratedThirdPartyNoticesPath = Join-Path `
    $extractDirectory `
    "regenerated-THIRD-PARTY-NOTICES.md"
if ([bool]$provenance.selfContained) {
    & $sourceThirdPartyNoticesGeneratorPath `
        -OutputPath $regeneratedThirdPartyNoticesPath `
        -PublishRoot $expectedExtractedReleaseDirectory `
        -RepositoryRoot $sourceSnapshotRoot `
        -FirstPartyManifestPath $extractedFirstPartyBinaryManifestPath `
        -SourceManifestPath $sourceManifestPath `
        -SelfContained | Out-Null
}
else {
    & $sourceThirdPartyNoticesGeneratorPath `
        -OutputPath $regeneratedThirdPartyNoticesPath `
        -PublishRoot $expectedExtractedReleaseDirectory `
        -RepositoryRoot $sourceSnapshotRoot `
        -FirstPartyManifestPath $extractedFirstPartyBinaryManifestPath `
        -SourceManifestPath $sourceManifestPath | Out-Null
}
if (-not (Test-Path -LiteralPath $regeneratedThirdPartyNoticesPath -PathType Leaf) -or
    -not (Test-ByteArraysEqual `
        -First ([System.IO.File]::ReadAllBytes($extractedThirdPartyNoticesPath)) `
        -Second ([System.IO.File]::ReadAllBytes($regeneratedThirdPartyNoticesPath)))) {
    throw "Regenerated third-party notices differ from the packaged payload."
}
$regeneratedThirdPartyNoticesSha256 = (Get-FileHash `
    -LiteralPath $regeneratedThirdPartyNoticesPath `
    -Algorithm SHA256).Hash.ToLowerInvariant()
if ($regeneratedThirdPartyNoticesSha256 -ne
    $provenance.thirdPartyNotices.sha256) {
    throw "Regenerated third-party notice hash differs from provenance."
}

$appAssemblyPath = Join-Path $executable.DirectoryName "TokenScope.dll"
if (-not (Test-Path -LiteralPath $appAssemblyPath -PathType Leaf)) {
    throw "Extracted archive does not contain TokenScope.dll"
}
$coreAssemblyPath = Join-Path $executable.DirectoryName "TokenScope.Core.dll"
if (-not (Test-Path -LiteralPath $coreAssemblyPath -PathType Leaf)) {
    throw "Extracted archive does not contain TokenScope.Core.dll"
}
$assemblyByteSets = @(
    [System.IO.File]::ReadAllBytes($appAssemblyPath),
    [System.IO.File]::ReadAllBytes($coreAssemblyPath)
)
function Test-ByteSequence {
    param(
        [Parameter(Mandatory = $true)]
        [byte[]]$Haystack,
        [Parameter(Mandatory = $true)]
        [byte[]]$Needle
    )

    for ($start = 0; $start -le $Haystack.Length - $Needle.Length; $start++) {
        $matches = $true
        for ($offset = 0; $offset -lt $Needle.Length; $offset++) {
            if ($Haystack[$start + $offset] -ne $Needle[$offset]) {
                $matches = $false
                break
            }
        }
        if ($matches) {
            return $true
        }
    }
    return $false
}

foreach ($requiredArgument in @(
    "--smoke-test",
    "--start-view",
    "--data-dir",
    "--sessions-root",
    "--isolated-instance")) {
    $utf8Needle = [System.Text.Encoding]::UTF8.GetBytes($requiredArgument)
    $unicodeNeedle = [System.Text.Encoding]::Unicode.GetBytes($requiredArgument)
    $argumentFound = $false
    foreach ($assemblyBytes in $assemblyByteSets) {
        if ((Test-ByteSequence -Haystack $assemblyBytes -Needle $utf8Needle) -or
            (Test-ByteSequence -Haystack $assemblyBytes -Needle $unicodeNeedle)) {
            $argumentFound = $true
            break
        }
    }
    if (-not $argumentFound) {
        throw "Packaged application does not advertise required isolated smoke argument: $requiredArgument"
    }
}

function Get-DirectoryImmutableFingerprint {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [string[]]$IgnoredTopLevelNames = @()
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        return "<missing>"
    }

    $resolvedDirectory = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $ignored = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $IgnoredTopLevelNames) {
        [void]$ignored.Add($name)
    }
    $rows = Get-ChildItem -LiteralPath $resolvedDirectory -File -Recurse -ErrorAction Stop |
        Sort-Object FullName |
        ForEach-Object {
            $relative = $_.FullName.Substring($resolvedDirectory.Length).TrimStart('\').Replace('\', '/')
            $topLevelName = $relative.Split('/')[0]
            if (-not $ignored.Contains($topLevelName)) {
                $sha256 = (
                    Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256
                ).Hash.ToLowerInvariant()
                "$relative|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)|$sha256"
            }
        }
    return [string]::Join("`n", @($rows))
}

function Invoke-PackagedReadOnlyCli {
    param(
        [Parameter(Mandatory = $true)]
        [string]$CliPath,
        [Parameter(Mandatory = $true)]
        [ValidateSet("status", "doctor")]
        [string]$Command,
        [Parameter(Mandatory = $true)]
        [string]$DataDirectory,
        [Parameter(Mandatory = $true)]
        [string]$ResultDirectory
    )

    New-Item -ItemType Directory -Path $ResultDirectory -Force | Out-Null
    $resultId = [System.Guid]::NewGuid().ToString("N")
    $stdoutPath = Join-Path $ResultDirectory "$Command-$resultId.stdout.json"
    $stderrPath = Join-Path $ResultDirectory "$Command-$resultId.stderr.json"
    $argumentLine = "$Command --data-dir `"$DataDirectory`""
    $process = Start-Process `
        -FilePath $CliPath `
        -ArgumentList $argumentLine `
        -WorkingDirectory (Split-Path -Parent $CliPath) `
        -WindowStyle Hidden `
        -RedirectStandardOutput $stdoutPath `
        -RedirectStandardError $stderrPath `
        -PassThru
    # Windows PowerShell 5.1 can otherwise leave ExitCode null for a short-lived
    # redirected process even after WaitForExit reports completion.
    [void]$process.Handle
    try {
        if (-not $process.WaitForExit(15000)) {
            Stop-Process -Id $process.Id -Force
            [void]$process.WaitForExit(10000)
            throw "Packaged CLI $Command did not exit within 15 seconds."
        }

        return [pscustomobject]@{
            command = $Command
            exitCode = $process.ExitCode
            stdout = [System.IO.File]::ReadAllText(
                $stdoutPath,
                [System.Text.Encoding]::UTF8)
            stderr = [System.IO.File]::ReadAllText(
                $stderrPath,
                [System.Text.Encoding]::UTF8)
        }
    }
    finally {
        $process.Dispose()
    }
}

function Assert-PackagedReadOnlyCliResult {
    param(
        [Parameter(Mandatory = $true)]
        $Result,
        [Parameter(Mandatory = $true)]
        [int]$ExpectedExitCode,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedState,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedCode,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedInspection,
        [Parameter(Mandatory = $true)]
        [bool]$ExpectedIntegrityPerformed
    )

    if ($Result.exitCode -ne $ExpectedExitCode -or
        -not [string]::IsNullOrWhiteSpace($Result.stderr)) {
        throw "Packaged CLI $($Result.command) returned an unexpected exit code or stderr payload."
    }
    try {
        $document = $Result.stdout | ConvertFrom-Json
    }
    catch {
        throw "Packaged CLI $($Result.command) did not emit one JSON status document."
    }
    if ($document.contract -ne "tokenscope.read_only_status" -or
        $document.contractVersion -ne 1 -or
        -not $document.readOnly -or
        $document.state -ne $ExpectedState -or
        $document.code -ne $ExpectedCode -or
        $document.inspection -ne $ExpectedInspection -or
        $document.integrity.performed -ne $ExpectedIntegrityPerformed) {
        throw "Packaged CLI $($Result.command) violated the read-only status contract."
    }
}

function Get-CimProcessRowsWithRetry {
    param(
        [AllowEmptyString()]
        [string]$Filter = "",
        [ValidateRange(1, 8)]
        [int]$MaximumAttempts = 4
    )

    for ($attempt = 1; $attempt -le $MaximumAttempts; $attempt++) {
        try {
            if ([string]::IsNullOrWhiteSpace($Filter)) {
                return @(Get-CimInstance Win32_Process -ErrorAction Stop)
            }

            return @(Get-CimInstance Win32_Process `
                -Filter $Filter `
                -ErrorAction Stop)
        }
        catch [Microsoft.Management.Infrastructure.CimException] {
            if ($attempt -ge $MaximumAttempts) {
                throw
            }

            Start-Sleep -Milliseconds (200 * $attempt)
        }
    }

    throw "CIM process query exhausted its bounded retry loop."
}

function Get-ProcessTreeSnapshot {
    param(
        [Parameter(Mandatory = $true)]
        [int]$RootProcessId
    )

    $allProcesses = @(Get-CimProcessRowsWithRetry |
        Select-Object ProcessId, ParentProcessId, Name, WorkingSetSize, PrivatePageCount, KernelModeTime, UserModeTime)
    $includedIds = New-Object "System.Collections.Generic.HashSet[uint32]"
    [void]$includedIds.Add([uint32]$RootProcessId)
    $changed = $true
    while ($changed) {
        $changed = $false
        foreach ($processRow in $allProcesses) {
            if ($includedIds.Contains([uint32]$processRow.ParentProcessId) -and
                $includedIds.Add([uint32]$processRow.ProcessId)) {
                $changed = $true
            }
        }
    }

    $tree = @($allProcesses | Where-Object {
        $includedIds.Contains([uint32]$_.ProcessId)
    })
    $breakdown = @($tree |
        Group-Object Name |
        Sort-Object Name |
        ForEach-Object {
            [pscustomobject]@{
                name = $_.Name
                count = $_.Count
                workingSetBytes = [long](($_.Group |
                    Measure-Object -Property WorkingSetSize -Sum).Sum)
                privateBytes = [long](($_.Group |
                    Measure-Object -Property PrivatePageCount -Sum).Sum)
            }
        })
    return [pscustomobject]@{
        processCount = $tree.Count
        workingSetBytes = [long](($tree | Measure-Object -Property WorkingSetSize -Sum).Sum)
        privateBytes = [long](($tree | Measure-Object -Property PrivatePageCount -Sum).Sum)
        cpuTimeSeconds = [double](($tree | ForEach-Object {
            ([double]$_.KernelModeTime + [double]$_.UserModeTime) / 10000000
        } | Measure-Object -Sum).Sum)
        breakdown = $breakdown
    }
}

function Wait-ForOwnedProcessExit {
    param(
        [Parameter(Mandatory = $true)]
        [int]$ProcessId,
        [Parameter(Mandatory = $true)]
        [string]$ExpectedExecutablePath,
        [ValidateRange(1, 60)]
        [int]$TimeoutSeconds = 30
    )

    $resolvedExpected = [System.IO.Path]::GetFullPath(
        $ExpectedExecutablePath)
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        $running = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
        if ($null -eq $running) {
            return
        }

        $record = Get-CimInstance Win32_Process `
            -Filter "ProcessId = $ProcessId" `
            -ErrorAction SilentlyContinue
        if ($null -ne $record -and
            -not $record.ExecutablePath.Equals(
                $resolvedExpected,
                [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "PID $ProcessId was reused by an unexpected executable while waiting for exit."
        }

        Start-Sleep -Milliseconds 250
    }

    throw "Owned process $ProcessId remained visible after $TimeoutSeconds seconds."
}

function Measure-NativeView {
    param(
        [Parameter(Mandatory = $true)]
        [ValidateSet("compact", "overlay")]
        [string]$View,
        [Parameter(Mandatory = $true)]
        [string]$DataDirectory,
        [Parameter(Mandatory = $true)]
        [string]$SettingsFixture,
        [Parameter(Mandatory = $true)]
        [string]$ExecutablePath,
        [Parameter(Mandatory = $true)]
        [string]$WorkingDirectory,
        [Parameter(Mandatory = $true)]
        [string]$SessionsRoot,
        [Parameter(Mandatory = $true)]
        [ref]$OwnedProcess
    )

    New-Item -ItemType Directory -Path $DataDirectory -Force | Out-Null
    Copy-Item -LiteralPath $SettingsFixture -Destination (Join-Path $DataDirectory "settings.json") -Force
    $arguments = "--start-view $View --isolated-instance --data-dir `"$DataDirectory`" --sessions-root `"$SessionsRoot`""
    $process = Start-Process `
        -FilePath $ExecutablePath `
        -ArgumentList $arguments `
        -WorkingDirectory $WorkingDirectory `
        -WindowStyle Hidden `
        -PassThru
    $OwnedProcess.Value = $process

    $windowHandle = [IntPtr]::Zero
    $readyDeadline = [DateTimeOffset]::Now.AddSeconds(25)
    while ([DateTimeOffset]::Now -lt $readyDeadline) {
        Start-Sleep -Milliseconds 250
        $process.Refresh()
        if ($process.HasExited) {
            throw "$View process exited unexpectedly with code $($process.ExitCode)."
        }
        $windowHandle = [TokenScopePackaging.NativeWindows]::FindTokenScopeWindow($process.Id)
        if ($windowHandle -ne [IntPtr]::Zero) {
            break
        }
    }
    if ($windowHandle -eq [IntPtr]::Zero) {
        throw "$View process did not create a native TokenScope window within 25 seconds."
    }

    Start-Sleep -Seconds 3
    $process.Refresh()
    if ($process.HasExited) {
        throw "$View process exited before stable sampling."
    }
    $processRecord = @(Get-CimProcessRowsWithRetry `
        -Filter "ProcessId = $($process.Id)")[0]
    if (-not $processRecord.ExecutablePath.Equals(
        $ExecutablePath,
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "$View process path did not match the extracted executable."
    }

    $databasePath = Join-Path $DataDirectory "tokenscope.db"
    if (-not (Test-Path -LiteralPath $databasePath -PathType Leaf)) {
        throw "$View process did not create its isolated database."
    }

    $startTreeSample = Get-ProcessTreeSnapshot -RootProcessId $process.Id
    $sampleStart = [DateTimeOffset]::Now
    $treeSamples = New-Object System.Collections.Generic.List[object]
    $mainPeakWorkingSetBytes = 0L
    for ($sampleIndex = 0; $sampleIndex -lt 5; $sampleIndex++) {
        Start-Sleep -Seconds 1
        $process.Refresh()
        if ($process.HasExited) {
            throw "$View process exited during stable sampling."
        }
        $mainPeakWorkingSetBytes = [Math]::Max(
            $mainPeakWorkingSetBytes,
            $process.WorkingSet64)
        $treeSample = Get-ProcessTreeSnapshot -RootProcessId $process.Id
        if (@($treeSample.breakdown | Where-Object {
            $_.name -ieq "msedgewebview2.exe"
        }).Count -gt 0) {
            throw "$View unexpectedly created a WebView2 process."
        }
        $treeSamples.Add($treeSample)
    }

    $sampleSeconds = ([DateTimeOffset]::Now - $sampleStart).TotalSeconds
    $endTreeSample = $treeSamples[$treeSamples.Count - 1]
    $treeCpuPercent = if ($sampleSeconds -gt 0) {
        (($endTreeSample.cpuTimeSeconds - $startTreeSample.cpuTimeSeconds) /
            $sampleSeconds /
            [Environment]::ProcessorCount) * 100
    }
    else {
        0
    }
    $treeWorkingSetAverage = [long][Math]::Round(
        ($treeSamples | Measure-Object -Property workingSetBytes -Average).Average)
    $treeWorkingSetPeak = [long](
        ($treeSamples | Measure-Object -Property workingSetBytes -Maximum).Maximum)
    $treePrivateAverage = [long][Math]::Round(
        ($treeSamples | Measure-Object -Property privateBytes -Average).Average)
    $treePrivatePeak = [long](
        ($treeSamples | Measure-Object -Property privateBytes -Maximum).Maximum)
    $peakSample = $treeSamples |
        Sort-Object workingSetBytes -Descending |
        Select-Object -First 1

    $processRecord = @(Get-CimProcessRowsWithRetry `
        -Filter "ProcessId = $($process.Id)")[0]
    if (-not $processRecord.ExecutablePath.Equals(
        $ExecutablePath,
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to stop an unexpected $View process path."
    }
    Stop-Process -Id $process.Id -Force
    [void]$process.WaitForExit(10000)
    Wait-ForOwnedProcessExit `
        -ProcessId $process.Id `
        -ExpectedExecutablePath $ExecutablePath

    $runtimeLogPath = Join-Path $DataDirectory "runtime.log"
    return [pscustomobject]@{
        view = $View
        commandLine = $processRecord.CommandLine
        nativeWindowHandleFound = $true
        webView2ProcessCount = 0
        mainPeakWorkingSetBytes = $mainPeakWorkingSetBytes
        processTreeAverageWorkingSetBytes = $treeWorkingSetAverage
        processTreePeakWorkingSetBytes = $treeWorkingSetPeak
        processTreeAveragePrivateBytes = $treePrivateAverage
        processTreePeakPrivateBytes = $treePrivatePeak
        processTreeCount = $peakSample.processCount
        processTreeBreakdown = $peakSample.breakdown
        processTreeCpuPercent = [Math]::Round($treeCpuPercent, 4)
        sampleSeconds = [Math]::Round($sampleSeconds, 3)
        databaseBytes = (Get-Item -LiteralPath $databasePath).Length
        runtimeLogBytes = if (Test-Path -LiteralPath $runtimeLogPath) {
            (Get-Item -LiteralPath $runtimeLogPath).Length
        }
        else {
            0L
        }
        processStopped = $process.HasExited
    }
}

$cliCommandResultDirectory = Join-Path $extractDirectory "cli-command-results"
$missingCliDataDirectory = Join-Path $extractDirectory "missing-cli-data"
if (Test-Path -LiteralPath $missingCliDataDirectory) {
    throw "Missing-data CLI fixture unexpectedly exists before status."
}
$cliMissingStatusResult = Invoke-PackagedReadOnlyCli `
    -CliPath $cliExecutable.FullName `
    -Command "status" `
    -DataDirectory $missingCliDataDirectory `
    -ResultDirectory $cliCommandResultDirectory
Assert-PackagedReadOnlyCliResult `
    -Result $cliMissingStatusResult `
    -ExpectedExitCode 2 `
    -ExpectedState "unavailable" `
    -ExpectedCode "database_missing" `
    -ExpectedInspection "metadata" `
    -ExpectedIntegrityPerformed $false
if (Test-Path -LiteralPath $missingCliDataDirectory) {
    throw "Packaged CLI status created the missing data directory."
}

$smokeMutex = [System.Threading.Mutex]::new(
    $false,
    "Global\TokenScope-Product-Smoke")
try {
    $smokeMutexAcquired = $smokeMutex.WaitOne(0)
}
catch [System.Threading.AbandonedMutexException] {
    $smokeMutexAcquired = $true
}
if (-not $smokeMutexAcquired) {
    throw "Another TokenScope product smoke verification is already running."
}
try {
$preExistingTokenScope = @(
    Get-CimProcessRowsWithRetry -Filter "Name = 'TokenScope.exe'")
$candidateAlreadyRunning = @($preExistingTokenScope | Where-Object {
    -not [string]::IsNullOrWhiteSpace($_.ExecutablePath) -and
    $_.ExecutablePath.Equals(
        $executable.FullName,
        [System.StringComparison]::OrdinalIgnoreCase)
})
if ($candidateAlreadyRunning.Count -gt 0) {
    throw "Smoke launch refused because this exact release candidate is already running."
}

$realDataDirectory = Join-Path $env:LOCALAPPDATA "TokenScope"
$realDataVolatileTopLevelNames = if ($preExistingTokenScope.Count -gt 0) {
    @(
        "tokenscope.db",
        "tokenscope.db-wal",
        "tokenscope.db-shm",
        "tokenscope.db.writer.lock",
        "runtime.log",
        "runtime.log.previous",
        "WebView2"
    )
}
else {
    @()
}
$realDataFingerprintBefore = Get-DirectoryImmutableFingerprint `
    -Path $realDataDirectory `
    -IgnoredTopLevelNames $realDataVolatileTopLevelNames
$runtimeLogPath = Join-Path $isolatedDataDirectory "runtime.log"
$runtimeLogLengthBefore = if (Test-Path -LiteralPath $runtimeLogPath) {
    (Get-Item -LiteralPath $runtimeLogPath).Length
}
else {
    0L
}

try {
    $processArguments = "--smoke-test --data-dir `"$isolatedDataDirectory`" --sessions-root `"$fixtureSessionsRoot`""
    $startedProcess = Start-Process `
        -FilePath $executable.FullName `
        -ArgumentList $processArguments `
        -WorkingDirectory $executable.DirectoryName `
        -WindowStyle Hidden `
        -PassThru

    $deadline = [DateTimeOffset]::Now.AddSeconds($StartupTimeoutSeconds)
    $healthUri = $null
    $healthStatus = $null
    $verifiedCommandLine = $null
    $peakWorkingSetBytes = 0L
    $peakProcessTreeWorkingSetBytes = 0L
    $peakProcessTreePrivateBytes = 0L
    $peakProcessTreeCount = 0
    $peakProcessTreeBreakdown = @()
    while ([DateTimeOffset]::Now -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $startedProcess.Refresh()
        if ($startedProcess.HasExited) {
            break
        }
        $peakWorkingSetBytes = [Math]::Max($peakWorkingSetBytes, $startedProcess.WorkingSet64)
        $treeSample = Get-ProcessTreeSnapshot -RootProcessId $startedProcess.Id
        if ($treeSample.workingSetBytes -gt $peakProcessTreeWorkingSetBytes) {
            $peakProcessTreeWorkingSetBytes = $treeSample.workingSetBytes
            $peakProcessTreePrivateBytes = $treeSample.privateBytes
            $peakProcessTreeCount = $treeSample.processCount
            $peakProcessTreeBreakdown = $treeSample.breakdown
        }

        $processRecord = Get-CimInstance Win32_Process -Filter "ProcessId = $($startedProcess.Id)" -ErrorAction SilentlyContinue
        if ($null -eq $processRecord) {
            continue
        }
        if (-not $processRecord.ExecutablePath.Equals(
            $executable.FullName,
            [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Started process path did not match the extracted executable."
        }
        $verifiedCommandLine = $processRecord.CommandLine

        $listeners = @(Get-NetTCPConnection -OwningProcess $startedProcess.Id -State Listen -ErrorAction SilentlyContinue |
            Where-Object { $_.LocalAddress -eq "127.0.0.1" })
        foreach ($listener in $listeners) {
            $candidateHealthUri = "http://127.0.0.1:$($listener.LocalPort)/health"
            try {
                $response = Invoke-RestMethod -Uri $candidateHealthUri -Method Get -TimeoutSec 2
                if ($response.status -eq "ok") {
                    $healthUri = $candidateHealthUri
                    $healthStatus = $response.status
                    break
                }
            }
            catch {
            }
        }

    }

    $startedProcess.Refresh()
    if (-not $startedProcess.HasExited) {
        throw "TokenScope isolated smoke mode did not finish within $StartupTimeoutSeconds seconds."
    }
    if ($startedProcess.ExitCode -ne 0) {
        throw "TokenScope isolated smoke mode exited with code $($startedProcess.ExitCode)."
    }

    $isolatedDatabasePath = Join-Path $isolatedDataDirectory "tokenscope.db"
    if (-not (Test-Path -LiteralPath $isolatedDatabasePath -PathType Leaf)) {
        throw "Smoke process did not create an isolated TokenScope database; verify --data-dir support."
    }
    $smokeResultPath = Join-Path $isolatedDataDirectory "smoke-result.json"
    if (-not (Test-Path -LiteralPath $smokeResultPath -PathType Leaf)) {
        throw "Smoke process did not create smoke-result.json."
    }
    $smokeResult = [System.IO.File]::ReadAllText(
        $smokeResultPath,
        [System.Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($smokeResult.status -ne "passed" -or $smokeResult.exitCode -ne 0) {
        throw "Packaged application reported a failed internal smoke result."
    }
    $isolatedWebViewData = Join-Path $isolatedDataDirectory "WebView2"
    if (-not (Test-Path -LiteralPath $isolatedWebViewData -PathType Container)) {
        throw "WebView2 did not use the isolated data directory."
    }

    $cliDataFingerprintBefore = Get-DirectoryImmutableFingerprint `
        -Path $isolatedDataDirectory
    $cliStatusResult = Invoke-PackagedReadOnlyCli `
        -CliPath $cliExecutable.FullName `
        -Command "status" `
        -DataDirectory $isolatedDataDirectory `
        -ResultDirectory $cliCommandResultDirectory
    Assert-PackagedReadOnlyCliResult `
        -Result $cliStatusResult `
        -ExpectedExitCode 0 `
        -ExpectedState "healthy" `
        -ExpectedCode "ok" `
        -ExpectedInspection "metadata" `
        -ExpectedIntegrityPerformed $false
    $cliDoctorResult = Invoke-PackagedReadOnlyCli `
        -CliPath $cliExecutable.FullName `
        -Command "doctor" `
        -DataDirectory $isolatedDataDirectory `
        -ResultDirectory $cliCommandResultDirectory
    Assert-PackagedReadOnlyCliResult `
        -Result $cliDoctorResult `
        -ExpectedExitCode 0 `
        -ExpectedState "healthy" `
        -ExpectedCode "ok" `
        -ExpectedInspection "quick" `
        -ExpectedIntegrityPerformed $true
    $cliDataFingerprintAfter = Get-DirectoryImmutableFingerprint `
        -Path $isolatedDataDirectory
    if (-not $cliDataFingerprintAfter.Equals(
            $cliDataFingerprintBefore,
            [System.StringComparison]::Ordinal)) {
        throw "Packaged CLI status or doctor changed isolated data file names, hashes, mtimes, or sizes."
    }

    $compactMetrics = Measure-NativeView `
        -View "compact" `
        -DataDirectory $compactDataDirectory `
        -SettingsFixture $nativeSettingsFixture `
        -ExecutablePath $executable.FullName `
        -WorkingDirectory $executable.DirectoryName `
        -SessionsRoot $fixtureSessionsRoot `
        -OwnedProcess ([ref]$compactProcess)
    $overlayMetrics = Measure-NativeView `
        -View "overlay" `
        -DataDirectory $overlayDataDirectory `
        -SettingsFixture $nativeSettingsFixture `
        -ExecutablePath $executable.FullName `
        -WorkingDirectory $executable.DirectoryName `
        -SessionsRoot $fixtureSessionsRoot `
        -OwnedProcess ([ref]$overlayProcess)

    New-Item -ItemType Directory -Path $hiddenDataDirectory -Force | Out-Null
    Copy-Item -LiteralPath $hiddenSettingsFixture -Destination (Join-Path $hiddenDataDirectory "settings.json") -Force
    $idleArguments = "--isolated-instance --data-dir `"$hiddenDataDirectory`" --sessions-root `"$fixtureSessionsRoot`""
    $idleProcess = Start-Process `
        -FilePath $executable.FullName `
        -ArgumentList $idleArguments `
        -WorkingDirectory $executable.DirectoryName `
        -WindowStyle Hidden `
        -PassThru
    Start-Sleep -Seconds 3
    $idleProcess.Refresh()
    if ($idleProcess.HasExited) {
        throw "Hidden-mode overhead process exited unexpectedly with code $($idleProcess.ExitCode)."
    }
    $idleProcessRecord = @(Get-CimProcessRowsWithRetry `
        -Filter "ProcessId = $($idleProcess.Id)")[0]
    if (-not $idleProcessRecord.ExecutablePath.Equals(
        $executable.FullName,
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Hidden-mode process path did not match the extracted executable."
    }
    $hiddenDatabasePath = Join-Path $hiddenDataDirectory "tokenscope.db"
    if (-not (Test-Path -LiteralPath $hiddenDatabasePath -PathType Leaf)) {
        throw "Hidden-mode process did not create its isolated database."
    }
    $hiddenSecretPath = Join-Path $hiddenDataDirectory "otel-receiver.secret"
    if (-not (Test-Path -LiteralPath $hiddenSecretPath -PathType Leaf)) {
        throw "Hidden-mode process did not create its isolated OTLP secret."
    }
    $hiddenSecretSecurity = Assert-OtelSecretAcl -Path $hiddenSecretPath

    $idleCpuStart = $idleProcess.TotalProcessorTime.TotalSeconds
    $idleStartTreeSample = Get-ProcessTreeSnapshot -RootProcessId $idleProcess.Id
    $idleSampleStart = [DateTimeOffset]::Now
    $idleTreeSamples = New-Object System.Collections.Generic.List[object]
    $idleMainPeakWorkingSetBytes = 0L
    for ($sampleIndex = 0; $sampleIndex -lt 5; $sampleIndex++) {
        Start-Sleep -Seconds 1
        $idleProcess.Refresh()
        if ($idleProcess.HasExited) {
            throw "Hidden-mode overhead process exited during sampling."
        }
        $idleMainPeakWorkingSetBytes = [Math]::Max(
            $idleMainPeakWorkingSetBytes,
            $idleProcess.WorkingSet64)
        $idleTreeSamples.Add((Get-ProcessTreeSnapshot -RootProcessId $idleProcess.Id))
    }
    $idleProcess.Refresh()
    $idleSampleSeconds = ([DateTimeOffset]::Now - $idleSampleStart).TotalSeconds
    $idleEndTreeSample = $idleTreeSamples[$idleTreeSamples.Count - 1]
    $idleCpuPercent = if ($idleSampleSeconds -gt 0) {
        (($idleProcess.TotalProcessorTime.TotalSeconds - $idleCpuStart) /
            $idleSampleSeconds /
            [Environment]::ProcessorCount) * 100
    }
    else {
        0
    }
    $idleTreeCpuPercent = if ($idleSampleSeconds -gt 0) {
        (($idleEndTreeSample.cpuTimeSeconds - $idleStartTreeSample.cpuTimeSeconds) /
            $idleSampleSeconds /
            [Environment]::ProcessorCount) * 100
    }
    else {
        0
    }
    $idleTreeWorkingSetAverage = [long][Math]::Round(
        ($idleTreeSamples | Measure-Object -Property workingSetBytes -Average).Average)
    $idleTreeWorkingSetPeak = [long](
        ($idleTreeSamples | Measure-Object -Property workingSetBytes -Maximum).Maximum)
    $idleTreePrivateAverage = [long][Math]::Round(
        ($idleTreeSamples | Measure-Object -Property privateBytes -Average).Average)
    $idleTreePrivatePeak = [long](
        ($idleTreeSamples | Measure-Object -Property privateBytes -Maximum).Maximum)
    $idlePeakSample = $idleTreeSamples |
        Sort-Object workingSetBytes -Descending |
        Select-Object -First 1

    $idleProcessRecord = @(Get-CimProcessRowsWithRetry `
        -Filter "ProcessId = $($idleProcess.Id)")[0]
    if (-not $idleProcessRecord.ExecutablePath.Equals(
        $executable.FullName,
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to stop an unexpected hidden-mode process path."
    }
    Stop-Process -Id $idleProcess.Id -Force
    [void]$idleProcess.WaitForExit(10000)
    Wait-ForOwnedProcessExit `
        -ProcessId $idleProcess.Id `
        -ExpectedExecutablePath $executable.FullName

    $hiddenRuntimeLogBytes = if (Test-Path -LiteralPath (Join-Path $hiddenDataDirectory "runtime.log")) {
        (Get-Item -LiteralPath (Join-Path $hiddenDataDirectory "runtime.log")).Length
    }
    else {
        0L
    }
    $runtimeLogLengthAfter = if (Test-Path -LiteralPath $runtimeLogPath) {
        (Get-Item -LiteralPath $runtimeLogPath).Length
    }
    else {
        0L
    }
    $verification = [ordered]@{
        verificationSchema = "tokenscope.portable-verification/v3"
        verifiedAt = [DateTimeOffset]::Now.ToString("O")
        releaseDirectory = $releaseDirectory
        archivePath = $archivePath
        archiveBytes = $archiveInfo.Length
        archiveSha256 = $actualArchiveHash
        archiveSha256File = $archiveHashPath
        archiveSha256FileBytes = $archiveHashInfo.Length
        archiveSha256FileSha256 = $archiveHashFileHash
        releaseManifestPath = $manifestPath
        releaseManifestBytes = $manifestInfo.Length
        releaseManifestSha256 = $releaseManifestHash
        manifestEntries = $manifestResults.Count
        manifestPassed = @($manifestResults | Where-Object { $_.Passed }).Count
        sourceSnapshotDirectory = $sourceSnapshotRoot
        sourceManifestPath = $sourceManifestPath
        sourceManifestBytes = $sourceManifestInfo.Length
        sourceManifestSha256 = $sourceManifestHash
        sourceManifestEntries = $sourceManifestResults.Count
        sourceManifestPassed = @($sourceManifestResults | Where-Object { $_.Passed }).Count
        sbomPath = $sbomPath
        sbomSha256 = $sbomSha256
        provenancePath = $provenancePath
        provenanceSha256 = $provenanceSha256
        thirdPartyNoticesContract = $provenance.thirdPartyNotices.contract
        thirdPartyNoticesSha256 = $regeneratedThirdPartyNoticesSha256
        thirdPartyNoticesRegeneratedByteIdentical = $true
        thirdPartyNoticesPublishInventoryIncluded = $true
        thirdPartyNoticesSelfContainedRuntimeIncluded =
            [bool]$provenance.thirdPartyNotices.selfContainedRuntimeIncluded
        firstPartyBinaryManifestContract =
            $provenance.firstPartyBinaryManifest.contract
        firstPartyBinaryManifestSha256 = $firstPartyBinaryManifestSha256
        firstPartyBinaryManifestEntries = $firstPartyEntries.Count
        firstPartyBinaryManifestExactMatch = $true
        sourceRevision = $provenance.sourceRevision
        sourceTreeState = $provenance.sourceTreeState
        selfContained = [bool]$provenance.selfContained
        sourceRevisionTreeEntries = $sourceRevisionTreeEntries.Count
        sourceRevisionTreeMatched = $true
        ignoredLocalSourceCanaryCount = $ignoredLocalSourcePaths.Count
        ignoredLocalSourceCanariesExcluded = $true
        publishLogPath = $publishLogPath
        publishLogBytes = $publishLogInfo.Length
        publishLogSha256 = $publishLogHash
        publishLogExitCode = 0
        publishLogSuccessEvidenceLines = $publishSuccessLines.Count
        cliPublishLogSuccessEvidenceLines = $cliPublishSuccessLines.Count
        archiveEntries = $archiveEntryCount
        archiveContainsExecutable = $archiveHasExecutable
        archiveContainsCli = $archiveHasCli
        cliRequiredFileCount = $requiredCliFiles.Count
        cliExecutable = $cliExecutable.FullName
        cliProductVersion = $observedCliProductVersion
        cliFileVersion = $observedCliFileVersion
        cliMissingStatusExitCode = $cliMissingStatusResult.exitCode
        cliMissingStatusDidNotCreateDataDirectory =
            -not (Test-Path -LiteralPath $missingCliDataDirectory)
        cliStatusExitCode = $cliStatusResult.exitCode
        cliDoctorExitCode = $cliDoctorResult.exitCode
        cliReadOnlyContractPassed = $true
        cliDataTreeFileHashMtimeSizeUnchanged = $true
        smokeExecutable = $executable.FullName
        productVersion = $observedProductVersion
        fileVersion = $observedFileVersion
        expectedProductVersion = $expectedProductVersion
        expectedFileVersion = $expectedFileVersion
        smokeProcessId = $startedProcess.Id
        smokeCommandLine = if ($null -ne $verifiedCommandLine) { $verifiedCommandLine } else { $processArguments }
        smokePeakWorkingSetBytes = $peakWorkingSetBytes
        smokePeakProcessTreeWorkingSetBytes = $peakProcessTreeWorkingSetBytes
        smokePeakProcessTreePrivateBytes = $peakProcessTreePrivateBytes
        smokePeakProcessTreeCount = $peakProcessTreeCount
        smokePeakProcessTreeBreakdown = $peakProcessTreeBreakdown
        smokeExitCode = $startedProcess.ExitCode
        internalSmokeStatus = $smokeResult.status
        fixtureSessionsRoot = $fixtureSessionsRoot
        isolatedDataDirectory = $isolatedDataDirectory
        isolatedDatabaseBytes = (Get-Item -LiteralPath $isolatedDatabasePath).Length
        healthUri = $healthUri
        healthStatus = if ($healthStatus -eq "ok") { "ok" } else { "covered_by_internal_navigation" }
        productFullDashboardSurface = "system-browser"
        productFullDashboardSurfaceEvidence =
            "source-snapshot:$productShapeRelativePath@sha256:$productShapeSourceHash"
        compactNative = $compactMetrics
        overlayNative = $overlayMetrics
        idleHiddenMainPeakWorkingSetBytes = $idleMainPeakWorkingSetBytes
        idleHiddenProcessTreeAverageWorkingSetBytes = $idleTreeWorkingSetAverage
        idleHiddenProcessTreePeakWorkingSetBytes = $idleTreeWorkingSetPeak
        idleHiddenProcessTreeAveragePrivateBytes = $idleTreePrivateAverage
        idleHiddenProcessTreePeakPrivateBytes = $idleTreePrivatePeak
        idleHiddenProcessTreeCount = $idlePeakSample.processCount
        idleHiddenProcessTreeBreakdown = $idlePeakSample.breakdown
        idleHiddenMainCpuPercent = [Math]::Round($idleCpuPercent, 4)
        idleHiddenProcessTreeCpuPercent = [Math]::Round($idleTreeCpuPercent, 4)
        idleHiddenSampleSeconds = [Math]::Round($idleSampleSeconds, 3)
        idleHiddenProcessStopped = $idleProcess.HasExited
        idleHiddenDatabaseBytes = (Get-Item -LiteralPath $hiddenDatabasePath).Length
        idleHiddenOtelSecretOwnerIsCurrentUser = $hiddenSecretSecurity.ownerIsCurrentUser
        idleHiddenOtelSecretAclProtected = $hiddenSecretSecurity.aclProtected
        idleHiddenOtelSecretUnapprovedSensitiveAceCount = $hiddenSecretSecurity.unapprovedSensitiveAceCount
        runtimeLogBytesAppended = $runtimeLogLengthAfter - $runtimeLogLengthBefore
        idleHiddenRuntimeLogBytes = $hiddenRuntimeLogBytes
        smokeProcessStopped = $startedProcess.HasExited
    }
}
finally {
    if ($null -ne $idleProcess) {
        $idleProcess.Refresh()
        if (-not $idleProcess.HasExited) {
            $idleProcessRecord = Get-CimInstance Win32_Process -Filter "ProcessId = $($idleProcess.Id)" -ErrorAction SilentlyContinue
            if ($null -ne $idleProcessRecord -and
                $idleProcessRecord.ExecutablePath.Equals(
                    $executable.FullName,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $idleProcess.Id -Force
                [void]$idleProcess.WaitForExit(10000)
                Wait-ForOwnedProcessExit `
                    -ProcessId $idleProcess.Id `
                    -ExpectedExecutablePath $executable.FullName
            }
        }
    }

    foreach ($nativeProcess in @($overlayProcess, $compactProcess)) {
        if ($null -eq $nativeProcess) {
            continue
        }
        $nativeProcess.Refresh()
        if (-not $nativeProcess.HasExited) {
            $nativeProcessRecord = Get-CimInstance Win32_Process -Filter "ProcessId = $($nativeProcess.Id)" -ErrorAction SilentlyContinue
            if ($null -ne $nativeProcessRecord -and
                $nativeProcessRecord.ExecutablePath.Equals(
                    $executable.FullName,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $nativeProcess.Id -Force
                [void]$nativeProcess.WaitForExit(10000)
                Wait-ForOwnedProcessExit `
                    -ProcessId $nativeProcess.Id `
                    -ExpectedExecutablePath $executable.FullName
            }
        }
    }

    if ($null -ne $startedProcess) {
        $startedProcess.Refresh()
        if (-not $startedProcess.HasExited) {
            $processRecord = Get-CimInstance Win32_Process -Filter "ProcessId = $($startedProcess.Id)" -ErrorAction SilentlyContinue
            if ($null -ne $processRecord -and
                $processRecord.ExecutablePath.Equals(
                    $executable.FullName,
                    [System.StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $startedProcess.Id -Force
                [void]$startedProcess.WaitForExit(10000)
                Wait-ForOwnedProcessExit `
                    -ProcessId $startedProcess.Id `
                    -ExpectedExecutablePath $executable.FullName
                if ($null -ne $verification) {
                    $verification.smokeProcessStopped = $startedProcess.HasExited
                }
            }
        }
    }

    if (Test-Path -LiteralPath $extractDirectory) {
        [void](Assert-SafeRecursiveDeleteTarget -Path $extractDirectory)
        # Residual TOCTOU: PowerShell cannot hold a no-follow directory handle across this check and Remove-Item.
        for ($attempt = 1; $attempt -le 10; $attempt++) {
            try {
                [void](Assert-SafeRecursiveDeleteTarget -Path $extractDirectory)
                Remove-Item -LiteralPath $extractDirectory -Recurse -Force
                break
            }
            catch {
                if ($attempt -eq 10) {
                    throw
                }
                Start-Sleep -Milliseconds 250
            }
        }
    }
}

$realDataFingerprintAfter = Get-DirectoryImmutableFingerprint `
    -Path $realDataDirectory `
    -IgnoredTopLevelNames $realDataVolatileTopLevelNames
if ($realDataFingerprintAfter -ne $realDataFingerprintBefore) {
    throw "Smoke verification changed an immutable file in the real LOCALAPPDATA TokenScope directory."
}
$preExistingPreserved = $true
foreach ($preExistingProcess in $preExistingTokenScope) {
    $current = Get-CimInstance Win32_Process `
        -Filter "ProcessId = $($preExistingProcess.ProcessId)" `
        -ErrorAction SilentlyContinue
    if ($null -eq $current -or
        [string]::IsNullOrWhiteSpace($current.ExecutablePath) -or
        [string]::IsNullOrWhiteSpace($preExistingProcess.ExecutablePath) -or
        -not $current.ExecutablePath.Equals(
            $preExistingProcess.ExecutablePath,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        $preExistingPreserved = $false
        break
    }
}
if (-not $preExistingPreserved) {
    throw "Portable verification did not preserve every pre-existing TokenScope process."
}
$verification.realUserDataMetadataUnchanged = $true
$verification.realUserDataVerificationMode =
    if ($preExistingTokenScope.Count -gt 0) {
        "immutable-files-sha256-with-live-runtime-exclusions"
    }
    else {
        "full-tree-sha256"
    }
$verification.realUserDataVolatileTopLevelNames =
    [string[]]@($realDataVolatileTopLevelNames)
$verification.preExistingTokenScopeProcessCount =
    $preExistingTokenScope.Count
$verification.preExistingTokenScopeProcessesPreserved = $true
}
finally {
    if ($smokeMutexAcquired -and $null -ne $smokeMutex) {
        $smokeMutex.ReleaseMutex()
        $smokeMutexAcquired = $false
    }
    if ($null -ne $smokeMutex) {
        $smokeMutex.Dispose()
        $smokeMutex = $null
    }
}

[void](Assert-NoReparsePointInPath -Path $sourceManifestPath)
[void](Assert-NoReparsePointInPath -Path $publishLogPath)
Assert-NoReparsePointInTree -Path $sourceSnapshotRoot
$sourceManifestInfoAfter = Get-Item -LiteralPath $sourceManifestPath -Force -ErrorAction Stop
$sourceManifestHashAfter = (
    Get-FileHash -LiteralPath $sourceManifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if ($sourceManifestInfoAfter.Length -ne $sourceManifestInfo.Length -or
    $sourceManifestHashAfter -ne $sourceManifestHash) {
    throw "Source manifest changed during package verification."
}
$publishLogInfoAfter = Get-Item -LiteralPath $publishLogPath -Force -ErrorAction Stop
$publishLogHashAfter = (
    Get-FileHash -LiteralPath $publishLogPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if ($publishLogInfoAfter.Length -ne $publishLogInfo.Length -or
    $publishLogHashAfter -ne $publishLogHash) {
    throw "Publish log changed during package verification."
}
$finalSourceSnapshotPathSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$finalSourceSnapshotFiles = @(Get-ChildItem -LiteralPath $sourceSnapshotRoot -File -Recurse -ErrorAction Stop)
foreach ($finalSourceSnapshotFile in $finalSourceSnapshotFiles) {
    $finalSourceRelativePath = $finalSourceSnapshotFile.FullName.Substring(
        $resolvedSourceSnapshot.Length).TrimStart('\').Replace('\', '/')
    if (-not $finalSourceSnapshotPathSet.Add($finalSourceRelativePath) -or
        -not $sourceManifestHashByPath.ContainsKey($finalSourceRelativePath)) {
        throw "Build source snapshot file set changed during package verification: $finalSourceRelativePath"
    }
    $finalSourceHash = (
        Get-FileHash -LiteralPath $finalSourceSnapshotFile.FullName -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    if ($finalSourceHash -ne $sourceManifestHashByPath[$finalSourceRelativePath]) {
        throw "Build source snapshot content changed during package verification: $finalSourceRelativePath"
    }
}
if ($finalSourceSnapshotPathSet.Count -ne $sourceManifestHashByPath.Count) {
    throw "Build source snapshot file set changed during package verification."
}

[void](Assert-NoReparsePointInPath -Path $archivePath)
[void](Assert-NoReparsePointInPath -Path $archiveHashPath)
[void](Assert-NoReparsePointInPath -Path $manifestPath)
Assert-NoReparsePointInTree -Path $releaseDirectory

$finalArchiveInfo = Get-Item -LiteralPath $archivePath -Force -ErrorAction Stop
$finalArchiveHash = (
    Get-FileHash -LiteralPath $archivePath -Algorithm SHA256
).Hash.ToLowerInvariant()
if ($finalArchiveInfo.Length -ne $archiveInfo.Length -or
    $finalArchiveHash -ne $actualArchiveHash) {
    throw "Release archive size or SHA256 changed during package verification."
}

$finalArchiveHashInfo = Get-Item -LiteralPath $archiveHashPath -Force -ErrorAction Stop
$finalArchiveHashFileHash = (
    Get-FileHash -LiteralPath $archiveHashPath -Algorithm SHA256
).Hash.ToLowerInvariant()
$finalArchiveHashLines = @([System.IO.File]::ReadAllLines(
    $archiveHashPath,
    $strictUtf8Encoding))
if ($finalArchiveHashInfo.Length -ne $archiveHashInfo.Length -or
    $finalArchiveHashFileHash -ne $archiveHashFileHash -or
    $finalArchiveHashLines.Count -ne 1 -or
    -not $finalArchiveHashLines[0].Equals(
        $archiveHashLine,
        [System.StringComparison]::Ordinal)) {
    throw "Archive SHA256 sidecar size, hash, or content changed during package verification."
}

$finalManifestInfo = Get-Item -LiteralPath $manifestPath -Force -ErrorAction Stop
$finalReleaseManifestHash = (
    Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if ($finalManifestInfo.Length -ne $manifestInfo.Length -or
    $finalReleaseManifestHash -ne $releaseManifestHash) {
    throw "Release SHA256 manifest size or hash changed during package verification."
}

$finalPublishedPathSet = New-Object "System.Collections.Generic.HashSet[string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$finalReleaseFiles = @(Get-ChildItem -LiteralPath $releaseDirectory -File -Recurse -ErrorAction Stop)
foreach ($finalReleaseFile in $finalReleaseFiles) {
    if ($finalReleaseFile.FullName.Equals(
            [System.IO.Path]::GetFullPath($manifestPath),
            [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }
    $finalReleaseRelativePath = $finalReleaseFile.FullName.Substring(
        $resolvedDirectory.Length).TrimStart('\').Replace('\', '/')
    if (-not $finalPublishedPathSet.Add($finalReleaseRelativePath) -or
        -not $manifestHashByPath.ContainsKey($finalReleaseRelativePath)) {
        throw "Published directory closed-world file set changed: $finalReleaseRelativePath"
    }
    $finalReleaseFileHash = (
        Get-FileHash -LiteralPath $finalReleaseFile.FullName -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    if ($finalReleaseFileHash -ne $manifestHashByPath[$finalReleaseRelativePath]) {
        throw "Published directory file hash changed: $finalReleaseRelativePath"
    }
}
foreach ($finalExpectedReleasePath in $manifestHashByPath.Keys) {
    if (-not $finalPublishedPathSet.Contains($finalExpectedReleasePath)) {
        throw "Published directory lost a manifested file: $finalExpectedReleasePath"
    }
}
if ($finalPublishedPathSet.Count -ne $manifestHashByPath.Count) {
    throw "Published directory no longer matches its closed-world SHA256 manifest."
}

$verification.verifiedAt = [DateTimeOffset]::Now.ToString("O")
$json = $verification | ConvertTo-Json -Depth 5
Write-NewUtf8FileAtomically -Path $verificationPath -Content $json
$verification
}
finally {
    if ($smokeMutexAcquired -and $null -ne $smokeMutex) {
        $smokeMutex.ReleaseMutex()
    }
    if ($null -ne $smokeMutex) {
        $smokeMutex.Dispose()
    }
    if ($testMutexAcquired -and $null -ne $testMutex) {
        $testMutex.ReleaseMutex()
    }
    if ($null -ne $testMutex) {
        $testMutex.Dispose()
    }
}
