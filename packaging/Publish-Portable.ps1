[CmdletBinding(PositionalBinding = $false)]
param(
    [ValidateSet("Release")]
    [string]$Configuration = "Release",
    [ValidateSet("win-x64")]
    [string]$RuntimeIdentifier = "win-x64",
    [ValidatePattern('\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z')]
    [string]$ReleaseName = "TokenScope-win-x64",
    [AllowEmptyString()]
    [string]$ReleaseRoot = "",
    [switch]$SelfContained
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

$packagingRoot = Split-Path -Parent $PSCommandPath
$projectRoot = Split-Path -Parent $packagingRoot
$workspaceRoot = Split-Path -Parent (Split-Path -Parent $projectRoot)
$outputsRoot = Join-Path $workspaceRoot "outputs"
if ([string]::IsNullOrWhiteSpace($ReleaseRoot)) {
    $releaseRoot = Join-Path $workspaceRoot "outputs\tokenscope_release_rc1_20260726"
}
else {
    $releaseRoot = $ReleaseRoot
}
$releaseRoot = [System.IO.Path]::GetFullPath($releaseRoot)
$publishRoot = Join-Path $releaseRoot $ReleaseName
$buildRoot = Join-Path $releaseRoot ".build"
$sourceSnapshotRoot = Join-Path $buildRoot "source"
$cliPublishRoot = Join-Path $buildRoot "cli-publish"
$sourceProjectPath = Join-Path $projectRoot "src\TokenScope.App\TokenScope.App.csproj"
$cliSourceProjectPath = Join-Path $projectRoot "src\TokenScope.Cli\TokenScope.Cli.csproj"
$launcherPath = Join-Path $packagingRoot "START_TOKENSCOPE.cmd"
$readmePath = Join-Path $packagingRoot "README-portable.txt"
$licensePath = Join-Path $projectRoot "LICENSE"
$thirdPartyNoticesPath = Join-Path $projectRoot "THIRD-PARTY-NOTICES.md"
$manifestPath = Join-Path $publishRoot "SHA256SUMS.txt"
$archivePath = Join-Path $releaseRoot "$ReleaseName.zip"
$archiveHashPath = Join-Path $releaseRoot "$ReleaseName.zip.sha256"
$sourceManifestPath = Join-Path $releaseRoot "$ReleaseName.source-SHA256SUMS.txt"
$sbomPath = Join-Path $releaseRoot "$ReleaseName.sbom.cdx.json"
$provenancePath = Join-Path $releaseRoot "$ReleaseName.provenance.json"
$publishLogPath = Join-Path $releaseRoot "$ReleaseName.publish.log"
$verificationPath = Join-Path $releaseRoot "$ReleaseName.verification.json"

$resolvedWorkspace = [System.IO.Path]::GetFullPath($workspaceRoot).TrimEnd('\')
$resolvedOutputs = [System.IO.Path]::GetFullPath($outputsRoot).TrimEnd('\')
$resolvedRelease = [System.IO.Path]::GetFullPath($releaseRoot).TrimEnd('\')
if (-not $resolvedOutputs.StartsWith($resolvedWorkspace + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "The workspace outputs directory is outside the workspace: $resolvedOutputs"
}
if ($resolvedRelease.Equals($resolvedOutputs, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $resolvedRelease.StartsWith($resolvedOutputs + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ReleaseRoot must be a strict child of the workspace outputs directory: $resolvedRelease"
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

function Assert-StrictReleaseChild {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $resolvedTarget = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($resolvedTarget.Equals($resolvedRelease, [System.StringComparison]::OrdinalIgnoreCase) -or
        -not $resolvedTarget.StartsWith($resolvedRelease + "\", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to modify a path outside the release root: $resolvedTarget"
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

function Assert-SourceSnapshotClosedWorld {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Root,
        [Parameter(Mandatory = $true)]
        $ExpectedHashByPath
    )

    Assert-NoReparsePointInTree -Path $Root
    $resolvedRoot = [System.IO.Path]::GetFullPath($Root).TrimEnd('\')
    $observedPaths = New-Object "System.Collections.Generic.HashSet[string]" (
        [System.StringComparer]::OrdinalIgnoreCase)
    $observedFiles = @(Get-ChildItem -LiteralPath $resolvedRoot -File -Recurse -ErrorAction Stop)
    foreach ($observedFile in $observedFiles) {
        $relativePath = $observedFile.FullName.Substring(
            $resolvedRoot.Length).TrimStart('\').Replace('\', '/')
        if (-not $observedPaths.Add($relativePath)) {
            throw "Build source snapshot contains a case-insensitive duplicate path: $relativePath"
        }
        if (-not $ExpectedHashByPath.ContainsKey($relativePath)) {
            throw "Build source snapshot gained an unmanifested file: $relativePath"
        }
        $observedHash = (
            Get-FileHash -LiteralPath $observedFile.FullName -Algorithm SHA256
        ).Hash.ToLowerInvariant()
        if ($observedHash -ne $ExpectedHashByPath[$relativePath]) {
            throw "Build source snapshot content changed: $relativePath"
        }
    }
    foreach ($expectedPath in $ExpectedHashByPath.Keys) {
        if (-not $observedPaths.Contains($expectedPath)) {
            throw "Build source snapshot lost a manifested file: $expectedPath"
        }
    }
    if ($observedPaths.Count -ne $ExpectedHashByPath.Count) {
        throw "Build source snapshot no longer matches its closed-world manifest."
    }
}

function Get-RecordedSourceRevision {
    param([Parameter(Mandatory = $true)][string]$ProjectRoot)

    # PowerShell can return multiple ApplicationInfo objects when more than one
    # Git installation is present on PATH. Always invoke exactly the first
    # resolved application instead of letting an array stringify into an
    # invalid combined command path.
    $gitCandidates = @(Get-Command -Name "git" -CommandType Application -ErrorAction SilentlyContinue)
    if ($gitCandidates.Count -eq 0) {
        throw "Portable release provenance requires Git to record the source revision."
    }
    $git = $gitCandidates[0]
    $revisionOutput = @(& $git.Source -C $ProjectRoot rev-parse --verify HEAD 2>&1 |
        ForEach-Object { $_.ToString().Trim() })
    if ($LASTEXITCODE -ne 0 -or $revisionOutput.Count -ne 1 -or
        $revisionOutput[0] -notmatch '\A[0-9a-f]{40}\z') {
        throw "Portable release provenance requires one immutable Git revision."
    }
    return $revisionOutput[0]
}

function Assert-CleanSourceTree {
    param([Parameter(Mandatory = $true)][string]$ProjectRoot)

    $gitCandidates = @(Get-Command -Name "git" -CommandType Application -ErrorAction Stop)
    if ($gitCandidates.Count -eq 0) {
        throw "Portable release provenance requires Git to inspect the source tree."
    }
    $git = $gitCandidates[0]
    $statusOutput = @(& $git.Source -C $ProjectRoot status --porcelain=v1 --untracked-files=all 2>&1 |
        ForEach-Object { $_.ToString() })
    if ($LASTEXITCODE -ne 0) {
        throw "Portable release provenance could not inspect the Git working tree."
    }
    if ($statusOutput.Count -eq 0) {
        return "clean"
    }
    throw "Portable release requires a clean Git working tree and index."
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
        throw "Portable release could not enumerate the recorded Git revision."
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

function Export-GitBlob {
    param(
        [Parameter(Mandatory = $true)]
        [string]$GitPath,
        [Parameter(Mandatory = $true)]
        [string]$ProjectRoot,
        [Parameter(Mandatory = $true)]
        [ValidatePattern('\A[0-9a-f]{40}\z')]
        [string]$ObjectId,
        [Parameter(Mandatory = $true)]
        [string]$DestinationPath
    )

    $destinationDirectory = Split-Path -Parent $DestinationPath
    New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $GitPath
    $startInfo.WorkingDirectory = $ProjectRoot
    $startInfo.Arguments = "cat-file blob $ObjectId"
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true

    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    $destinationStream = $null
    $started = $false
    try {
        $destinationStream = [System.IO.File]::Open(
            $DestinationPath,
            [System.IO.FileMode]::CreateNew,
            [System.IO.FileAccess]::Write,
            [System.IO.FileShare]::None)
        $started = $process.Start()
        if (-not $started) {
            throw "Git did not start while exporting a recorded source blob."
        }
        $errorTask = $process.StandardError.ReadToEndAsync()
        $process.StandardOutput.BaseStream.CopyTo($destinationStream)
        $destinationStream.Flush($true)
        $destinationStream.Dispose()
        $destinationStream = $null
        $process.WaitForExit()
        $errorText = $errorTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            throw "Git could not export recorded source blob $ObjectId`: $errorText"
        }
    }
    catch {
        if ($null -ne $destinationStream) {
            $destinationStream.Dispose()
            $destinationStream = $null
        }
        if (Test-Path -LiteralPath $DestinationPath -PathType Leaf) {
            Remove-Item -LiteralPath $DestinationPath -Force
        }
        throw
    }
    finally {
        if ($null -ne $destinationStream) {
            $destinationStream.Dispose()
        }
        if ($started -and -not $process.HasExited) {
            $process.Kill()
            $process.WaitForExit()
        }
        $process.Dispose()
    }
}

function Merge-ClosedWorldFileTree {
    param(
        [Parameter(Mandatory = $true)]
        [string]$SourceRoot,
        [Parameter(Mandatory = $true)]
        [string]$DestinationRoot
    )

    Assert-NoReparsePointInTree -Path $SourceRoot
    Assert-NoReparsePointInTree -Path $DestinationRoot
    $resolvedSourceRoot = [System.IO.Path]::GetFullPath($SourceRoot).TrimEnd('\')
    $resolvedDestinationRoot = [System.IO.Path]::GetFullPath(
        $DestinationRoot).TrimEnd('\')
    $sourceFiles = @(Get-ChildItem `
        -LiteralPath $resolvedSourceRoot `
        -File `
        -Recurse `
        -ErrorAction Stop |
        Sort-Object FullName)
    if ($sourceFiles.Count -eq 0) {
        throw "CLI publish produced no files to merge."
    }

    $added = 0
    $shared = 0
    foreach ($sourceFile in $sourceFiles) {
        $relativePath = $sourceFile.FullName.Substring(
            $resolvedSourceRoot.Length).TrimStart('\')
        $destinationPath = [System.IO.Path]::GetFullPath(
            (Join-Path $resolvedDestinationRoot $relativePath))
        if (-not $destinationPath.StartsWith(
            $resolvedDestinationRoot + "\",
            [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "CLI publish path escapes the portable payload: $relativePath"
        }

        $sourceHash = (Get-FileHash `
            -LiteralPath $sourceFile.FullName `
            -Algorithm SHA256).Hash.ToLowerInvariant()
        if (Test-Path -LiteralPath $destinationPath) {
            if (-not (Test-Path -LiteralPath $destinationPath -PathType Leaf)) {
                throw "CLI publish conflicts with a non-file payload path: $relativePath"
            }
            $destinationHash = (Get-FileHash `
                -LiteralPath $destinationPath `
                -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($sourceHash -ne $destinationHash) {
                throw "CLI publish conflicts with different shared payload content: $relativePath"
            }
            $shared++
            continue
        }

        $destinationDirectory = Split-Path -Parent $destinationPath
        New-Item -ItemType Directory -Path $destinationDirectory -Force | Out-Null
        Copy-Item -LiteralPath $sourceFile.FullName -Destination $destinationPath
        $copiedHash = (Get-FileHash `
            -LiteralPath $destinationPath `
            -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($copiedHash -ne $sourceHash) {
            throw "CLI payload copy changed content: $relativePath"
        }
        $added++
    }

    return [pscustomobject]@{
        SourceFiles = $sourceFiles.Count
        AddedFiles = $added
        IdenticalSharedFiles = $shared
    }
}

function New-FirstPartyBinaryManifest {
    param(
        [Parameter(Mandatory = $true)]
        [string]$PublishRoot,
        [Parameter(Mandatory = $true)]
        [string]$OutputPath,
        [Parameter(Mandatory = $true)]
        [ValidatePattern('\A[0-9a-f]{40}\z')]
        [string]$SourceRevision
    )

    $resolvedPublishRoot = [System.IO.Path]::GetFullPath(
        $PublishRoot).TrimEnd('\')
    $resolvedOutputPath = [System.IO.Path]::GetFullPath($OutputPath)
    if (-not $resolvedOutputPath.StartsWith(
        $resolvedPublishRoot + "\",
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "First-party binary manifest must be inside the portable payload."
    }

    $expectedPaths = @(
        "TokenScope.exe",
        "TokenScope.dll",
        "TokenScope.Core.dll",
        "TokenScope.Cli.exe",
        "TokenScope.Cli.dll")
    $expectedSet = New-Object "System.Collections.Generic.HashSet[string]" (
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($expectedPath in $expectedPaths) {
        [void]$expectedSet.Add($expectedPath)
    }

    $observedPaths = @(Get-ChildItem `
        -LiteralPath $resolvedPublishRoot `
        -File `
        -Recurse `
        -ErrorAction Stop |
        Where-Object {
            $_.Name.StartsWith(
                "TokenScope",
                [System.StringComparison]::OrdinalIgnoreCase) -and
            $_.Extension -in @(".exe", ".dll")
        } |
        ForEach-Object {
            $_.FullName.Substring(
                $resolvedPublishRoot.Length).TrimStart('\').Replace('\', '/')
        } |
        Sort-Object)
    foreach ($observedPath in $observedPaths) {
        if (-not $expectedSet.Contains($observedPath)) {
            throw "Portable payload contains an unknown TokenScope first-party binary: $observedPath"
        }
    }
    if ($observedPaths.Count -ne $expectedPaths.Count) {
        throw "Portable payload first-party binary file count is not exactly five."
    }

    $projectsByPath = @{
        "TokenScope.exe" = "TokenScope.App"
        "TokenScope.dll" = "TokenScope.App"
        "TokenScope.Core.dll" = "TokenScope.Core"
        "TokenScope.Cli.exe" = "TokenScope.Cli"
        "TokenScope.Cli.dll" = "TokenScope.Cli"
    }
    $entries = foreach ($expectedPath in $expectedPaths) {
        if ($observedPaths -notcontains $expectedPath) {
            throw "Portable payload is missing required first-party binary: $expectedPath"
        }
        $binaryPath = Join-Path $resolvedPublishRoot $expectedPath
        [ordered]@{
            relativePath = $expectedPath
            sha256 = (Get-FileHash `
                -LiteralPath $binaryPath `
                -Algorithm SHA256).Hash.ToLowerInvariant()
            project = $projectsByPath[$expectedPath]
        }
    }
    $manifest = [ordered]@{
        contract = "tokenscope.first_party_binary_inventory/v1"
        sourceRevision = $SourceRevision
        entries = @($entries)
    }
    [System.IO.File]::WriteAllText(
        $resolvedOutputPath,
        ($manifest | ConvertTo-Json -Depth 5),
        [System.Text.UTF8Encoding]::new($false))
    return [pscustomobject]@{
        Path = $resolvedOutputPath
        Sha256 = (Get-FileHash `
            -LiteralPath $resolvedOutputPath `
            -Algorithm SHA256).Hash.ToLowerInvariant()
        Entries = $expectedPaths.Count
    }
}

$sourceRevision = Get-RecordedSourceRevision -ProjectRoot $projectRoot
$sourceTreeState = Assert-CleanSourceTree -ProjectRoot $projectRoot
$sourceTreeEntries = @(Get-GitRevisionTreeEntries `
    -ProjectRoot $projectRoot `
    -Revision $sourceRevision)
$gitApplication = @(Get-Command -Name "git" -CommandType Application -ErrorAction Stop)[0]

$packagingMutex = $null
$packagingMutexAcquired = $false
try {
    $mutexMaterial = $resolvedRelease.ToUpperInvariant()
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
    $packagingMutex = [System.Threading.Mutex]::new($false, $mutexName)
    try {
        $packagingMutexAcquired = $packagingMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $packagingMutexAcquired = $true
    }
    if (-not $packagingMutexAcquired) {
        throw "Another TokenScope packaging operation is already using this release root."
    }

[void](Assert-NoReparsePointInPath -Path $resolvedOutputs)
[void](Assert-NoReparsePointInPath -Path $resolvedRelease)
$publishRoot = Assert-StrictReleaseChild -Path $publishRoot
$buildRoot = Assert-StrictReleaseChild -Path $buildRoot
$sourceSnapshotRoot = Assert-StrictReleaseChild -Path $sourceSnapshotRoot
$cliPublishRoot = Assert-StrictReleaseChild -Path $cliPublishRoot
$archivePath = Assert-StrictReleaseChild -Path $archivePath
$archiveHashPath = Assert-StrictReleaseChild -Path $archiveHashPath
$sourceManifestPath = Assert-StrictReleaseChild -Path $sourceManifestPath
$sbomPath = Assert-StrictReleaseChild -Path $sbomPath
$provenancePath = Assert-StrictReleaseChild -Path $provenancePath
$publishLogPath = Assert-StrictReleaseChild -Path $publishLogPath
$verificationPath = Assert-StrictReleaseChild -Path $verificationPath

Assert-PathsDoNotOverlap -FirstPath $projectRoot -SecondPath $resolvedRelease -Description "source and release roots"
Assert-PathsDoNotOverlap -FirstPath $publishRoot -SecondPath $buildRoot -Description "publish and build roots"
Assert-PathsDoNotOverlap -FirstPath $publishRoot -SecondPath $cliPublishRoot -Description "payload and CLI staging roots"
Assert-PathsDoNotOverlap -FirstPath $sourceSnapshotRoot -SecondPath $cliPublishRoot -Description "source snapshot and CLI staging roots"
foreach ($sidecarPath in @(
        $archivePath,
        $archiveHashPath,
        $sourceManifestPath,
        $sbomPath,
        $provenancePath,
        $publishLogPath,
        $verificationPath)) {
    Assert-PathsDoNotOverlap -FirstPath $publishRoot -SecondPath $sidecarPath -Description "publish root and sidecar"
    Assert-PathsDoNotOverlap -FirstPath $buildRoot -SecondPath $sidecarPath -Description "build root and sidecar"
}

foreach ($requiredSourcePath in @(
        $sourceProjectPath,
        $cliSourceProjectPath,
        $launcherPath,
        $readmePath,
        $licensePath,
        $thirdPartyNoticesPath,
        (Join-Path $projectRoot "tools\ci\New-NuGetLockSbom.ps1"))) {
    if (-not (Test-Path -LiteralPath $requiredSourcePath -PathType Leaf)) {
        throw "Required packaging source is missing: $requiredSourcePath"
    }
}
[void](Get-Command -Name "dotnet" -CommandType Application -ErrorAction Stop)
[void](Get-Command -Name "git" -CommandType Application -ErrorAction Stop)
[void](Assert-NoReparsePointInPath -Path $projectRoot)
Assert-NoReparsePointInTree -Path $projectRoot

$candidateDirectoryTargets = @($publishRoot, $buildRoot)
$candidateFileTargets = @(
    $archivePath,
    $archiveHashPath,
    $sourceManifestPath,
    $sbomPath,
    $provenancePath,
    $publishLogPath,
    $verificationPath,
    (Join-Path $resolvedRelease "TokenScope-Setup.exe"),
    (Join-Path $resolvedRelease "TokenScope-Setup.verification.json"))
foreach ($candidateTarget in @(
        $candidateDirectoryTargets + $candidateFileTargets)) {
    if (Test-Path -LiteralPath $candidateTarget) {
        throw (
            "Refusing to overwrite an existing release-candidate artifact; " +
            "publish the final candidate into a fresh timestamped release root: " +
            $candidateTarget)
    }
}

New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
[void](Assert-NoReparsePointInPath -Path $resolvedRelease)
New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null
New-Item -ItemType Directory -Path $buildRoot -Force | Out-Null
New-Item -ItemType Directory -Path $sourceSnapshotRoot -Force | Out-Null
New-Item -ItemType Directory -Path $cliPublishRoot -Force | Out-Null
[void](Assert-NoReparsePointInPath -Path $publishRoot)
[void](Assert-NoReparsePointInPath -Path $sourceSnapshotRoot)
[void](Assert-NoReparsePointInPath -Path $cliPublishRoot)

$sourceSnapshotPrefix = $sourceSnapshotRoot.TrimEnd('\') + "\"
foreach ($sourceEntry in $sourceTreeEntries) {
    $relativeSource = $sourceEntry.Path.Replace('/', '\')
    $snapshotPath = [System.IO.Path]::GetFullPath((Join-Path $sourceSnapshotRoot $relativeSource))
    if (-not $snapshotPath.StartsWith(
        $sourceSnapshotPrefix,
        [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to copy a source file outside the build snapshot: $snapshotPath"
    }
    Export-GitBlob `
        -GitPath $gitApplication.Source `
        -ProjectRoot $projectRoot `
        -ObjectId $sourceEntry.ObjectId `
        -DestinationPath $snapshotPath
}

$sourceFiles = @(Get-ChildItem -LiteralPath $sourceSnapshotRoot -File -Recurse |
    Sort-Object FullName)
if ($sourceFiles.Count -eq 0) {
    throw "Build source snapshot contains no source files."
}
if ($sourceFiles.Count -ne $sourceTreeEntries.Count) {
    throw "Build source snapshot does not contain the recorded Git tree file count."
}
$sourceManifestHashByPath = New-Object "System.Collections.Generic.Dictionary[string,string]" (
    [System.StringComparer]::OrdinalIgnoreCase)
$sourceManifestLines = foreach ($sourceFile in $sourceFiles) {
    $relativeSource = $sourceFile.FullName.Substring(
        $sourceSnapshotRoot.Length).TrimStart('\').Replace('\', '/')
    if ($sourceManifestHashByPath.ContainsKey($relativeSource)) {
        throw "Build source snapshot contains a case-insensitive duplicate path: $relativeSource"
    }
    $sourceHash = (
        Get-FileHash -LiteralPath $sourceFile.FullName -Algorithm SHA256
    ).Hash.ToLowerInvariant()
    $sourceManifestHashByPath.Add($relativeSource, $sourceHash)
    "$sourceHash  $relativeSource"
}
[System.IO.File]::WriteAllLines(
    $sourceManifestPath,
    $sourceManifestLines,
    [System.Text.UTF8Encoding]::new($false))
$sourceManifestInfoBeforePublish = Get-Item -LiteralPath $sourceManifestPath -Force -ErrorAction Stop
$sourceManifestHashBeforePublish = (
    Get-FileHash -LiteralPath $sourceManifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
Assert-SourceSnapshotClosedWorld `
    -Root $sourceSnapshotRoot `
    -ExpectedHashByPath $sourceManifestHashByPath

$sourceSnapshotLicensePath = Join-Path $sourceSnapshotRoot "LICENSE"
$sourceSnapshotThirdPartyNoticesPath = Join-Path `
    $sourceSnapshotRoot `
    "THIRD-PARTY-NOTICES.md"
$sourceSbomGeneratorPath = Join-Path `
    $sourceSnapshotRoot `
    "tools\ci\New-NuGetLockSbom.ps1"
$sourceSbomTestPath = Join-Path `
    $sourceSnapshotRoot `
    "tools\ci\Test-NuGetLockSbom.ps1"
$sourceThirdPartyNoticesGeneratorPath = Join-Path `
    $sourceSnapshotRoot `
    "tools\ci\New-ThirdPartyNotices.ps1"
foreach ($requiredSnapshotPath in @(
        $sourceSnapshotLicensePath,
        $sourceSnapshotThirdPartyNoticesPath,
        $sourceSbomGeneratorPath,
        $sourceSbomTestPath,
        $sourceThirdPartyNoticesGeneratorPath)) {
    if (-not (Test-Path -LiteralPath $requiredSnapshotPath -PathType Leaf)) {
        throw "Build source snapshot is missing release evidence input: $requiredSnapshotPath"
    }
}
& $sourceSbomGeneratorPath -OutputPath $sbomPath | Out-Null
if (-not (Test-Path -LiteralPath $sbomPath -PathType Leaf)) {
    throw "Source-snapshot SBOM generation did not produce an artifact: $sbomPath"
}
& $sourceSbomTestPath -ArtifactPath $sbomPath | Out-Null
$sbomSha256 = (Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash.ToLowerInvariant()
[xml]$sourceVersionProps = Get-Content `
    -LiteralPath (Join-Path $sourceSnapshotRoot "Directory.Build.props") `
    -Raw `
    -Encoding UTF8
$portableVersion = [string]$sourceVersionProps.Project.PropertyGroup.InformationalVersion
if ([string]::IsNullOrWhiteSpace($portableVersion)) {
    throw "Build source snapshot does not declare InformationalVersion."
}
$provenance = [ordered]@{
    schemaVersion = "tokenscope.portable-provenance/v2"
    productVersion = $portableVersion
    sourceRevision = $sourceRevision
    sourceTreeState = $sourceTreeState
    configuration = $Configuration
    runtimeIdentifier = $RuntimeIdentifier
    selfContained = [bool]$SelfContained
    sourceManifest = [ordered]@{
        fileName = "SOURCE-SHA256SUMS.txt"
        sha256 = $sourceManifestHashBeforePublish
        entries = $sourceFiles.Count
    }
    sbom = [ordered]@{
        fileName = "$ReleaseName.sbom.cdx.json"
        sha256 = $sbomSha256
    }
}

$snapshotProjects = @(Get-ChildItem -LiteralPath $sourceSnapshotRoot -File -Recurse |
    Where-Object {
        $_.FullName -notmatch '\\(bin|obj)\\' -and
        $_.Extension -in @(".csproj", ".fsproj", ".vbproj")
    } |
    Sort-Object FullName)
if ($snapshotProjects.Count -eq 0) {
    throw "Build source snapshot contains no project files."
}
$expectedSnapshotProject = [System.IO.Path]::GetFullPath(
    (Join-Path $sourceSnapshotRoot "src\TokenScope.App\TokenScope.App.csproj"))
if (@($snapshotProjects | Where-Object {
    $_.FullName.Equals(
        $expectedSnapshotProject,
        [System.StringComparison]::OrdinalIgnoreCase)
}).Count -ne 1) {
    throw "Source snapshot does not contain exactly one application project."
}
$expectedSnapshotCliProject = [System.IO.Path]::GetFullPath(
    (Join-Path $sourceSnapshotRoot "src\TokenScope.Cli\TokenScope.Cli.csproj"))
if (@($snapshotProjects | Where-Object {
    $_.FullName.Equals(
        $expectedSnapshotCliProject,
        [System.StringComparison]::OrdinalIgnoreCase)
}).Count -ne 1) {
    throw "Source snapshot does not contain exactly one CLI project."
}
foreach ($snapshotProject in $snapshotProjects) {
    $snapshotLockFile = Join-Path $snapshotProject.DirectoryName "packages.lock.json"
    if (-not (Test-Path -LiteralPath $snapshotLockFile -PathType Leaf)) {
        throw "Snapshot project is missing its checked-in packages.lock.json: $($snapshotProject.FullName)"
    }
    [void](Assert-NoReparsePointInPath -Path $snapshotLockFile)
    if ((Get-Item -LiteralPath $snapshotLockFile -Force -ErrorAction Stop).Length -le 0) {
        throw "Snapshot project lock file is empty: $snapshotLockFile"
    }
}

$projectPath = Join-Path $sourceSnapshotRoot "src\TokenScope.App\TokenScope.App.csproj"
if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
    throw "Source snapshot did not contain the application project: $projectPath"
}
$cliProjectPath = Join-Path $sourceSnapshotRoot "src\TokenScope.Cli\TokenScope.Cli.csproj"
if (-not (Test-Path -LiteralPath $cliProjectPath -PathType Leaf)) {
    throw "Source snapshot did not contain the CLI project: $cliProjectPath"
}

$selfContainedValue = if ($SelfContained) { "true" } else { "false" }
$cliPublishFramework = "net8.0-windows10.0.19041.0"
$publishArguments = @(
    "publish",
    $projectPath,
    "--configuration", $Configuration,
    "--runtime", $RuntimeIdentifier,
    "--self-contained", $selfContainedValue,
    "--output", $publishRoot,
    "--artifacts-path", (Join-Path $buildRoot "dotnet-artifacts"),
    "--nologo",
    "-p:RestoreLockedMode=true",
    "-p:RestorePackagesWithLockFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-p:PublishReadyToRun=false"
)
$cliPublishArguments = @(
    "publish",
    $cliProjectPath,
    "--configuration", $Configuration,
    "--framework", $cliPublishFramework,
    "--runtime", $RuntimeIdentifier,
    "--self-contained", $selfContainedValue,
    "--output", $cliPublishRoot,
    "--artifacts-path", (Join-Path $buildRoot "dotnet-artifacts"),
    "--nologo",
    "-p:RestoreLockedMode=true",
    "-p:RestorePackagesWithLockFile=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-p:PublishReadyToRun=false"
)

$publishStartedAt = [DateTimeOffset]::Now
$previousConsoleOutputEncoding = [Console]::OutputEncoding
$previousPipelineOutputEncoding = $OutputEncoding
try {
    # Windows PowerShell 5.1 otherwise decodes redirected dotnet output with
    # the active OEM code page. That corrupts non-ASCII publish paths and
    # makes the closed-world verifier unable to match the success target.
    $nativeUtf8Encoding = [System.Text.UTF8Encoding]::new($false)
    [Console]::OutputEncoding = $nativeUtf8Encoding
    $OutputEncoding = $nativeUtf8Encoding
    $dotnetOutput = @(& dotnet @publishArguments 2>&1)
    $dotnetExitCode = $LASTEXITCODE
    $cliDotnetOutput = @()
    $cliDotnetExitCode = -1
    if ($dotnetExitCode -eq 0) {
        $cliDotnetOutput = @(& dotnet @cliPublishArguments 2>&1)
        $cliDotnetExitCode = $LASTEXITCODE
    }
}
finally {
    [Console]::OutputEncoding = $previousConsoleOutputEncoding
    $OutputEncoding = $previousPipelineOutputEncoding
}
$dotnetOutputLines = @($dotnetOutput | ForEach-Object { $_.ToString() })
$cliDotnetOutputLines = @($cliDotnetOutput | ForEach-Object { $_.ToString() })
foreach ($outputLine in $dotnetOutputLines) {
    Write-Host $outputLine
}
foreach ($outputLine in $cliDotnetOutputLines) {
    Write-Host $outputLine
}
$publishFinishedAt = [DateTimeOffset]::Now
$publishCommand = "dotnet " + ($publishArguments -join " ")
$cliPublishCommand = "dotnet " + ($cliPublishArguments -join " ")
[System.IO.File]::WriteAllLines(
    $publishLogPath,
    @(
        "schema=TokenScope.PortablePublishLog.v2",
        "started_at=$($publishStartedAt.ToString("O"))",
        "source_project=$projectPath",
        "cli_source_project=$cliProjectPath",
        "output=$publishRoot",
        "cli_output=$cliPublishRoot",
        "configuration=$Configuration",
        "runtime_identifier=$RuntimeIdentifier",
        "cli_target_framework=$cliPublishFramework",
        "self_contained=$selfContainedValue",
        "restore_locked=true",
        "command=$publishCommand",
        "cli_command=$cliPublishCommand",
        "exit_code=$dotnetExitCode",
        "cli_exit_code=$cliDotnetExitCode",
        "finished_at=$($publishFinishedAt.ToString("O"))",
        "output_begin"
    ) + @("app_output_begin") + $dotnetOutputLines +
        @("app_output_end", "cli_output_begin") + $cliDotnetOutputLines +
        @("cli_output_end", "output_end"),
    [System.Text.UTF8Encoding]::new($false))
Assert-SourceSnapshotClosedWorld `
    -Root $sourceSnapshotRoot `
    -ExpectedHashByPath $sourceManifestHashByPath
$sourceManifestInfoAfterPublish = Get-Item -LiteralPath $sourceManifestPath -Force -ErrorAction Stop
$sourceManifestHashAfterPublish = (
    Get-FileHash -LiteralPath $sourceManifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if ($sourceManifestInfoAfterPublish.Length -ne $sourceManifestInfoBeforePublish.Length -or
    $sourceManifestHashAfterPublish -ne $sourceManifestHashBeforePublish) {
    throw "Source manifest changed during dotnet publish."
}
if ($dotnetExitCode -ne 0) {
    throw "dotnet publish failed with exit code $dotnetExitCode"
}
if ($cliDotnetExitCode -ne 0) {
    throw "dotnet CLI publish failed with exit code $cliDotnetExitCode"
}

if ((Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $sbomSha256) {
    throw "Release SBOM evidence changed during dotnet publish."
}
$cliMerge = Merge-ClosedWorldFileTree `
    -SourceRoot $cliPublishRoot `
    -DestinationRoot $publishRoot
$cliRequiredFiles = [ordered]@{
    executable = "TokenScope.Cli.exe"
    managedAssembly = "TokenScope.Cli.dll"
    dependencyManifest = "TokenScope.Cli.deps.json"
    runtimeConfig = "TokenScope.Cli.runtimeconfig.json"
}
$cliFileEvidence = [ordered]@{}
foreach ($cliFileRole in $cliRequiredFiles.Keys) {
    $cliFileName = $cliRequiredFiles[$cliFileRole]
    $cliFilePath = Join-Path $publishRoot $cliFileName
    if (-not (Test-Path -LiteralPath $cliFilePath -PathType Leaf)) {
        throw "Merged portable payload is missing required CLI file: $cliFileName"
    }
    $cliFileEvidence[$cliFileRole] = [ordered]@{
        fileName = $cliFileName
        sha256 = (Get-FileHash `
            -LiteralPath $cliFilePath `
            -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$firstPartyBinaryManifestPath = Join-Path `
    $publishRoot `
    "FIRST-PARTY-BINARIES.json"
$firstPartyBinaryManifest = New-FirstPartyBinaryManifest `
    -PublishRoot $publishRoot `
    -OutputPath $firstPartyBinaryManifestPath `
    -SourceRevision $sourceRevision
$publishedThirdPartyNoticesPath = Join-Path `
    $publishRoot `
    "THIRD-PARTY-NOTICES.md"
if ($SelfContained) {
    & $sourceThirdPartyNoticesGeneratorPath `
        -OutputPath $publishedThirdPartyNoticesPath `
        -PublishRoot $publishRoot `
        -RepositoryRoot $sourceSnapshotRoot `
        -FirstPartyManifestPath $firstPartyBinaryManifestPath `
        -SourceManifestPath $sourceManifestPath `
        -SelfContained | Out-Null
}
else {
    & $sourceThirdPartyNoticesGeneratorPath `
        -OutputPath $publishedThirdPartyNoticesPath `
        -PublishRoot $publishRoot `
        -RepositoryRoot $sourceSnapshotRoot `
        -FirstPartyManifestPath $firstPartyBinaryManifestPath `
        -SourceManifestPath $sourceManifestPath | Out-Null
}
if (-not (Test-Path -LiteralPath $publishedThirdPartyNoticesPath -PathType Leaf) -or
    (Get-Item -LiteralPath $publishedThirdPartyNoticesPath).Length -le 0) {
    throw "Generated third-party notices are missing or empty."
}
$thirdPartyNoticesSha256 = (Get-FileHash `
    -LiteralPath $publishedThirdPartyNoticesPath `
    -Algorithm SHA256).Hash.ToLowerInvariant()
$provenance["thirdPartyNotices"] = [ordered]@{
    contract = "tokenscope.third_party_notices/v1"
    fileName = "THIRD-PARTY-NOTICES.md"
    sha256 = $thirdPartyNoticesSha256
    publishInventoryIncluded = $true
    selfContainedRuntimeIncluded = [bool]$SelfContained
}
$provenance["firstPartyBinaryManifest"] = [ordered]@{
    contract = "tokenscope.first_party_binary_inventory/v1"
    fileName = "FIRST-PARTY-BINARIES.json"
    sha256 = $firstPartyBinaryManifest.Sha256
    entries = $firstPartyBinaryManifest.Entries
}
$provenance["cli"] = [ordered]@{
    project = "src/TokenScope.Cli/TokenScope.Cli.csproj"
    sourceFiles = $cliMerge.SourceFiles
    addedFiles = $cliMerge.AddedFiles
    identicalSharedFiles = $cliMerge.IdenticalSharedFiles
    files = $cliFileEvidence
}
[IO.File]::WriteAllText(
    $provenancePath,
    ($provenance | ConvertTo-Json -Depth 8),
    [Text.UTF8Encoding]::new($false))
$provenanceSha256 = (Get-FileHash `
    -LiteralPath $provenancePath `
    -Algorithm SHA256).Hash.ToLowerInvariant()
Copy-Item -LiteralPath $launcherPath -Destination (Join-Path $publishRoot "START_TOKENSCOPE.cmd")
$readmeTemplate = [System.IO.File]::ReadAllText(
    $readmePath,
    [System.Text.Encoding]::UTF8)
$runtimeRequirementPlaceholder = "{{PACKAGE_RUNTIME_REQUIREMENT}}"
if (-not $readmeTemplate.Contains($runtimeRequirementPlaceholder)) {
    throw "Portable README is missing its runtime-mode placeholder."
}
$runtimeRequirement = if ($SelfContained) {
    "self-contained (.NET 8 x64 runtime included; no separate Desktop Runtime installation required)."
}
else {
    "framework-dependent (Microsoft .NET 8 Desktop Runtime x64 required)."
}
$publishedReadme = $readmeTemplate.Replace(
    $runtimeRequirementPlaceholder,
    $runtimeRequirement)
[System.IO.File]::WriteAllText(
    (Join-Path $publishRoot "README.txt"),
    $publishedReadme,
    [System.Text.UTF8Encoding]::new($false))
foreach ($evidenceAsset in @(
        [pscustomobject]@{ source = $sourceSnapshotLicensePath; destination = "LICENSE" },
        [pscustomobject]@{ source = $sourceManifestPath; destination = "SOURCE-SHA256SUMS.txt" },
        [pscustomobject]@{ source = $sbomPath; destination = "$ReleaseName.sbom.cdx.json" },
        [pscustomobject]@{ source = $provenancePath; destination = "$ReleaseName.provenance.json" })) {
    Copy-Item -LiteralPath $evidenceAsset.source -Destination (
        Join-Path $publishRoot $evidenceAsset.destination)
}
Assert-NoReparsePointInTree -Path $publishRoot

$filesToHash = Get-ChildItem -LiteralPath $publishRoot -File -Recurse |
    Where-Object { $_.FullName -ne $manifestPath } |
    Sort-Object FullName

$manifestLines = foreach ($file in $filesToHash) {
    $relative = $file.FullName.Substring($publishRoot.Length).TrimStart('\').Replace('\', '/')
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $relative"
}
[System.IO.File]::WriteAllLines(
    $manifestPath,
    $manifestLines,
    [System.Text.UTF8Encoding]::new($false))

Compress-Archive -LiteralPath $publishRoot -DestinationPath $archivePath -CompressionLevel Optimal

$publishedFiles = Get-ChildItem -LiteralPath $publishRoot -File -Recurse
$publishedBytes = ($publishedFiles | Measure-Object -Property Length -Sum).Sum
$archiveInfo = Get-Item -LiteralPath $archivePath
$archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllLines(
    $archiveHashPath,
    @("$archiveHash  $ReleaseName.zip"),
    [System.Text.UTF8Encoding]::new($false))

Assert-SourceSnapshotClosedWorld `
    -Root $sourceSnapshotRoot `
    -ExpectedHashByPath $sourceManifestHashByPath
[void](Assert-NoReparsePointInPath -Path $sourceManifestPath)
$sourceManifestInfoFinal = Get-Item -LiteralPath $sourceManifestPath -Force -ErrorAction Stop
$sourceManifestHashFinal = (
    Get-FileHash -LiteralPath $sourceManifestPath -Algorithm SHA256
).Hash.ToLowerInvariant()
if ($sourceManifestInfoFinal.Length -ne $sourceManifestInfoBeforePublish.Length -or
    $sourceManifestHashFinal -ne $sourceManifestHashBeforePublish) {
    throw "Source manifest changed while assembling release artifacts."
}
if ((Get-FileHash -LiteralPath $sbomPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $sbomSha256 -or
    (Get-FileHash -LiteralPath $provenancePath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $provenanceSha256 -or
    (Get-FileHash -LiteralPath $firstPartyBinaryManifestPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne
        $firstPartyBinaryManifest.Sha256 -or
    (Get-FileHash -LiteralPath $publishedThirdPartyNoticesPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne
        $thirdPartyNoticesSha256) {
    throw "Release provenance evidence changed while assembling release artifacts."
}

[pscustomobject]@{
    SourceProject = $sourceProjectPath
    SnapshotProject = $projectPath
    CliSourceProject = $cliSourceProjectPath
    CliSnapshotProject = $cliProjectPath
    CliPublishDirectory = $cliPublishRoot
    CliPublishedFiles = $cliMerge.SourceFiles
    CliAddedFiles = $cliMerge.AddedFiles
    CliIdenticalSharedFiles = $cliMerge.IdenticalSharedFiles
    PublishDirectory = $publishRoot
    PublishedFiles = $publishedFiles.Count
    PublishedBytes = $publishedBytes
    Archive = $archivePath
    ArchiveBytes = $archiveInfo.Length
    ArchiveSha256 = $archiveHash
    ArchiveSha256File = $archiveHashPath
    SourceSha256Manifest = $sourceManifestPath
    Sbom = $sbomPath
    SbomSha256 = $sbomSha256
    Provenance = $provenancePath
    ProvenanceSha256 = $provenanceSha256
    SourceRevision = $sourceRevision
    SourceTreeState = $sourceTreeState
    PublishLog = $publishLogPath
    SelfContained = [bool]$SelfContained
    RuntimeIdentifier = $RuntimeIdentifier
} | Format-List
}
finally {
    if ($packagingMutexAcquired -and $null -ne $packagingMutex) {
        $packagingMutex.ReleaseMutex()
    }
    if ($null -ne $packagingMutex) {
        $packagingMutex.Dispose()
    }
}
