[CmdletBinding()]
param(
    [AllowEmptyString()]
    [string]$ArtifactPath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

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

function Get-NuGetPurl {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Version
    )

    return "pkg:nuget/" + [uri]::EscapeDataString($Name) + "@" + [uri]::EscapeDataString($Version)
}

function Get-TextSha256Hex {
    param([Parameter(Mandatory = $true)][string]$Text)

    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Text)
        return [BitConverter]::ToString($hasher.ComputeHash($bytes)).Replace("-", "").ToLowerInvariant()
    }
    finally {
        $hasher.Dispose()
    }
}

function Get-SinglePropertyValue {
    param(
        [Parameter(Mandatory = $true)]$Properties,
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Description
    )

    $matches = @($Properties | Where-Object { $_.name -eq $Name })
    if ($matches.Count -ne 1) {
        throw "$Description must contain exactly one '$Name' property."
    }
    return [string]$matches[0].value
}

function Assert-ByteIdentical {
    param(
        [Parameter(Mandatory = $true)][string]$ExpectedPath,
        [Parameter(Mandatory = $true)][string]$ActualPath,
        [Parameter(Mandatory = $true)][string]$Description
    )

    [byte[]]$expected = [IO.File]::ReadAllBytes($ExpectedPath)
    [byte[]]$actual = [IO.File]::ReadAllBytes($ActualPath)
    if ($expected.Length -ne $actual.Length) {
        throw "$Description has a different byte length."
    }
    for ($index = 0; $index -lt $expected.Length; $index++) {
        if ($expected[$index] -ne $actual[$index]) {
            throw "$Description differs at byte offset $index."
        }
    }
}

function Get-ExpectedLockGraph {
    param([Parameter(Mandatory = $true)][string]$Root)

    $lockFiles = @(
        Get-ChildItem -LiteralPath $Root -Recurse -Filter packages.lock.json -File |
            Where-Object {
                $_.FullName.Substring($Root.Length) -notmatch "\\(bin|obj|outputs)\\"
            } |
            Sort-Object FullName
    )
    if ($lockFiles.Count -eq 0) {
        throw "No packages.lock.json files were found."
    }

    $lockRecords = New-Object "Collections.Generic.List[object]"
    $componentsByPurl = @{}
    $resolvedPurlByScope = @{}
    $edgesByPurl = @{}
    $directPurls = New-Object "Collections.Generic.HashSet[string]" (
        [StringComparer]::OrdinalIgnoreCase)
    $pendingDependencies = New-Object "Collections.Generic.List[object]"
    foreach ($lockFile in $lockFiles) {
        $relativePath = Get-RepositoryRelativePath -Root $Root -Path $lockFile.FullName
        $lockHash = (Get-FileHash -LiteralPath $lockFile.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $document = Get-Content -LiteralPath $lockFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -eq $document.version -or $null -eq $document.dependencies) {
            throw "Lock file is malformed: $relativePath"
        }
        [void]$lockRecords.Add([pscustomobject][ordered]@{
            path = $relativePath
            sha256 = $lockHash
            schemaVersion = [string]$document.version
        })
        foreach ($framework in $document.dependencies.PSObject.Properties) {
            $scopePrefix = $relativePath + [char]31 + $framework.Name + [char]31
            foreach ($package in $framework.Value.PSObject.Properties) {
                $record = $package.Value
                $resolvedProperty = $record.PSObject.Properties["resolved"]
                if ($null -eq $resolvedProperty) {
                    continue
                }
                $resolved = [string]$resolvedProperty.Value
                $contentHashProperty = $record.PSObject.Properties["contentHash"]
                $contentHash = if ($null -eq $contentHashProperty) { "" } else { [string]$contentHashProperty.Value }
                if ([string]::IsNullOrWhiteSpace($resolved) -or [string]::IsNullOrWhiteSpace($contentHash)) {
                    throw "Resolved NuGet component is missing version or contentHash: $relativePath::$($package.Name)"
                }
                $purl = Get-NuGetPurl -Name $package.Name -Version $resolved
                if ($componentsByPurl.ContainsKey($purl) -and
                    -not $componentsByPurl[$purl].contentHash.Equals(
                        $contentHash,
                        [StringComparison]::Ordinal)) {
                    throw "Lock graph has conflicting contentHash values for $purl."
                }
                if (-not $componentsByPurl.ContainsKey($purl)) {
                    $componentsByPurl[$purl] = [pscustomobject][ordered]@{
                        contentHash = $contentHash
                    }
                    $edgesByPurl[$purl] = New-Object "Collections.Generic.HashSet[string]" (
                        [StringComparer]::OrdinalIgnoreCase)
                }
                $scopeKey = $scopePrefix + $package.Name.ToLowerInvariant()
                if ($resolvedPurlByScope.ContainsKey($scopeKey) -and
                    $resolvedPurlByScope[$scopeKey] -ne $purl) {
                    throw "Lock scope resolves a package more than once: $relativePath::$($framework.Name)::$($package.Name)"
                }
                $resolvedPurlByScope[$scopeKey] = $purl
                if ([string]::Equals(
                        [string]$record.type,
                        "Direct",
                        [StringComparison]::OrdinalIgnoreCase)) {
                    [void]$directPurls.Add($purl)
                }
                $dependenciesProperty = $record.PSObject.Properties["dependencies"]
                if ($null -ne $dependenciesProperty -and $null -ne $dependenciesProperty.Value) {
                    foreach ($dependency in $dependenciesProperty.Value.PSObject.Properties) {
                        [void]$pendingDependencies.Add([pscustomobject][ordered]@{
                            parentPurl = $purl
                            scopePrefix = $scopePrefix
                            dependencyName = $dependency.Name
                            source = "$relativePath::$($framework.Name)::$($package.Name)"
                        })
                    }
                }
            }
        }
    }
    foreach ($pendingDependency in $pendingDependencies) {
        $scopeKey = $pendingDependency.scopePrefix +
            $pendingDependency.dependencyName.ToLowerInvariant()
        if (-not $resolvedPurlByScope.ContainsKey($scopeKey)) {
            throw "Lock dependency target is missing: $($pendingDependency.source) -> $($pendingDependency.dependencyName)"
        }
        [void]$edgesByPurl[$pendingDependency.parentPurl].Add(
            $resolvedPurlByScope[$scopeKey])
    }
    return [pscustomobject][ordered]@{
        lockRecords = $lockRecords.ToArray()
        componentsByPurl = $componentsByPurl
        directPurls = @($directPurls | Sort-Object)
        edgesByPurl = $edgesByPurl
    }
}

function Assert-SbomContract {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$ExpectedGraph,
        [Parameter(Mandatory = $true)][string]$Description
    )

    $bom = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($bom.bomFormat -ne "CycloneDX" -or $bom.specVersion -ne "1.5") {
        throw "$Description is not CycloneDX 1.5."
    }
    $components = @($bom.components)
    $lockComponents = @($components | Where-Object { $_.type -eq "file" })
    $libraryComponents = @($components | Where-Object { $_.type -eq "library" })
    if ($lockComponents.Count -ne $ExpectedGraph.lockRecords.Count) {
        throw "$Description does not cover every checked-in lock file."
    }
    if ($libraryComponents.Count -ne $ExpectedGraph.componentsByPurl.Count) {
        throw "$Description does not cover every resolved NuGet component."
    }

    $metadataProperties = @($bom.metadata.properties)
    if ((Get-SinglePropertyValue -Properties $metadataProperties -Name "tokenscope:lockFileCount" -Description $Description) -ne [string]$ExpectedGraph.lockRecords.Count) {
        throw "$Description has an incorrect lock-file count."
    }
    $lockInputMaterial = @($ExpectedGraph.lockRecords | ForEach-Object {
        $_.path + " " + $_.sha256
    }) -join "`n"
    if ((Get-SinglePropertyValue -Properties $metadataProperties -Name "tokenscope:lockInputSha256" -Description $Description) -ne (Get-TextSha256Hex -Text $lockInputMaterial)) {
        throw "$Description has an incorrect combined lock-input SHA-256."
    }

    $expectedLockByPath = @{}
    foreach ($record in $ExpectedGraph.lockRecords) {
        $expectedLockByPath[$record.path] = $record
    }
    $seenLockPaths = New-Object "Collections.Generic.HashSet[string]" (
        [StringComparer]::OrdinalIgnoreCase)
    foreach ($component in $lockComponents) {
        $pathProperty = Get-SinglePropertyValue `
            -Properties @($component.properties) `
            -Name "tokenscope:lockFilePath" `
            -Description "$Description lock component"
        if (-not $expectedLockByPath.ContainsKey($pathProperty) -or
            -not $seenLockPaths.Add($pathProperty)) {
            throw "$Description has an unexpected or duplicate lock-file component: $pathProperty"
        }
        $hashes = @($component.hashes | Where-Object { $_.alg -eq "SHA-256" })
        if ($hashes.Count -ne 1 -or
            $hashes[0].content -ne $expectedLockByPath[$pathProperty].sha256) {
            throw "$Description has an incorrect SHA-256 for $pathProperty."
        }
        if ($component.'bom-ref' -ne ("urn:tokenscope:lock:" + [uri]::EscapeDataString($pathProperty))) {
            throw "$Description has an unstable lock-file bom-ref for $pathProperty."
        }
    }

    $libraryByPurl = @{}
    foreach ($component in $libraryComponents) {
        $purl = [string]$component.purl
        if ([string]::IsNullOrWhiteSpace($purl) -or
            -not $purl.StartsWith("pkg:nuget/", [StringComparison]::Ordinal) -or
            $component.'bom-ref' -ne $purl -or
            $libraryByPurl.ContainsKey($purl) -or
            -not $ExpectedGraph.componentsByPurl.ContainsKey($purl)) {
            throw "$Description has an invalid or duplicate NuGet component reference."
        }
        $libraryByPurl[$purl] = $component
        $contentHash = Get-SinglePropertyValue `
            -Properties @($component.properties) `
            -Name "tokenscope:nugetContentHash" `
            -Description "$Description NuGet component"
        if ($contentHash -ne $ExpectedGraph.componentsByPurl[$purl].contentHash) {
            throw "$Description has an incorrect NuGet contentHash for $purl."
        }
        try {
            $contentHashBytes = [Convert]::FromBase64String($contentHash)
        }
        catch {
            throw "$Description has a malformed NuGet contentHash for $purl."
        }
        $sha512Hex = [BitConverter]::ToString($contentHashBytes).Replace("-", "").ToLowerInvariant()
        $hashes = @($component.hashes | Where-Object { $_.alg -eq "SHA-512" })
        if ($contentHashBytes.Length -ne 64 -or $hashes.Count -ne 1 -or
            $hashes[0].content -ne $sha512Hex) {
            throw "$Description does not bind $purl to its NuGet SHA-512 contentHash."
        }
        $sourceLocks = Get-SinglePropertyValue `
            -Properties @($component.properties) `
            -Name "tokenscope:lockFiles" `
            -Description "$Description NuGet component"
        if ([string]::IsNullOrWhiteSpace($sourceLocks)) {
            throw "$Description does not record source lock files for $purl."
        }
    }

    $applicationRef = [string]$bom.metadata.component.'bom-ref'
    $dependencyRecords = @($bom.dependencies)
    if ($dependencyRecords.Count -ne $libraryComponents.Count + 1) {
        throw "$Description does not emit one dependency record for the application and every library."
    }
    $dependencyByRef = @{}
    foreach ($record in $dependencyRecords) {
        $reference = [string]$record.ref
        if ($dependencyByRef.ContainsKey($reference) -or
            ($reference -ne $applicationRef -and -not $libraryByPurl.ContainsKey($reference))) {
            throw "$Description has an invalid or duplicate dependency record reference."
        }
        $dependencyByRef[$reference] = @($record.dependsOn | Sort-Object)
    }
    if (-not $dependencyByRef.ContainsKey($applicationRef)) {
        throw "$Description is missing the application dependency record."
    }
    $observedDirect = @($dependencyByRef[$applicationRef] | Sort-Object)
    if ([string]::Join("`n", $observedDirect) -ne [string]::Join("`n", $ExpectedGraph.directPurls)) {
        throw "$Description application dependency roots do not match the lock graph."
    }
    foreach ($purl in @($ExpectedGraph.componentsByPurl.Keys | Sort-Object)) {
        if (-not $dependencyByRef.ContainsKey($purl)) {
            throw "$Description is missing dependency relationships for $purl."
        }
        $expectedTargets = @($ExpectedGraph.edgesByPurl[$purl] | Sort-Object)
        $observedTargets = @($dependencyByRef[$purl] | Sort-Object)
        if ([string]::Join("`n", $observedTargets) -ne [string]::Join("`n", $expectedTargets)) {
            throw "$Description dependency relationships do not match the lock graph for $purl."
        }
    }
}

$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$expectedGraph = Get-ExpectedLockGraph -Root $root
$firstTemporary = Join-Path ([System.IO.Path]::GetTempPath()) (
    "tokenscope-sbom-first-" + [guid]::NewGuid().ToString("N") + ".json")
$secondTemporary = Join-Path ([System.IO.Path]::GetTempPath()) (
    "tokenscope-sbom-second-" + [guid]::NewGuid().ToString("N") + ".json")
try {
    $generator = Join-Path $PSScriptRoot "New-NuGetLockSbom.ps1"
    & $generator -OutputPath $firstTemporary | Out-Null
    & $generator -OutputPath $secondTemporary | Out-Null
    Assert-ByteIdentical `
        -ExpectedPath $firstTemporary `
        -ActualPath $secondTemporary `
        -Description "Two SBOM generations from the same lock inputs"
    Assert-SbomContract `
        -Path $firstTemporary `
        -ExpectedGraph $expectedGraph `
        -Description "Generated SBOM"

    $artifactVerified = $false
    if (-not [string]::IsNullOrWhiteSpace($ArtifactPath)) {
        $resolvedArtifactPath = if ([IO.Path]::IsPathRooted($ArtifactPath)) {
            [IO.Path]::GetFullPath($ArtifactPath)
        }
        else {
            [IO.Path]::GetFullPath((Join-Path $root $ArtifactPath))
        }
        if (-not (Test-Path -LiteralPath $resolvedArtifactPath -PathType Leaf)) {
            throw "Requested final SBOM artifact is missing: $resolvedArtifactPath"
        }
        Assert-ByteIdentical `
            -ExpectedPath $firstTemporary `
            -ActualPath $resolvedArtifactPath `
            -Description "Final SBOM artifact"
        Assert-SbomContract `
            -Path $resolvedArtifactPath `
            -ExpectedGraph $expectedGraph `
            -Description "Final SBOM artifact"
        $artifactVerified = $true
    }

    Write-Output "PASS lock-file paths and SHA-256 coverage"
    Write-Output "PASS NuGet contentHash SHA-512 bindings and source lock provenance"
    Write-Output "PASS dependency relationships match the resolved lock graph"
    Write-Output "PASS repeated SBOM generations are byte-identical"
    if ($artifactVerified) {
        Write-Output "PASS requested final SBOM artifact is byte-identical and contract-valid"
    }
    $total = if ($artifactVerified) { 5 } else { 4 }
    Write-Output "RESULT total=$total passed=$total failed=0"
}
finally {
    foreach ($temporary in @($firstTemporary, $secondTemporary)) {
        Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue
    }
}
