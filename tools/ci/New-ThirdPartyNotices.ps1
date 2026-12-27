[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [AllowEmptyString()]
    [string]$PublishRoot = "",

    [AllowEmptyString()]
    [string]$FirstPartyManifestPath = "",

    [AllowEmptyString()]
    [string]$SourceManifestPath = "",

    [switch]$SelfContained,

    [Parameter(DontShow = $true)]
    [AllowEmptyString()]
    [string]$RepositoryRoot = "",

    [Parameter(DontShow = $true)]
    [AllowEmptyString()]
    [string]$NuGetPackagesRoot = "",

    [Parameter(DontShow = $true)]
    [AllowEmptyString()]
    [string]$WindowsSdkNuGetPackagesRoot = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-Sha256Hex {
    param([Parameter(Mandatory = $true)][string]$Path)

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-Sha512Base64 {
    param([Parameter(Mandatory = $true)][string]$Path)

    $stream = [IO.File]::OpenRead($Path)
    $hasher = [Security.Cryptography.SHA512]::Create()
    try {
        return [Convert]::ToBase64String($hasher.ComputeHash($stream))
    }
    finally {
        $hasher.Dispose()
        $stream.Dispose()
    }
}

function Get-StreamSha256Hex {
    param([Parameter(Mandatory = $true)][IO.Stream]$Stream)

    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($hasher.ComputeHash($Stream)).Replace("-", "").ToLowerInvariant()
    }
    finally {
        $hasher.Dispose()
    }
}

function Initialize-NuGetPackaging {
    param([Parameter(Mandatory = $true)][string]$Root)

    $globalJsonPath = Join-Path $Root "global.json"
    if (-not (Test-Path -LiteralPath $globalJsonPath -PathType Leaf)) {
        throw "Pinned global.json is required to recompute NuGet package content hashes."
    }
    $globalJson = Get-Content -LiteralPath $globalJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $sdkVersion = ([string]$globalJson.sdk.version).Trim()
    if ([string]::IsNullOrWhiteSpace($sdkVersion)) {
        throw "global.json does not pin an SDK version."
    }
    $dotnetRoot = Split-Path (Get-Command dotnet -ErrorAction Stop).Source
    $nugetToolRoot = Join-Path $dotnetRoot ("sdk\" + $sdkVersion + "\Sdks\Microsoft.NET.Sdk\tools\net472")
    foreach ($assemblyName in @("NuGet.Common.dll", "NuGet.Frameworks.dll", "NuGet.Versioning.dll", "NuGet.Packaging.dll")) {
        $assemblyPath = Join-Path $nugetToolRoot $assemblyName
        if (-not (Test-Path -LiteralPath $assemblyPath -PathType Leaf)) {
            throw "Pinned SDK is missing its NuGet content-hash implementation: $assemblyName"
        }
        $alreadyLoaded = @([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object {
                -not [string]::IsNullOrWhiteSpace($_.Location) -and
                $_.Location.Equals($assemblyPath, [StringComparison]::OrdinalIgnoreCase)
            }).Count -gt 0
        if (-not $alreadyLoaded) {
            Add-Type -Path $assemblyPath
        }
    }
}

function Get-NuGetContentHash {
    param([Parameter(Mandatory = $true)][string]$NupkgPath)

    $reader = [NuGet.Packaging.PackageArchiveReader]::new($NupkgPath)
    try {
        $fallback = [Func[string]]{ Get-Sha512Base64 -Path $NupkgPath }
        return $reader.GetContentHash([Threading.CancellationToken]::None, $fallback)
    }
    finally {
        $reader.Dispose()
    }
}

function Get-RepositoryRelativePath {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Path
    )

    $resolvedRoot = [IO.Path]::GetFullPath($Root).TrimEnd("\")
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    if (-not $resolvedPath.StartsWith(
            $resolvedRoot + "\",
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path is outside the repository root: $resolvedPath"
    }
    return $resolvedPath.Substring($resolvedRoot.Length).TrimStart("\").Replace("\", "/")
}

function Get-RelativePath {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Path
    )

    $resolvedRoot = [IO.Path]::GetFullPath($Root).TrimEnd("\")
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    if (-not $resolvedPath.StartsWith(
            $resolvedRoot + "\",
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path is outside its expected root: $resolvedPath"
    }
    return $resolvedPath.Substring($resolvedRoot.Length).TrimStart("\").Replace("\", "/")
}

function Normalize-Text {
    param([AllowEmptyString()][string]$Text)

    if ($null -eq $Text) {
        return ""
    }
    return $Text.Replace("`r`n", "`n").Replace("`r", "`n").TrimEnd("`n")
}

function Get-ArchiveEntrySha256Hex {
    param([Parameter(Mandatory = $true)]$Entry)

    $stream = $Entry.Open()
    try {
        return Get-StreamSha256Hex -Stream $stream
    }
    finally {
        $stream.Dispose()
    }
}

function Get-XmlChildText {
    param(
        [Parameter(Mandatory = $true)]$Parent,
        [Parameter(Mandatory = $true)][string]$LocalName
    )

    $node = $Parent.SelectSingleNode("*[local-name()='$LocalName']")
    if ($null -eq $node) {
        return ""
    }
    return [string]$node.InnerText
}

function Get-TrackedLockFiles {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [AllowEmptyString()][string]$ManifestPath
    )

    $expectedHashes = @{}
    if (-not [string]::IsNullOrWhiteSpace($ManifestPath)) {
        $resolvedManifestPath = [IO.Path]::GetFullPath($ManifestPath)
        if (-not (Test-Path -LiteralPath $resolvedManifestPath -PathType Leaf)) {
            throw "Source closed-world manifest does not exist."
        }
        $manifestPaths = New-Object "Collections.Generic.List[string]"
        foreach ($line in @(Get-Content -LiteralPath $resolvedManifestPath -Encoding UTF8)) {
            if ($line -notmatch '^([0-9a-fA-F]{64})  (.+)$') {
                throw "Source closed-world manifest has a malformed entry."
            }
            $relativePath = $Matches[2].Replace("\", "/")
            if ([IO.Path]::IsPathRooted($relativePath) -or
                $relativePath.Split('/') -contains "..") {
                throw "Source closed-world manifest contains an unsafe path."
            }
            $key = $relativePath.ToLowerInvariant()
            if ($expectedHashes.ContainsKey($key)) {
                throw "Source closed-world manifest repeats a case-insensitive path: $relativePath"
            }
            $expectedHashes[$key] = $Matches[1].ToLowerInvariant()
            if ($relativePath.EndsWith("/packages.lock.json", [StringComparison]::OrdinalIgnoreCase)) {
                [void]$manifestPaths.Add($relativePath.Replace("/", "\"))
            }
        }
        $relativePaths = @($manifestPaths | Sort-Object)
    }
    else {
        $lines = @(& git -C $Root ls-files -- 2>$null)
        if ($LASTEXITCODE -ne 0) {
            throw "Unable to enumerate tracked lock files with git; source snapshots must provide -SourceManifestPath."
        }
        $relativePaths = @(
            $lines |
                Where-Object { $_.Replace("\", "/").EndsWith("/packages.lock.json", [StringComparison]::OrdinalIgnoreCase) } |
                ForEach-Object { $_.Replace("/", "\") } |
                Sort-Object
        )
    }
    if ($relativePaths.Count -eq 0) {
        throw "No tracked packages.lock.json files were found."
    }
    return @($relativePaths | ForEach-Object {
        $path = [IO.Path]::GetFullPath((Join-Path $Root $_))
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Tracked lock file is missing from the working tree: $_"
        }
        if ($expectedHashes.Count -gt 0) {
            $manifestKey = $_.Replace("\", "/").ToLowerInvariant()
            if ((Get-Sha256Hex -Path $path) -ne $expectedHashes[$manifestKey]) {
                throw "Tracked lock file does not match the source closed-world manifest: $_"
            }
        }
        Get-Item -LiteralPath $path
    })
}

function Get-ResolvedPackages {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][object[]]$LockFiles
    )

    $packages = [ordered]@{}
    $lockRecords = New-Object "Collections.Generic.List[object]"
    foreach ($lockFile in $LockFiles) {
        $relative = Get-RepositoryRelativePath -Root $Root -Path $lockFile.FullName
        $document = Get-Content -LiteralPath $lockFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -eq $document.version -or $null -eq $document.dependencies) {
            throw "Lock file is malformed: $relative"
        }
        [void]$lockRecords.Add([pscustomobject][ordered]@{
            path = $relative
            sha256 = Get-Sha256Hex -Path $lockFile.FullName
            schemaVersion = [string]$document.version
        })
        foreach ($framework in $document.dependencies.PSObject.Properties) {
            foreach ($packageProperty in $framework.Value.PSObject.Properties) {
                $record = $packageProperty.Value
                $type = [string]$record.type
                $resolvedProperty = $record.PSObject.Properties["resolved"]
                if ([string]::Equals($type, "Project", [StringComparison]::OrdinalIgnoreCase)) {
                    if ($null -ne $resolvedProperty) {
                        throw "Project reference masquerades as a resolved package: $relative::$($packageProperty.Name)"
                    }
                    continue
                }
                if ($null -eq $resolvedProperty -or [string]::IsNullOrWhiteSpace([string]$resolvedProperty.Value)) {
                    throw "External package is missing a resolved version: $relative::$($packageProperty.Name)"
                }
                $contentHashProperty = $record.PSObject.Properties["contentHash"]
                if ($null -eq $contentHashProperty -or
                    [string]::IsNullOrWhiteSpace([string]$contentHashProperty.Value)) {
                    throw "Resolved package is missing contentHash: $relative::$($packageProperty.Name)"
                }
                $name = $packageProperty.Name
                $version = [string]$resolvedProperty.Value
                $contentHash = [string]$contentHashProperty.Value
                try {
                    $contentHashBytes = [Convert]::FromBase64String($contentHash)
                }
                catch {
                    throw "Resolved package contentHash is not base64: $relative::$($packageProperty.Name)"
                }
                if ($contentHashBytes.Length -ne 64) {
                    throw "Resolved package contentHash is not SHA-512 sized: $relative::$($packageProperty.Name)"
                }
                $key = $name.ToLowerInvariant() + "@" + $version.ToLowerInvariant()
                if (-not $packages.Contains($key)) {
                    $packages[$key] = [pscustomobject][ordered]@{
                        name = $name
                        version = $version
                        contentHash = $contentHash
                        lockFiles = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
                    }
                }
                $package = $packages[$key]
                if (-not $package.contentHash.Equals($contentHash, [StringComparison]::Ordinal)) {
                    throw "Package has conflicting lock contentHash values: $key"
                }
                [void]$package.lockFiles.Add($relative)
            }
        }
    }
    return [pscustomobject][ordered]@{
        packages = @($packages.Values | Sort-Object name, version)
        locks = @($lockRecords | Sort-Object path)
    }
}

function Get-NuGetRoot {
    param([AllowEmptyString()][string]$Override)

    if (-not [string]::IsNullOrWhiteSpace($Override)) {
        $root = [IO.Path]::GetFullPath($Override)
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        $root = [IO.Path]::GetFullPath($env:NUGET_PACKAGES)
    }
    else {
        $line = [string](& dotnet nuget locals global-packages --list)
        if ($LASTEXITCODE -ne 0 -or $line -notmatch '^global-packages:\s*(.+)$') {
            throw "Unable to locate the NuGet global-packages cache."
        }
        $root = [IO.Path]::GetFullPath($Matches[1].Trim())
    }
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "NuGet global-packages cache does not exist."
    }
    return $root
}

function Get-PackageEvidence {
    param(
        [Parameter(Mandatory = $true)]$Package,
        [Parameter(Mandatory = $true)][string]$CacheRoot,
        [bool]$AllowVerifiedLicenseUrlOnly = $false
    )

    $idLower = $Package.name.ToLowerInvariant()
    $versionLower = $Package.version.ToLowerInvariant()
    $packageRoot = Join-Path (Join-Path $CacheRoot $idLower) $versionLower
    if (-not (Test-Path -LiteralPath $packageRoot -PathType Container)) {
        throw "Resolved package is absent from the local NuGet cache: $($Package.name)@$($Package.version)"
    }
    $nupkgPath = Join-Path $packageRoot ($idLower + "." + $versionLower + ".nupkg")
    $sidecarPath = $nupkgPath + ".sha512"
    $metadataPath = Join-Path $packageRoot ".nupkg.metadata"
    if (-not (Test-Path -LiteralPath $nupkgPath -PathType Leaf) -or
        -not (Test-Path -LiteralPath $sidecarPath -PathType Leaf) -or
        -not (Test-Path -LiteralPath $metadataPath -PathType Leaf)) {
        throw "NuGet cache is missing nupkg, SHA-512 sidecar, or restore metadata: $($Package.name)@$($Package.version)"
    }
    $actualSha512 = Get-Sha512Base64 -Path $nupkgPath
    $sidecarSha512 = (Get-Content -LiteralPath $sidecarPath -Raw -Encoding UTF8).Trim()
    $restoreMetadata = Get-Content -LiteralPath $metadataPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $restoreContentHashProperty = $restoreMetadata.PSObject.Properties["contentHash"]
    $computedContentHash = Get-NuGetContentHash -NupkgPath $nupkgPath
    # NuGet uses two distinct hashes for repository-signed packages. The lock
    # contentHash is restore metadata and must match .nupkg.metadata. The SHA-512
    # of the actual (possibly repository-signed) archive must independently
    # match .nupkg.sha512. They are deliberately not compared to each other.
    if ($null -eq $restoreContentHashProperty -or
        -not ([string]$restoreContentHashProperty.Value).Equals($Package.contentHash, [StringComparison]::Ordinal)) {
        throw "NuGet lock contentHash does not match restore metadata: $($Package.name)@$($Package.version)"
    }
    if (-not $computedContentHash.Equals($Package.contentHash, [StringComparison]::Ordinal)) {
        throw "Verified nupkg content hash does not match the tracked lock contentHash: $($Package.name)@$($Package.version)"
    }
    if (-not $actualSha512.Equals($sidecarSha512, [StringComparison]::Ordinal)) {
        throw "NuGet archive bytes do not match the SHA-512 sidecar: $($Package.name)@$($Package.version)"
    }

    $localNuspecs = @(Get-ChildItem -LiteralPath $packageRoot -File -Filter *.nuspec)
    if ($localNuspecs.Count -ne 1) {
        throw "NuGet cache must contain exactly one root nuspec: $($Package.name)@$($Package.version)"
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($nupkgPath)
    try {
        $archiveNuspecs = @($archive.Entries | Where-Object {
            -not $_.FullName.Contains("/") -and $_.FullName.EndsWith(".nuspec", [StringComparison]::OrdinalIgnoreCase)
        })
        if ($archiveNuspecs.Count -ne 1) {
            throw "nupkg must contain exactly one root nuspec: $($Package.name)@$($Package.version)"
        }
        $localNuspecHash = Get-Sha256Hex -Path $localNuspecs[0].FullName
        $archiveNuspecHash = Get-ArchiveEntrySha256Hex -Entry $archiveNuspecs[0]
        if ($localNuspecHash -ne $archiveNuspecHash) {
            throw "Extracted nuspec differs from the verified nupkg: $($Package.name)@$($Package.version)"
        }

        [xml]$nuspec = Get-Content -LiteralPath $localNuspecs[0].FullName -Raw -Encoding UTF8
        $metadata = $nuspec.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
        if ($null -eq $metadata) {
            throw "nuspec metadata is missing: $($Package.name)@$($Package.version)"
        }
        $nuspecId = Get-XmlChildText -Parent $metadata -LocalName "id"
        $nuspecVersion = Get-XmlChildText -Parent $metadata -LocalName "version"
        if (-not $nuspecId.Equals($Package.name, [StringComparison]::OrdinalIgnoreCase) -or
            -not $nuspecVersion.Equals($Package.version, [StringComparison]::OrdinalIgnoreCase)) {
            throw "nuspec identity does not match the lock graph: $($Package.name)@$($Package.version)"
        }

        $licenseNode = $metadata.SelectSingleNode("*[local-name()='license']")
        $licenseUrl = (Get-XmlChildText -Parent $metadata -LocalName "licenseUrl").Trim()
        $licenseKind = ""
        $licenseValue = ""
        if ($null -ne $licenseNode) {
            $licenseKind = ([string]$licenseNode.GetAttribute("type")).Trim().ToLowerInvariant()
            $licenseValue = ([string]$licenseNode.InnerText).Trim()
            if ($licenseKind -notin @("expression", "file") -or [string]::IsNullOrWhiteSpace($licenseValue)) {
                throw "nuspec has an unsupported or empty license declaration: $($Package.name)@$($Package.version)"
            }
        }
        elseif (-not [string]::IsNullOrWhiteSpace($licenseUrl)) {
            $licenseKind = "url"
            $licenseValue = $licenseUrl
        }
        else {
            throw "nuspec has no license expression, file, or URL: $($Package.name)@$($Package.version)"
        }

        $legalRelativePaths = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
        foreach ($file in @(Get-ChildItem -LiteralPath $packageRoot -File -Recurse)) {
            if ($file.Name -match '^(?i)(LICENSE|LICENCE|COPYING)(\..*)?$' -or
                $file.Name -match '^(?i)(NOTICE|THIRD[-_. ]PARTY[-_. ]NOTICES?)(\..*)?$') {
                [void]$legalRelativePaths.Add((Get-RelativePath -Root $packageRoot -Path $file.FullName))
            }
        }
        if ($licenseKind -eq "file") {
            $licenseRelative = $licenseValue.Replace("\", "/").TrimStart("/")
            $licenseFullPath = Join-Path $packageRoot $licenseRelative.Replace("/", "\")
            if (-not (Test-Path -LiteralPath $licenseFullPath -PathType Leaf)) {
                throw "nuspec license file is absent from the local package: $($Package.name)@$($Package.version)::$licenseRelative"
            }
            [void]$legalRelativePaths.Add($licenseRelative)
        }
        if ($legalRelativePaths.Count -eq 0 -and $licenseKind -ne "expression" -and
            -not ($AllowVerifiedLicenseUrlOnly -and $licenseKind -eq "url")) {
            throw "Legacy or file-based license has no embedded legal text: $($Package.name)@$($Package.version)"
        }

        $archiveByPath = @{}
        foreach ($entry in $archive.Entries) {
            $archiveByPath[$entry.FullName.Replace("\", "/")] = $entry
        }
        $legalFiles = New-Object "Collections.Generic.List[object]"
        foreach ($relativePath in @($legalRelativePaths | Sort-Object)) {
            if (-not $archiveByPath.ContainsKey($relativePath)) {
                throw "Extracted legal file is absent from the verified nupkg: $($Package.name)@$($Package.version)::$relativePath"
            }
            $fullPath = Join-Path $packageRoot $relativePath.Replace("/", "\")
            $localHash = Get-Sha256Hex -Path $fullPath
            $archiveHash = Get-ArchiveEntrySha256Hex -Entry $archiveByPath[$relativePath]
            if ($localHash -ne $archiveHash) {
                throw "Extracted legal file differs from the verified nupkg: $($Package.name)@$($Package.version)::$relativePath"
            }
            $text = Normalize-Text -Text ([IO.File]::ReadAllText($fullPath))
            if ([string]::IsNullOrWhiteSpace($text)) {
                throw "Package legal file is empty: $($Package.name)@$($Package.version)::$relativePath"
            }
            [void]$legalFiles.Add([pscustomobject][ordered]@{
                path = $relativePath
                sha256 = $localHash
                text = $text
            })
        }

        $repositoryNode = $metadata.SelectSingleNode("*[local-name()='repository']")
        $repositoryUrl = ""
        if ($null -ne $repositoryNode) {
            $repositoryUrl = ([string]$repositoryNode.GetAttribute("url")).Trim()
        }
        $binaryFiles = New-Object "Collections.Generic.List[object]"
        foreach ($binaryFile in @(Get-ChildItem -LiteralPath $packageRoot -File -Recurse | Where-Object {
                    $_.Extension.ToLowerInvariant() -in @(".dll", ".exe", ".so", ".dylib", ".a", ".wasm", ".node")
                })) {
            $binaryRelativePath = Get-RelativePath -Root $packageRoot -Path $binaryFile.FullName
            if (-not $archiveByPath.ContainsKey($binaryRelativePath)) {
                throw "Extracted package binary is absent from the verified nupkg: $($Package.name)@$($Package.version)::$binaryRelativePath"
            }
            $binaryHash = Get-Sha256Hex -Path $binaryFile.FullName
            $archiveBinaryHash = Get-ArchiveEntrySha256Hex -Entry $archiveByPath[$binaryRelativePath]
            if ($binaryHash -ne $archiveBinaryHash) {
                throw "Extracted package binary differs from the verified nupkg: $($Package.name)@$($Package.version)::$binaryRelativePath"
            }
            [void]$binaryFiles.Add([pscustomobject][ordered]@{
                path = $binaryRelativePath
                sha256 = $binaryHash
            })
        }
        $nativeFiles = @(
            $binaryFiles |
                Where-Object {
                    $_.path -match '^runtimes/' -and
                    [IO.Path]::GetExtension($_.path).ToLowerInvariant() -in @(".dll", ".so", ".dylib", ".a", ".wasm")
                } |
                ForEach-Object { $_.path } |
                Sort-Object
        )
        return [pscustomobject][ordered]@{
            package = $Package
            packageRoot = $packageRoot
            nupkgSha512 = $actualSha512
            nupkgSha256 = Get-Sha256Hex -Path $nupkgPath
            computedContentHash = $computedContentHash
            requiresSignatureVerification = -not $actualSha512.Equals($computedContentHash, [StringComparison]::Ordinal)
            nupkgPath = $nupkgPath
            licenseKind = $licenseKind
            licenseValue = $licenseValue
            licenseUrl = $licenseUrl
            authors = (Get-XmlChildText -Parent $metadata -LocalName "authors").Trim()
            owners = (Get-XmlChildText -Parent $metadata -LocalName "owners").Trim()
            copyright = (Get-XmlChildText -Parent $metadata -LocalName "copyright").Trim()
            legalFiles = $legalFiles.ToArray()
            repositoryUrl = $repositoryUrl
            description = (Get-XmlChildText -Parent $metadata -LocalName "description").Trim()
            nativeFiles = $nativeFiles
            binaryFiles = $binaryFiles.ToArray()
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Get-WindowsSdkTargetingPackEvidence {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$CacheRoot
    )

    $globalJson = Get-Content -LiteralPath (Join-Path $Root "global.json") -Raw -Encoding UTF8 | ConvertFrom-Json
    $sdkVersion = ([string]$globalJson.sdk.version).Trim()
    $dotnetRoot = Split-Path (Get-Command dotnet -ErrorAction Stop).Source
    $bundledVersionsPath = Join-Path $dotnetRoot ("sdk\" + $sdkVersion + "\Microsoft.NETCoreSdk.BundledVersions.props")
    if (-not (Test-Path -LiteralPath $bundledVersionsPath -PathType Leaf)) {
        throw "Pinned SDK Windows targeting-pack version table is missing."
    }

    $targetVersions = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
    foreach ($projectFile in @(Get-ChildItem -LiteralPath (Join-Path $Root "src") -File -Recurse -Filter *.csproj)) {
        [xml]$project = Get-Content -LiteralPath $projectFile.FullName -Raw -Encoding UTF8
        foreach ($frameworkNode in @($project.SelectNodes("//*[local-name()='TargetFramework' or local-name()='TargetFrameworks']"))) {
            foreach ($framework in ([string]$frameworkNode.InnerText).Split(';')) {
                if ($framework.Trim() -match '^net8\.0-windows(?<version>[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+)$') {
                    [void]$targetVersions.Add($Matches.version)
                }
            }
        }
    }
    if ($targetVersions.Count -ne 1) {
        throw "TokenScope release notice requires exactly one pinned Windows target platform version."
    }
    $targetVersion = @($targetVersions)[0]
    [xml]$bundledVersions = Get-Content -LiteralPath $bundledVersionsPath -Raw -Encoding UTF8
    $targetNodes = @($bundledVersions.SelectNodes("//*[local-name()='WindowsSdkSupportedTargetPlatformVersion']") |
        Where-Object {
            ([string]$_.GetAttribute("Include")).Equals($targetVersion, [StringComparison]::OrdinalIgnoreCase) -and
            ([string]$_.GetAttribute("MinimumNETVersion")).Equals("8.0", [StringComparison]::OrdinalIgnoreCase)
        })
    if ($targetNodes.Count -ne 1) {
        throw "Pinned SDK does not declare exactly one Windows SDK targeting pack for $targetVersion and .NET 8."
    }
    $targetingPackVersion = ([string]$targetNodes[0].GetAttribute("WindowsSdkPackageVersion")).Trim()
    if ([string]::IsNullOrWhiteSpace($targetingPackVersion)) {
        throw "Pinned SDK Windows targeting-pack version is empty."
    }

    $packageRoot = Join-Path (Join-Path $CacheRoot "microsoft.windows.sdk.net.ref") $targetingPackVersion.ToLowerInvariant()
    $metadataPath = Join-Path $packageRoot ".nupkg.metadata"
    if (-not (Test-Path -LiteralPath $metadataPath -PathType Leaf)) {
        throw "Pinned Windows SDK targeting pack is absent from the local NuGet cache."
    }
    $metadata = Get-Content -LiteralPath $metadataPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $contentHash = ([string]$metadata.contentHash).Trim()
    if ([string]::IsNullOrWhiteSpace($contentHash)) {
        throw "Pinned Windows SDK targeting pack has no restore contentHash."
    }
    $lockSources = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
    $package = [pscustomobject][ordered]@{
        name = "Microsoft.Windows.SDK.NET.Ref"
        version = $targetingPackVersion
        contentHash = $contentHash
        lockFiles = $lockSources
    }
    $evidence = Get-PackageEvidence -Package $package -CacheRoot $CacheRoot -AllowVerifiedLicenseUrlOnly $true
    if ($evidence.licenseKind -ne "url" -or
        -not $evidence.licenseValue.Equals("https://aka.ms/WinSDKLicenseURL", [StringComparison]::OrdinalIgnoreCase)) {
        throw "Pinned Windows SDK targeting pack has unexpected license evidence."
    }
    if ([string]::IsNullOrWhiteSpace($evidence.copyright)) {
        throw "Pinned Windows SDK targeting pack has no copyright attribution."
    }
    $sdkNetBinaries = @($evidence.binaryFiles | Where-Object {
            $_.path.Equals("lib/net8.0/Microsoft.Windows.SDK.NET.dll", [StringComparison]::OrdinalIgnoreCase)
        })
    if ($sdkNetBinaries.Count -ne 1) {
        throw "Pinned Windows SDK targeting pack does not contain exactly one net8.0 Microsoft.Windows.SDK.NET.dll."
    }
    $provenanceLabel = "Windows SDK targeting pack Microsoft.Windows.SDK.NET.Ref@" +
        $targetingPackVersion + " (SDK " + $sdkVersion + "; target " + $targetVersion + ")"
    Add-Member -InputObject $evidence -MemberType NoteProperty -Name provenanceLabel -Value $provenanceLabel
    return [pscustomobject][ordered]@{
        sdkVersion = $sdkVersion
        targetPlatformVersion = $targetVersion
        targetingPackVersion = $targetingPackVersion
        bundledVersionsSha256 = Get-Sha256Hex -Path $bundledVersionsPath
        evidence = $evidence
        sdkNetDll = $sdkNetBinaries[0]
    }
}

function Get-MitText {
    param([Parameter(Mandatory = $true)][string]$Copyright)

    if ([string]::IsNullOrWhiteSpace($Copyright)) {
        throw "MIT attribution requires a non-empty package copyright notice."
    }
    $body = @'
MIT License

__PACKAGE_COPYRIGHT__

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
'@
    return $body.Replace("__PACKAGE_COPYRIGHT__", $Copyright.Trim())
}

function Add-BinaryHashIndex {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Index,
        [Parameter(Mandatory = $true)][string]$Hash,
        [Parameter(Mandatory = $true)][string]$Source
    )

    if (-not $Index.ContainsKey($Hash)) {
        $Index[$Hash] = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
    }
    [void]$Index[$Hash].Add($Source)
}

function Get-PackageBinaryIndex {
    param([Parameter(Mandatory = $true)][object[]]$Evidence)

    $index = @{}
    foreach ($item in $Evidence) {
        $sourceLabel = if ($null -ne $item.PSObject.Properties["provenanceLabel"] -and
            -not [string]::IsNullOrWhiteSpace([string]$item.provenanceLabel)) {
            [string]$item.provenanceLabel
        }
        else {
            "NuGet " + $item.package.name + "@" + $item.package.version
        }
        foreach ($file in $item.binaryFiles) {
            Add-BinaryHashIndex -Index $index -Hash $file.sha256 `
                -Source $sourceLabel
        }
    }
    return $index
}

function Test-IsManagedAssembly {
    param([Parameter(Mandatory = $true)][string]$Path)

    try {
        [void][Reflection.AssemblyName]::GetAssemblyName($Path)
        return $true
    }
    catch [BadImageFormatException] {
        return $false
    }
    catch [IO.FileLoadException] {
        return $true
    }
}

function Get-DotnetEvidence {
    param([Parameter(Mandatory = $true)][object[]]$PublishFiles)

    $dotnetCommand = Get-Command dotnet -ErrorAction Stop
    $dotnetRoot = Split-Path $dotnetCommand.Source
    $licensePath = Join-Path $dotnetRoot "LICENSE.txt"
    $noticePath = Join-Path $dotnetRoot "ThirdPartyNotices.txt"
    if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf) -or
        -not (Test-Path -LiteralPath $noticePath -PathType Leaf)) {
        throw "Self-contained provenance requires dotnet LICENSE.txt and ThirdPartyNotices.txt."
    }
    $wantedNames = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $PublishFiles) {
        [void]$wantedNames.Add($file.Name)
    }
    $index = @{}
    foreach ($candidate in @(Get-ChildItem -LiteralPath $dotnetRoot -File -Recurse | Where-Object {
                $wantedNames.Contains($_.Name)
            })) {
        Add-BinaryHashIndex -Index $index -Hash (Get-Sha256Hex -Path $candidate.FullName) -Source ".NET runtime"
    }
    return [pscustomobject][ordered]@{
        binaryIndex = $index
        licenseSha256 = Get-Sha256Hex -Path $licensePath
        licenseText = Normalize-Text -Text ([IO.File]::ReadAllText($licensePath))
        noticesSha256 = Get-Sha256Hex -Path $noticePath
        noticesText = Normalize-Text -Text ([IO.File]::ReadAllText($noticePath))
    }
}

function Get-FirstPartyManifest {
    param([AllowEmptyString()][string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return [pscustomobject][ordered]@{
            included = $false
            sha256 = ""
            entries = @{}
        }
    }
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    if (-not (Test-Path -LiteralPath $resolvedPath -PathType Leaf)) {
        throw "First-party binary inventory does not exist."
    }
    $document = Get-Content -LiteralPath $resolvedPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ([string]$document.contract -ne "tokenscope.first_party_binary_inventory/v1") {
        throw "First-party binary inventory has an unsupported contract."
    }
    $entriesProperty = $document.PSObject.Properties["entries"]
    if ($null -eq $entriesProperty) {
        throw "First-party binary inventory has no entries."
    }
    $allowedProjectsByPath = @{
        "tokenscope.exe" = "TokenScope.App"
        "tokenscope.dll" = "TokenScope.App"
        "tokenscope.core.dll" = "TokenScope.Core"
        "tokenscope.cli.exe" = "TokenScope.Cli"
        "tokenscope.cli.dll" = "TokenScope.Cli"
    }
    $entries = @{}
    foreach ($entry in @($entriesProperty.Value)) {
        $relativePathProperty = $entry.PSObject.Properties["relativePath"]
        $sha256Property = $entry.PSObject.Properties["sha256"]
        $projectProperty = $entry.PSObject.Properties["project"]
        if ($null -eq $relativePathProperty -or $null -eq $sha256Property -or $null -eq $projectProperty) {
            throw "First-party binary inventory entry is missing relativePath, sha256, or project."
        }
        $relativePath = ([string]$relativePathProperty.Value).Replace("\", "/").Trim()
        $sha256 = ([string]$sha256Property.Value).Trim().ToLowerInvariant()
        $project = ([string]$projectProperty.Value).Trim()
        $key = $relativePath.ToLowerInvariant()
        if ($relativePath.Contains("/") -or -not $allowedProjectsByPath.ContainsKey($key)) {
            throw "First-party binary inventory contains a path outside the controlled App/CLI output allowlist: $relativePath"
        }
        if ($project -ne $allowedProjectsByPath[$key]) {
            throw "First-party binary inventory project does not match its controlled output: $relativePath"
        }
        if ($sha256 -notmatch '^[0-9a-f]{64}$') {
            throw "First-party binary inventory has an invalid SHA-256: $relativePath"
        }
        if ($entries.ContainsKey($key)) {
            throw "First-party binary inventory repeats a path: $relativePath"
        }
        $entries[$key] = [pscustomobject][ordered]@{
            relativePath = $relativePath
            sha256 = $sha256
            project = $project
        }
    }
    if ($entries.Count -eq 0) {
        throw "First-party binary inventory has no entries."
    }
    return [pscustomobject][ordered]@{
        included = $true
        sha256 = Get-Sha256Hex -Path $resolvedPath
        entries = $entries
    }
}

function Get-PublishInventory {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][hashtable]$PackageIndex,
        [Parameter(Mandatory = $true)][bool]$IsSelfContained,
        [Parameter(Mandatory = $true)]$FirstPartyManifest
    )

    $resolvedRoot = [IO.Path]::GetFullPath($Root)
    if (-not (Test-Path -LiteralPath $resolvedRoot -PathType Container)) {
        throw "PublishRoot does not exist."
    }
    $files = @(
        Get-ChildItem -LiteralPath $resolvedRoot -File -Recurse |
            Where-Object { $_.Extension.ToLowerInvariant() -in @(".dll", ".exe", ".so", ".dylib", ".a", ".wasm", ".node") } |
            Sort-Object FullName
    )
    if ($files.Count -eq 0) {
        throw "PublishRoot contains no binary files to inventory."
    }
    $dotnetEvidence = $null
    if ($IsSelfContained) {
        $dotnetEvidence = Get-DotnetEvidence -PublishFiles $files
    }
    $records = New-Object "Collections.Generic.List[object]"
    $usedFirstPartyPaths = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $files) {
        $hash = Get-Sha256Hex -Path $file.FullName
        $relativePath = Get-RelativePath -Root $resolvedRoot -Path $file.FullName
        $firstPartyKey = $relativePath.ToLowerInvariant()
        $source = ""
        if ($PackageIndex.ContainsKey($hash)) {
            $source = @($PackageIndex[$hash] | Sort-Object) -join "; "
        }
        elseif ($IsSelfContained -and $dotnetEvidence.binaryIndex.ContainsKey($hash)) {
            $source = ".NET runtime"
        }
        elseif ($FirstPartyManifest.entries.ContainsKey($firstPartyKey)) {
            $manifestEntry = $FirstPartyManifest.entries[$firstPartyKey]
            if ($manifestEntry.sha256 -ne $hash) {
                throw "Published first-party binary does not match its controlled inventory hash: $relativePath"
            }
            $source = "TokenScope first-party " + $manifestEntry.project
            [void]$usedFirstPartyPaths.Add($firstPartyKey)
        }
        else {
            throw "Published binary has no verified package, runtime, or controlled first-party provenance: $relativePath"
        }
        [void]$records.Add([pscustomobject][ordered]@{
            path = $relativePath
            sha256 = $hash
            kind = if (Test-IsManagedAssembly -Path $file.FullName) { "managed" } else { "native" }
            source = $source
        })
    }
    foreach ($manifestPath in $FirstPartyManifest.entries.Keys) {
        if (-not $usedFirstPartyPaths.Contains($manifestPath)) {
            throw "First-party binary inventory entry is absent from PublishRoot: $($FirstPartyManifest.entries[$manifestPath].relativePath)"
        }
    }
    return [pscustomobject][ordered]@{
        files = @($records | Sort-Object path)
        dotnet = $dotnetEvidence
        firstPartyManifestSha256 = $FirstPartyManifest.sha256
    }
}

$root = if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
}
else {
    [IO.Path]::GetFullPath($RepositoryRoot)
}
if (-not (Test-Path -LiteralPath $root -PathType Container)) {
    throw "Repository root does not exist."
}
if ($SelfContained -and [string]::IsNullOrWhiteSpace($PublishRoot)) {
    throw "-SelfContained requires -PublishRoot."
}
if (-not [string]::IsNullOrWhiteSpace($FirstPartyManifestPath) -and
    [string]::IsNullOrWhiteSpace($PublishRoot)) {
    throw "-FirstPartyManifestPath requires -PublishRoot."
}

$lockFiles = Get-TrackedLockFiles -Root $root -ManifestPath $SourceManifestPath
$resolved = Get-ResolvedPackages -Root $root -LockFiles $lockFiles
$nugetRoot = Get-NuGetRoot -Override $NuGetPackagesRoot
Initialize-NuGetPackaging -Root $root
$packageEvidence = New-Object "Collections.Generic.List[object]"
foreach ($package in $resolved.packages) {
    [void]$packageEvidence.Add((Get-PackageEvidence -Package $package -CacheRoot $nugetRoot))
}
if ($packageEvidence.Count -eq 0) {
    throw "No external packages were resolved from tracked lock files."
}
$windowsSdkNuGetRoot = if ([string]::IsNullOrWhiteSpace($WindowsSdkNuGetPackagesRoot)) {
    $nugetRoot
}
else {
    Get-NuGetRoot -Override $WindowsSdkNuGetPackagesRoot
}
$windowsSdkTargetingPack = Get-WindowsSdkTargetingPackEvidence -Root $root -CacheRoot $windowsSdkNuGetRoot
$allPackageEvidence = New-Object "Collections.Generic.List[object]"
foreach ($item in $packageEvidence) {
    [void]$allPackageEvidence.Add($item)
}
[void]$allPackageEvidence.Add($windowsSdkTargetingPack.evidence)
$archivesRequiringSignature = New-Object "Collections.Generic.HashSet[string]" ([StringComparer]::OrdinalIgnoreCase)
foreach ($item in @($allPackageEvidence | Where-Object { $_.requiresSignatureVerification })) {
    [void]$archivesRequiringSignature.Add($item.nupkgPath)
}
# The implicit Windows SDK targeting pack is a privileged source of a large
# published assembly. Its repository signature is mandatory even when a
# synchronized unsigned replacement makes raw SHA-512 equal contentHash.
[void]$archivesRequiringSignature.Add($windowsSdkTargetingPack.evidence.nupkgPath)
if ($archivesRequiringSignature.Count -gt 0) {
    $verificationArguments = @("nuget", "verify") + @($archivesRequiringSignature | Sort-Object) + @("--all")
    $verificationOutput = @(& dotnet @verificationArguments 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "NuGet signature verification failed for one or more repository-signed packages."
    }
}

[xml]$props = Get-Content -LiteralPath (Join-Path $root "Directory.Build.props") -Raw -Encoding UTF8
$versionNode = $props.SelectSingleNode("/*[local-name()='Project']/*[local-name()='PropertyGroup']/*[local-name()='Version']")
$applicationVersion = if ($null -eq $versionNode) { "unknown" } else { ([string]$versionNode.InnerText).Trim() }
if ([string]::IsNullOrWhiteSpace($applicationVersion)) {
    throw "Directory.Build.props has an empty Version."
}

$packageBinaryIndex = Get-PackageBinaryIndex -Evidence $allPackageEvidence.ToArray()
$firstPartyManifest = Get-FirstPartyManifest -Path $FirstPartyManifestPath
$publishInventory = $null
if (-not [string]::IsNullOrWhiteSpace($PublishRoot)) {
    $publishInventory = Get-PublishInventory -Root $PublishRoot -PackageIndex $packageBinaryIndex `
        -IsSelfContained ([bool]$SelfContained) -FirstPartyManifest $firstPartyManifest
}

$needsApache = @($packageEvidence | Where-Object {
        $_.licenseKind -eq "expression" -and $_.licenseValue -match '(^|[^A-Za-z0-9.-])Apache-2\.0([^A-Za-z0-9.-]|$)'
    }).Count -gt 0
$apacheText = ""
if ($needsApache) {
    $apacheText = Normalize-Text -Text ([IO.File]::ReadAllText((Join-Path $root "LICENSE")))
    if ($apacheText -notmatch '^\s*Apache License\s*\n\s*Version 2\.0, January 2004' -or
        $apacheText -notmatch 'END OF TERMS AND CONDITIONS') {
        throw "Repository LICENSE is not a complete Apache License 2.0 text."
    }
}

$lines = New-Object "Collections.Generic.List[string]"
function Add-Line {
    param([AllowEmptyString()][string]$Text = "")
    [void]$lines.Add($Text)
}
function Add-FencedText {
    param([Parameter(Mandatory = $true)][string]$Text)
    Add-Line "~~~text"
    foreach ($line in (Normalize-Text -Text $Text).Split("`n")) {
        Add-Line $line
    }
    Add-Line "~~~"
}

Add-Line "# TokenScope Third-Party Notices"
Add-Line
Add-Line "This file was generated offline from tracked NuGet lock files and verified local package archives."
Add-Line "It is deterministic for the same repository, lock graph, package cache, and optional publish tree."
Add-Line
Add-Line "- Notice format version: 1"
Add-Line "- TokenScope version: $applicationVersion"
Add-Line "- Tracked lock files: $($resolved.locks.Count)"
Add-Line "- External resolved packages: $($packageEvidence.Count)"
Add-Line "- Publish inventory included: $(-not [string]::IsNullOrWhiteSpace($PublishRoot))"
Add-Line "- Self-contained runtime notices included: $([bool]$SelfContained)"
Add-Line "- Controlled first-party inventory included: $($firstPartyManifest.included)"
if ($firstPartyManifest.included) {
    Add-Line ("- Controlled first-party inventory SHA-256: `"" + $firstPartyManifest.sha256 + "`"")
}
Add-Line
Add-Line "## NuGet hash evidence model"
Add-Line
Add-Line "NuGet repository-signed packages have two different, non-interchangeable hashes. The tracked lock `contentHash` is recomputed with the pinned SDK's `PackageArchiveReader.GetContentHash()` and must match `.nupkg.metadata`. Separately, the SHA-512 of the actual nupkg bytes must match `.nupkg.sha512`. Repository-signed archives are additionally checked with `dotnet nuget verify --all`."
Add-Line
Add-Line "## Tracked lock inputs"
Add-Line
foreach ($lock in $resolved.locks) {
    Add-Line ("- `"" + $lock.path + "`"` - SHA-256 `"" + $lock.sha256 + "`"")
}

Add-Line
Add-Line "## Pinned Windows SDK targeting pack"
Add-Line
Add-Line "This implicit framework pack is selected by the repository's Windows target framework and the pinned .NET SDK. It is not represented as a packages.lock.json dependency and is not counted among the external locked packages above."
Add-Line
Add-Line ("- Pinned .NET SDK: `"" + $windowsSdkTargetingPack.sdkVersion + "`"")
Add-Line ("- Windows target platform: `"" + $windowsSdkTargetingPack.targetPlatformVersion + "`"")
Add-Line ("- Targeting pack: `"Microsoft.Windows.SDK.NET.Ref@" + $windowsSdkTargetingPack.targetingPackVersion + "`"")
Add-Line ("- SDK version table: `"sdk/" + $windowsSdkTargetingPack.sdkVersion + "/Microsoft.NETCoreSdk.BundledVersions.props`"")
Add-Line ("- SDK version-table SHA-256: `"" + $windowsSdkTargetingPack.bundledVersionsSha256 + "`"")
Add-Line ("- Recomputed targeting-pack contentHash: `"" + $windowsSdkTargetingPack.evidence.computedContentHash + "`"")
Add-Line ("- Targeting-pack nupkg SHA-512: `"" + $windowsSdkTargetingPack.evidence.nupkgSha512 + "`"")
Add-Line "- Repository signature verification: passed (`dotnet nuget verify --all`)"
Add-Line ("- Published assembly source path in verified nupkg: `"" + $windowsSdkTargetingPack.sdkNetDll.path + "`"")
Add-Line ("- Published assembly SHA-256: `"" + $windowsSdkTargetingPack.sdkNetDll.sha256 + "`"")
Add-Line ("- Authors from verified nuspec: " + $windowsSdkTargetingPack.evidence.authors)
Add-Line ("- Copyright from verified nuspec: " + $windowsSdkTargetingPack.evidence.copyright)
Add-Line ("- License evidence from verified nuspec: " + $windowsSdkTargetingPack.evidence.licenseValue)
Add-Line "- Package legal-file status: the verified targeting-pack nupkg contains no embedded LICENSE or NOTICE file; this notice preserves the vendor's verified license URL without inventing or substituting terms."

foreach ($item in @($packageEvidence | Sort-Object { $_.package.name }, { $_.package.version })) {
    Add-Line
    Add-Line ("## Package: " + $item.package.name + " " + $item.package.version)
    Add-Line
    Add-Line ("- Package identity: `"pkg:nuget/" + [uri]::EscapeDataString($item.package.name) + "@" + [uri]::EscapeDataString($item.package.version) + "`"")
    Add-Line ("- NuGet lock contentHash: `"" + $item.package.contentHash + "`"")
    Add-Line ("- Recomputed NuGet contentHash: `"" + $item.computedContentHash + "`"")
    Add-Line ("- NuGet SHA-512: `"" + $item.nupkgSha512 + "`"")
    Add-Line ("- NuGet archive SHA-256: `"" + $item.nupkgSha256 + "`"")
    Add-Line ("- License declaration: `"" + $item.licenseKind + ":" + $item.licenseValue + "`"")
    if (-not [string]::IsNullOrWhiteSpace($item.authors)) {
        Add-Line ("- Authors from verified nuspec: " + $item.authors)
    }
    if (-not [string]::IsNullOrWhiteSpace($item.owners)) {
        Add-Line ("- Owners from verified nuspec: " + $item.owners)
    }
    if (-not [string]::IsNullOrWhiteSpace($item.copyright)) {
        Add-Line ("- Copyright from verified nuspec: " + $item.copyright)
    }
    Add-Line ("- Present in locks: " + (@($item.package.lockFiles | Sort-Object | ForEach-Object { "`"$_`"" }) -join ", "))
    if (-not [string]::IsNullOrWhiteSpace($item.repositoryUrl)) {
        Add-Line ("- Upstream repository: " + $item.repositoryUrl)
    }
    if ($item.package.name.Equals("SQLitePCLRaw.lib.e_sqlite3", [StringComparison]::OrdinalIgnoreCase)) {
        if ($item.nativeFiles.Count -eq 0) {
            throw "SQLitePCLRaw.lib.e_sqlite3 contains no runtime SQLite artifacts."
        }
        Add-Line "- Native provenance: SQLitePCLRaw.lib.e_sqlite3 supplies platform-specific native SQLite (`e_sqlite3`) builds."
        Add-Line ("- Verified native SQLite artifacts in package: " + $item.nativeFiles.Count)
        foreach ($nativePath in $item.nativeFiles) {
            Add-Line ("  - `"" + $nativePath + "`"")
        }
    }
    foreach ($legalFile in $item.legalFiles) {
        Add-Line
        Add-Line ("### Embedded package legal file: " + $legalFile.path)
        Add-Line
        Add-Line ("SHA-256: `"" + $legalFile.sha256 + "`"")
        Add-Line
        Add-FencedText -Text $legalFile.text
    }
    if ($item.licenseKind -eq "expression" -and
        $item.licenseValue -match '(^|[^A-Za-z0-9.-])MIT([^A-Za-z0-9.-]|$)') {
        if ([string]::IsNullOrWhiteSpace($item.copyright)) {
            throw "MIT expression package has no package-specific copyright attribution: $($item.package.name)@$($item.package.version)"
        }
        Add-Line
        Add-Line "### MIT license text with package attribution"
        Add-Line
        Add-FencedText -Text (Get-MitText -Copyright $item.copyright)
    }
}

if ($needsApache) {
    Add-Line
    Add-Line "## Standard license text: Apache-2.0"
    Add-Line
    Add-Line "This standard text applies to packages whose verified nuspec declares the Apache-2.0 SPDX expression."
    Add-Line
    Add-FencedText -Text $apacheText
}

if ($null -ne $publishInventory) {
    Add-Line
    Add-Line "## Published binary inventory"
    Add-Line
    Add-Line "Every binary below was matched by content hash to a resolved NuGet package, the local .NET runtime, or an explicitly named TokenScope first-party binary."
    Add-Line
    Add-Line "| Relative path | Kind | Provenance | SHA-256 |"
    Add-Line "|---|---|---|---|"
    foreach ($file in $publishInventory.files) {
        Add-Line ("| `"" + $file.path + "`" | " + $file.kind + " | " + $file.source + " | `"" + $file.sha256 + "`" |")
    }
}

if ($SelfContained) {
    Add-Line
    Add-Line "## Bundled Microsoft .NET runtime"
    Add-Line
    Add-Line ("### dotnet LICENSE.txt (SHA-256 `"" + $publishInventory.dotnet.licenseSha256 + "`")")
    Add-Line
    Add-FencedText -Text $publishInventory.dotnet.licenseText
    Add-Line
    Add-Line ("### dotnet ThirdPartyNotices.txt (SHA-256 `"" + $publishInventory.dotnet.noticesSha256 + "`")")
    Add-Line
    Add-FencedText -Text $publishInventory.dotnet.noticesText
}

Add-Line
Add-Line "## Trademark and affiliation statement"
Add-Line
Add-Line "OpenAI and Codex are trademarks of their respective owners. TokenScope is an independent, unofficial project and is not affiliated with, endorsed by, or sponsored by OpenAI."

$outputFullPath = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path $outputFullPath
if (-not [string]::IsNullOrWhiteSpace($outputDirectory)) {
    [IO.Directory]::CreateDirectory($outputDirectory) | Out-Null
}
$content = ($lines -join "`n") + "`n"
$temporaryPath = $outputFullPath + ".tmp-" + [Guid]::NewGuid().ToString("N")
try {
    [IO.File]::WriteAllText($temporaryPath, $content, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temporaryPath -Destination $outputFullPath -Force
}
finally {
    if (Test-Path -LiteralPath $temporaryPath) {
        Remove-Item -LiteralPath $temporaryPath -Force
    }
}
Write-Output ("Generated third-party notices: " + $outputFullPath)
