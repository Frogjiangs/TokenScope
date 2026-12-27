[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath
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
        throw "Path is outside the SBOM repository root: $resolvedPath"
    }
    return $resolvedPath.Substring($resolvedRoot.Length).TrimStart("\").Replace("\", "/")
}

function Get-Sha256Hex {
    param([Parameter(Mandatory = $true)][string]$Path)

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Convert-NuGetContentHashToSha512Hex {
    param(
        [Parameter(Mandatory = $true)][string]$ContentHash,
        [Parameter(Mandatory = $true)][string]$Description
    )

    try {
        $bytes = [Convert]::FromBase64String($ContentHash)
    }
    catch {
        throw "NuGet contentHash is not base64 for $Description."
    }
    if ($bytes.Length -ne 64) {
        throw "NuGet contentHash is not a SHA-512 value for $Description."
    }
    return [BitConverter]::ToString($bytes).Replace("-", "").ToLowerInvariant()
}

function Get-PackageKey {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$Version
    )

    return $Name.ToLowerInvariant() + "@" + $Version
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

$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$componentsByKey = [ordered]@{}
$dependencyTargetsByKey = @{}
$resolvedComponentKeyByScope = @{}
$directComponentKeys = New-Object "Collections.Generic.HashSet[string]" (
    [StringComparer]::OrdinalIgnoreCase)
$pendingDependencies = New-Object "Collections.Generic.List[object]"
$lockRecords = New-Object "Collections.Generic.List[object]"
$lockFiles = @(
    Get-ChildItem -LiteralPath $root -Recurse -Filter packages.lock.json -File |
        Where-Object {
            $_.FullName.Substring($root.Length) -notmatch "\\(bin|obj|outputs)\\"
        } |
        Sort-Object FullName
)
if ($lockFiles.Count -eq 0) {
    throw "No packages.lock.json files were found."
}

foreach ($lockFile in $lockFiles) {
    $relativeLockPath = Get-RepositoryRelativePath -Root $root -Path $lockFile.FullName
    $lockSha256 = Get-Sha256Hex -Path $lockFile.FullName
    $document = Get-Content -LiteralPath $lockFile.FullName -Raw -Encoding UTF8 |
        ConvertFrom-Json
    if ($null -eq $document.version -or $null -eq $document.dependencies) {
        throw "Lock file is missing its schema version or dependency object: $relativeLockPath"
    }
    [void]$lockRecords.Add([pscustomobject][ordered]@{
        path = $relativeLockPath
        sha256 = $lockSha256
        schemaVersion = [string]$document.version
    })

    foreach ($framework in $document.dependencies.PSObject.Properties) {
        foreach ($package in $framework.Value.PSObject.Properties) {
            $record = $package.Value
            $resolvedProperty = $record.PSObject.Properties["resolved"]
            if ($null -eq $resolvedProperty) {
                # Project references are not NuGet components; their resolved
                # packages are independently present in the lock graph.
                continue
            }
            $resolved = [string]$resolvedProperty.Value
            if ([string]::IsNullOrWhiteSpace($resolved)) {
                throw "Resolved NuGet version is empty: $relativeLockPath::$($framework.Name)::$($package.Name)"
            }
            $contentHashProperty = $record.PSObject.Properties["contentHash"]
            $contentHash = if ($null -eq $contentHashProperty) { "" } else { [string]$contentHashProperty.Value }
            if ([string]::IsNullOrWhiteSpace($contentHash)) {
                throw "Resolved NuGet component is missing contentHash: $relativeLockPath::$($framework.Name)::$($package.Name)@$resolved"
            }
            $contentHashSha512 = Convert-NuGetContentHashToSha512Hex `
                -ContentHash $contentHash `
                -Description "$relativeLockPath::$($framework.Name)::$($package.Name)@$resolved"
            $key = Get-PackageKey -Name $package.Name -Version $resolved
            $scopePrefix = $relativeLockPath + [char]31 + $framework.Name + [char]31
            $scopedPackageKey = $scopePrefix + $package.Name.ToLowerInvariant()
            if (-not $componentsByKey.Contains($key)) {
                $componentsByKey[$key] = [pscustomobject][ordered]@{
                    name = $package.Name
                    version = $resolved
                    purl = Get-NuGetPurl -Name $package.Name -Version $resolved
                    contentHash = $contentHash
                    contentHashSha512 = $contentHashSha512
                    lockFiles = New-Object "Collections.Generic.HashSet[string]" (
                        [StringComparer]::OrdinalIgnoreCase)
                    targetFrameworks = New-Object "Collections.Generic.HashSet[string]" (
                        [StringComparer]::OrdinalIgnoreCase)
                    dependencyTypes = New-Object "Collections.Generic.HashSet[string]" (
                        [StringComparer]::OrdinalIgnoreCase)
                }
                $dependencyTargetsByKey[$key] = New-Object "Collections.Generic.HashSet[string]" (
                    [StringComparer]::OrdinalIgnoreCase)
            }
            $component = $componentsByKey[$key]
            if (-not $component.contentHash.Equals(
                    $contentHash,
                    [StringComparison]::Ordinal)) {
                throw "Package identity has conflicting NuGet contentHash values: $key"
            }
            [void]$component.lockFiles.Add($relativeLockPath)
            [void]$component.targetFrameworks.Add($framework.Name)
            [void]$component.dependencyTypes.Add([string]$record.type)
            if ($resolvedComponentKeyByScope.ContainsKey($scopedPackageKey) -and
                $resolvedComponentKeyByScope[$scopedPackageKey] -ne $key) {
                throw "Lock scope resolves a package more than once: $relativeLockPath::$($framework.Name)::$($package.Name)"
            }
            $resolvedComponentKeyByScope[$scopedPackageKey] = $key
            if ([string]::Equals(
                    [string]$record.type,
                    "Direct",
                    [StringComparison]::OrdinalIgnoreCase)) {
                [void]$directComponentKeys.Add($key)
            }

            $dependenciesProperty = $record.PSObject.Properties["dependencies"]
            if ($null -ne $dependenciesProperty -and $null -ne $dependenciesProperty.Value) {
                foreach ($dependency in $dependenciesProperty.Value.PSObject.Properties) {
                    $dependencyVersion = [string]$dependency.Value
                    if ([string]::IsNullOrWhiteSpace($dependencyVersion)) {
                        throw "NuGet dependency version is empty: $relativeLockPath::$($package.Name) -> $($dependency.Name)"
                    }
                    [void]$pendingDependencies.Add([pscustomobject][ordered]@{
                        parentKey = $key
                        scopePrefix = $scopePrefix
                        dependencyName = $dependency.Name
                        dependencyVersion = $dependencyVersion
                        source = "$relativeLockPath::$($framework.Name)::$($package.Name)"
                    })
                }
            }
        }
    }
}

foreach ($pendingDependency in $pendingDependencies) {
    $dependencyScopeKey = $pendingDependency.scopePrefix +
        $pendingDependency.dependencyName.ToLowerInvariant()
    if (-not $resolvedComponentKeyByScope.ContainsKey($dependencyScopeKey)) {
        throw "Lock dependency target is missing from the resolved graph: $($pendingDependency.source) -> $($pendingDependency.dependencyName)@$($pendingDependency.dependencyVersion)"
    }
    $dependencyKey = $resolvedComponentKeyByScope[$dependencyScopeKey]
    [void]$dependencyTargetsByKey[$pendingDependency.parentKey].Add($dependencyKey)
}

if ($componentsByKey.Count -eq 0) {
    throw "No resolved NuGet components were found in lock files."
}

[xml]$props = Get-Content -LiteralPath (Join-Path $root "Directory.Build.props") -Raw -Encoding UTF8
$version = [string]$props.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Directory.Build.props does not declare Version."
}

$applicationBomRef = "pkg:generic/TokenScope@" + [uri]::EscapeDataString($version)
$lockInputMaterial = @($lockRecords | ForEach-Object {
    $_.path + " " + $_.sha256
}) -join "`n"
$lockFileComponents = New-Object "Collections.Generic.List[object]"
foreach ($lockRecord in @($lockRecords | Sort-Object path)) {
    [void]$lockFileComponents.Add([pscustomobject][ordered]@{
        type = "file"
        name = $lockRecord.path
        version = "packages.lock.json-v" + $lockRecord.schemaVersion
        "bom-ref" = "urn:tokenscope:lock:" + [uri]::EscapeDataString($lockRecord.path)
        hashes = @(
            [pscustomobject][ordered]@{ alg = "SHA-256"; content = $lockRecord.sha256 }
        )
        properties = @(
            [pscustomobject][ordered]@{ name = "tokenscope:lockFilePath"; value = $lockRecord.path },
            [pscustomobject][ordered]@{ name = "tokenscope:lockSchemaVersion"; value = $lockRecord.schemaVersion }
        )
    })
}
$libraryComponents = New-Object "Collections.Generic.List[object]"
foreach ($libraryComponent in @($componentsByKey.Values | Sort-Object purl)) {
    [void]$libraryComponents.Add([pscustomobject][ordered]@{
        type = "library"
        name = $libraryComponent.name
        version = $libraryComponent.version
        "bom-ref" = $libraryComponent.purl
        purl = $libraryComponent.purl
        hashes = @(
            [pscustomobject][ordered]@{ alg = "SHA-512"; content = $libraryComponent.contentHashSha512 }
        )
        properties = @(
            [pscustomobject][ordered]@{ name = "tokenscope:nugetContentHash"; value = $libraryComponent.contentHash },
            [pscustomobject][ordered]@{ name = "tokenscope:lockFiles"; value = (@($libraryComponent.lockFiles | Sort-Object) -join ";") },
            [pscustomobject][ordered]@{ name = "tokenscope:targetFrameworks"; value = (@($libraryComponent.targetFrameworks | Sort-Object) -join ";") },
            [pscustomobject][ordered]@{ name = "tokenscope:dependencyTypes"; value = (@($libraryComponent.dependencyTypes | Sort-Object) -join ";") }
        )
    })
}
$dependencies = New-Object "Collections.Generic.List[object]"
[void]$dependencies.Add([pscustomobject][ordered]@{
    ref = $applicationBomRef
    dependsOn = @($directComponentKeys | ForEach-Object {
        $componentsByKey[$_].purl
    } | Sort-Object)
})
foreach ($key in @($componentsByKey.Keys | Sort-Object {
        $componentsByKey[$_].purl
    })) {
    [void]$dependencies.Add([pscustomobject][ordered]@{
        ref = $componentsByKey[$key].purl
        dependsOn = @($dependencyTargetsByKey[$key] | ForEach-Object {
            $componentsByKey[$_].purl
        } | Sort-Object)
    })
}

$allComponents = New-Object "Collections.Generic.List[object]"
foreach ($component in $lockFileComponents) {
    [void]$allComponents.Add($component)
}
foreach ($component in $libraryComponents) {
    [void]$allComponents.Add($component)
}
$bom = [ordered]@{
    bomFormat = "CycloneDX"
    specVersion = "1.5"
    version = 1
    metadata = [ordered]@{
        component = [ordered]@{
            type = "application"
            name = "TokenScope"
            version = $version
            "bom-ref" = $applicationBomRef
        }
        properties = @(
            [pscustomobject][ordered]@{ name = "tokenscope:lockFileCount"; value = [string]$lockRecords.Count },
            [pscustomobject][ordered]@{ name = "tokenscope:lockInputSha256"; value = (Get-TextSha256Hex -Text $lockInputMaterial) },
            [pscustomobject][ordered]@{ name = "tokenscope:generation"; value = "packages.lock.json" }
        )
    }
    components = $allComponents.ToArray()
    dependencies = $dependencies.ToArray()
}

$fullOutput = if ([System.IO.Path]::IsPathRooted($OutputPath)) {
    [System.IO.Path]::GetFullPath($OutputPath)
}
else {
    [System.IO.Path]::GetFullPath((Join-Path $root $OutputPath))
}
[void][System.IO.Directory]::CreateDirectory((Split-Path -Parent $fullOutput))
[System.IO.File]::WriteAllText(
    $fullOutput,
    ($bom | ConvertTo-Json -Depth 12),
    [System.Text.UTF8Encoding]::new($false))
Write-Output "SBOM path=$fullOutput libraries=$($libraryComponents.Count) lockFiles=$($lockRecords.Count) dependencies=$($dependencies.Count)"
