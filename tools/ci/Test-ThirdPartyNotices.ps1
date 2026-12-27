[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Assert-True {
    param(
        [Parameter(Mandatory = $true)][bool]$Condition,
        [Parameter(Mandatory = $true)][string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Assert-ByteIdentical {
    param(
        [Parameter(Mandatory = $true)][string]$ExpectedPath,
        [Parameter(Mandatory = $true)][string]$ActualPath
    )

    [byte[]]$expected = [IO.File]::ReadAllBytes($ExpectedPath)
    [byte[]]$actual = [IO.File]::ReadAllBytes($ActualPath)
    Assert-True ($expected.Length -eq $actual.Length) "Generated notices are not byte-identical."
    for ($index = 0; $index -lt $expected.Length; $index++) {
        if ($expected[$index] -ne $actual[$index]) {
            throw "Generated notices differ at byte offset $index."
        }
    }
}

function Assert-Throws {
    param(
        [Parameter(Mandatory = $true)][scriptblock]$Action,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][string]$Description
    )

    $caught = $null
    try {
        & $Action | Out-Null
    }
    catch {
        $caught = $_
    }
    if ($null -eq $caught) {
        throw "$Description did not fail closed."
    }
    if ($caught.Exception.Message -notmatch $Pattern) {
        throw "$Description failed for the wrong reason: $($caught.Exception.Message)"
    }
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

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Content
    )

    $directory = Split-Path $Path
    if (-not [string]::IsNullOrWhiteSpace($directory)) {
        [IO.Directory]::CreateDirectory($directory) | Out-Null
    }
    [IO.File]::WriteAllText($Path, $Content, [Text.UTF8Encoding]::new($false))
}

function Get-PackageSection {
    param(
        [Parameter(Mandatory = $true)][string]$Content,
        [Parameter(Mandatory = $true)][string]$PackageName
    )

    $pattern = '(?ms)^## Package: ' + [Regex]::Escape($PackageName) + ' .*?(?=^## Package: |^## Standard license text:|^## Published binary inventory|\z)'
    $match = [Regex]::Match($Content, $pattern)
    if (-not $match.Success) {
        throw "Generated notices have no package section for $PackageName."
    }
    return $match.Value
}

function New-LicenseLessFixture {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$CacheRoot
    )

    [IO.Directory]::CreateDirectory($Root) | Out-Null
    [IO.Directory]::CreateDirectory($CacheRoot) | Out-Null
    Write-Utf8NoBom -Path (Join-Path $Root "Directory.Build.props") -Content @'
<Project>
  <PropertyGroup><Version>0.0.0-test</Version></PropertyGroup>
</Project>
'@
    Copy-Item -LiteralPath (Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))) "global.json") `
        -Destination (Join-Path $Root "global.json")
    Write-Utf8NoBom -Path (Join-Path $Root "LICENSE") -Content @'
                                 Apache License
                           Version 2.0, January 2004
   END OF TERMS AND CONDITIONS
'@

    $packageId = "A.NoLicense"
    $packageVersion = "1.0.0"
    $packageDirectory = Join-Path (Join-Path $CacheRoot $packageId.ToLowerInvariant()) $packageVersion
    $staging = Join-Path $Root "package-staging"
    [IO.Directory]::CreateDirectory($packageDirectory) | Out-Null
    [IO.Directory]::CreateDirectory($staging) | Out-Null
    $nuspecText = @'
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>A.NoLicense</id>
    <version>1.0.0</version>
    <authors>test</authors>
    <description>Intentionally missing license metadata.</description>
  </metadata>
</package>
'@
    $stagedNuspec = Join-Path $staging "a.nolicense.nuspec"
    Write-Utf8NoBom -Path $stagedNuspec -Content $nuspecText
    $nupkgPath = Join-Path $packageDirectory "a.nolicense.1.0.0.nupkg"
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $nupkgPath)
    Copy-Item -LiteralPath $stagedNuspec -Destination (Join-Path $packageDirectory "a.nolicense.nuspec")
    $archiveHash = Get-Sha512Base64 -Path $nupkgPath
    Write-Utf8NoBom -Path ($nupkgPath + ".sha512") -Content $archiveHash
    # This unsigned fixture has a single content hash: raw archive SHA-512,
    # sidecar, restore metadata, and lock all agree before license validation.
    $lockContentHash = $archiveHash
    Write-Utf8NoBom -Path (Join-Path $packageDirectory ".nupkg.metadata") -Content (([ordered]@{
                version = 2
                contentHash = $lockContentHash
                source = "offline-test"
            } | ConvertTo-Json) + "`n")

    $lock = [ordered]@{
        version = 1
        dependencies = [ordered]@{
            "net8.0" = [ordered]@{
                $packageId = [ordered]@{
                    type = "Direct"
                    requested = "[1.0.0, )"
                    resolved = $packageVersion
                    contentHash = $lockContentHash
                }
            }
        }
    }
    Write-Utf8NoBom -Path (Join-Path $Root "src\Fixture\packages.lock.json") `
        -Content (($lock | ConvertTo-Json -Depth 10) + "`n")
    & git -C $Root init --quiet
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to initialize the license-less fixture repository."
    }
    & git -C $Root -c core.autocrlf=false add -- Directory.Build.props global.json LICENSE src/Fixture/packages.lock.json
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to track fixture inputs."
    }
}

function New-UnsignedWindowsSdkFixture {
    param(
        [Parameter(Mandatory = $true)][string]$CacheRoot,
        [Parameter(Mandatory = $true)][string]$LicenseUrl
    )

    $packageDirectory = Join-Path (Join-Path $CacheRoot "microsoft.windows.sdk.net.ref") "10.0.19041.56"
    $staging = Join-Path $CacheRoot "targeting-pack-staging"
    [IO.Directory]::CreateDirectory((Join-Path $staging "lib\net8.0")) | Out-Null
    [IO.Directory]::CreateDirectory($packageDirectory) | Out-Null
    $nuspecText = @'
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>Microsoft.Windows.SDK.NET.Ref</id>
    <version>10.0.19041.56</version>
    <authors>Microsoft</authors>
    <copyright>Microsoft Corporation. All rights reserved.</copyright>
    <licenseUrl>__LICENSE_URL__</licenseUrl>
    <description>Unsigned targeting-pack fixture.</description>
  </metadata>
</package>
'@
    $nuspecText = $nuspecText.Replace("__LICENSE_URL__", $LicenseUrl)
    $stagedNuspec = Join-Path $staging "microsoft.windows.sdk.net.ref.nuspec"
    Write-Utf8NoBom -Path $stagedNuspec -Content $nuspecText
    Write-Utf8NoBom -Path (Join-Path $staging "lib\net8.0\Microsoft.Windows.SDK.NET.dll") `
        -Content "negative Windows SDK targeting-pack fixture"
    $nupkgPath = Join-Path $packageDirectory "microsoft.windows.sdk.net.ref.10.0.19041.56.nupkg"
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $nupkgPath)
    Copy-Item -LiteralPath $stagedNuspec -Destination (Join-Path $packageDirectory "microsoft.windows.sdk.net.ref.nuspec")
    [IO.Directory]::CreateDirectory((Join-Path $packageDirectory "lib\net8.0")) | Out-Null
    Copy-Item -LiteralPath (Join-Path $staging "lib\net8.0\Microsoft.Windows.SDK.NET.dll") `
        -Destination (Join-Path $packageDirectory "lib\net8.0\Microsoft.Windows.SDK.NET.dll")
    $archiveHash = Get-Sha512Base64 -Path $nupkgPath
    Write-Utf8NoBom -Path ($nupkgPath + ".sha512") -Content $archiveHash
    Write-Utf8NoBom -Path (Join-Path $packageDirectory ".nupkg.metadata") -Content (([ordered]@{
                version = 2
                contentHash = $archiveHash
                source = "offline-negative-test"
            } | ConvertTo-Json) + "`n")
}

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$generator = Join-Path $PSScriptRoot "New-ThirdPartyNotices.ps1"
Assert-True (Test-Path -LiteralPath $generator -PathType Leaf) "Third-party notice generator is missing."

$syntaxErrors = $null
[void][Management.Automation.Language.Parser]::ParseFile(
    $generator,
    [ref]$null,
    [ref]$syntaxErrors)
Assert-True ($syntaxErrors.Count -eq 0) "Generator has PowerShell syntax errors."
$thisSyntaxErrors = $null
[void][Management.Automation.Language.Parser]::ParseFile(
    $PSCommandPath,
    [ref]$null,
    [ref]$thisSyntaxErrors)
Assert-True ($thisSyntaxErrors.Count -eq 0) "Contract test has PowerShell syntax errors."

$generatorSource = Get-Content -LiteralPath $generator -Raw -Encoding UTF8
Assert-True ($generatorSource -notmatch '(?i)Invoke-WebRequest|Invoke-RestMethod|System\.Net\.Http|Start-BitsTransfer') `
    "Generator must remain network-free."

$temporaryBase = [IO.Path]::GetFullPath($env:TEMP).TrimEnd("\")
$temporaryRoot = Join-Path $temporaryBase ("tokenscope-third-party-contract-" + [Guid]::NewGuid().ToString("N"))
[IO.Directory]::CreateDirectory($temporaryRoot) | Out-Null
try {
    $noticeOne = Join-Path $temporaryRoot "notice-one.md"
    $noticeTwo = Join-Path $temporaryRoot "notice-two.md"
    & $generator -OutputPath $noticeOne | Out-Null
    & $generator -OutputPath $noticeTwo | Out-Null
    Assert-ByteIdentical -ExpectedPath $noticeOne -ActualPath $noticeTwo
    $content = Get-Content -LiteralPath $noticeOne -Raw -Encoding UTF8

    $trackedLocks = @(& git -C $root ls-files -- | Where-Object {
            $_.Replace("\", "/").EndsWith("/packages.lock.json", [StringComparison]::OrdinalIgnoreCase)
        })
    Assert-True ($trackedLocks.Count -eq 10) "Repository contract expects exactly 10 tracked lock files."
    Assert-True ($content -match '(?m)^- Tracked lock files: 10$') "Generated notice does not record all 10 lock files."
    Assert-True ($content -match '(?m)^- External resolved packages: 9$') "Generated notice does not record exactly 9 external packages."
    $packageHeadings = @([Regex]::Matches($content, '(?m)^## Package: ([^\r\n]+)$') | ForEach-Object { $_.Groups[1].Value })
    Assert-True ($packageHeadings.Count -eq 9) "Generated notice does not contain exactly 9 package sections."
    $expectedPackages = @(
        "Microsoft.Data.Sqlite 8.0.29",
        "Microsoft.Data.Sqlite.Core 8.0.29",
        "Microsoft.Web.WebView2 1.0.4078.44",
        "SQLitePCLRaw.bundle_e_sqlite3 2.1.12",
        "SQLitePCLRaw.core 2.1.12",
        "SQLitePCLRaw.lib.e_sqlite3 2.1.12",
        "SQLitePCLRaw.provider.e_sqlite3 2.1.12",
        "System.Memory 4.5.3",
        "ZstdSharp.Port 0.8.8"
    )
    Assert-True (@(Compare-Object $expectedPackages $packageHeadings).Count -eq 0) `
        "Generated package coverage differs from the tracked resolved graph."
    Assert-True ($content -notmatch '(?im)^## Package: tokenscope\.') `
        "Project references must not be emitted as external packages."

    $webViewSection = Get-PackageSection -Content $content -PackageName "Microsoft.Web.WebView2"
    Assert-True ($webViewSection -match 'Embedded package legal file: LICENSE\.txt') `
        "WebView2 package LICENSE.txt was not embedded."
    Assert-True ($webViewSection -match 'Embedded package legal file: NOTICE\.txt') `
        "WebView2 package NOTICE.txt was not embedded."
    $systemMemorySection = Get-PackageSection -Content $content -PackageName "System.Memory"
    Assert-True ($systemMemorySection -match 'Embedded package legal file: LICENSE\.TXT') `
        "System.Memory package LICENSE.TXT was not embedded."
    Assert-True ($systemMemorySection -match 'Embedded package legal file: THIRD-PARTY-NOTICES\.TXT') `
        "System.Memory package THIRD-PARTY-NOTICES.TXT was not embedded."
    $sqliteNativeSection = Get-PackageSection -Content $content -PackageName "SQLitePCLRaw.lib.e_sqlite3"
    Assert-True ($sqliteNativeSection -match 'Native provenance: .*native SQLite') `
        "SQLitePCLRaw.lib.e_sqlite3 is not identified as native SQLite provenance."
    Assert-True ($sqliteNativeSection -match 'runtimes/win-x64/native/e_sqlite3\.dll') `
        "Native SQLite Windows x64 artifact is absent from provenance."
    Assert-True ($content -match 'Permission is hereby granted, free of charge') `
        "Standard MIT license text is incomplete."
    Assert-True ($content -notmatch '<year>|<copyright holders>') `
        "Generated notices must not use placeholder MIT attribution."
    Assert-True ($content -match 'Copyright from verified nuspec: .*Microsoft Corporation\. All rights reserved\.') `
        "MIT package attribution from the verified nuspec is absent."
    Assert-True ($content -match 'PackageArchiveReader\.GetContentHash\(\)') `
        "NuGet signed-package hash semantics are not documented in the output."
    Assert-True ($content -match 'Apache License\s*\n\s*Version 2\.0, January 2004') `
        "Standard Apache-2.0 text is incomplete."
    Assert-True ($content -match 'END OF TERMS AND CONDITIONS') `
        "Standard Apache-2.0 ending is absent."

    foreach ($forbiddenPath in @($root, $env:USERPROFILE)) {
        if (-not [string]::IsNullOrWhiteSpace($forbiddenPath)) {
            Assert-True ($content.IndexOf($forbiddenPath, [StringComparison]::OrdinalIgnoreCase) -lt 0) `
                "Generated notices expose a user-specific absolute path."
        }
    }
    Assert-True ($content -notmatch '(?i)[A-Z]:\\Users\\') "Generated notices contain a Windows user path."

    $sourceManifestPath = Join-Path $temporaryRoot "source-SHA256SUMS.txt"
    $sourceManifestLines = foreach ($lockPath in $trackedLocks | Sort-Object) {
        $absoluteLockPath = Join-Path $root $lockPath.Replace("/", "\")
        $lockHash = (Get-FileHash -LiteralPath $absoluteLockPath -Algorithm SHA256).Hash.ToLowerInvariant()
        "$lockHash  $($lockPath.Replace('\', '/'))"
    }
    Write-Utf8NoBom -Path $sourceManifestPath -Content (($sourceManifestLines -join "`n") + "`n")
    $snapshotRoot = Join-Path $temporaryRoot "source-snapshot-without-git"
    [IO.Directory]::CreateDirectory($snapshotRoot) | Out-Null
    foreach ($rootFileName in @("global.json", "Directory.Build.props", "LICENSE")) {
        Copy-Item -LiteralPath (Join-Path $root $rootFileName) -Destination (Join-Path $snapshotRoot $rootFileName)
    }
    foreach ($lockPath in $trackedLocks) {
        $snapshotLockPath = Join-Path $snapshotRoot $lockPath.Replace("/", "\")
        [IO.Directory]::CreateDirectory((Split-Path $snapshotLockPath)) | Out-Null
        Copy-Item -LiteralPath (Join-Path $root $lockPath.Replace("/", "\")) -Destination $snapshotLockPath
    }
    foreach ($projectFile in @(Get-ChildItem -LiteralPath (Join-Path $root "src") -File -Recurse -Filter *.csproj)) {
        $relativeProjectPath = $projectFile.FullName.Substring($root.Length).TrimStart("\")
        $snapshotProjectPath = Join-Path $snapshotRoot $relativeProjectPath
        [IO.Directory]::CreateDirectory((Split-Path $snapshotProjectPath)) | Out-Null
        Copy-Item -LiteralPath $projectFile.FullName -Destination $snapshotProjectPath
    }
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $snapshotRoot ".git"))) `
        "Source-snapshot contract fixture must not contain .git."
    $snapshotModeNotice = Join-Path $temporaryRoot "snapshot-mode-notice.md"
    & $generator -OutputPath $snapshotModeNotice -RepositoryRoot $snapshotRoot `
        -SourceManifestPath $sourceManifestPath | Out-Null
    Assert-ByteIdentical -ExpectedPath $noticeOne -ActualPath $snapshotModeNotice

    $nugetRootLine = [string](& dotnet nuget locals global-packages --list)
    if ($LASTEXITCODE -ne 0 -or $nugetRootLine -notmatch '^global-packages:\s*(.+)$') {
        throw "Unable to resolve the NuGet cache for tamper tests."
    }
    $nugetRoot = [IO.Path]::GetFullPath($Matches[1].Trim())

    $archiveTamperedCache = Join-Path $temporaryRoot "archive-tampered-cache"
    $sourcePackage = Join-Path (Join-Path $nugetRoot "microsoft.data.sqlite") "8.0.29"
    $archiveTamperedPackage = Join-Path (Join-Path $archiveTamperedCache "microsoft.data.sqlite") "8.0.29"
    [IO.Directory]::CreateDirectory((Split-Path $archiveTamperedPackage)) | Out-Null
    Copy-Item -LiteralPath $sourcePackage -Destination $archiveTamperedPackage -Recurse
    $archiveTamperedSidecar = Join-Path $archiveTamperedPackage "microsoft.data.sqlite.8.0.29.nupkg.sha512"
    Write-Utf8NoBom -Path $archiveTamperedSidecar `
        -Content ([Convert]::ToBase64String((New-Object byte[] 64)))
    Assert-Throws -Description "Tampered nupkg SHA-512 sidecar" `
        -Pattern 'archive bytes do not match the SHA-512 sidecar' `
        -Action { & $generator -OutputPath (Join-Path $temporaryRoot "archive-tampered.md") -NuGetPackagesRoot $archiveTamperedCache }

    $metadataTamperedCache = Join-Path $temporaryRoot "metadata-tampered-cache"
    $metadataTamperedPackage = Join-Path (Join-Path $metadataTamperedCache "microsoft.data.sqlite") "8.0.29"
    [IO.Directory]::CreateDirectory((Split-Path $metadataTamperedPackage)) | Out-Null
    Copy-Item -LiteralPath $sourcePackage -Destination $metadataTamperedPackage -Recurse
    $metadataPath = Join-Path $metadataTamperedPackage ".nupkg.metadata"
    $metadataDocument = Get-Content -LiteralPath $metadataPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $metadataDocument.contentHash = [Convert]::ToBase64String((New-Object byte[] 64))
    Write-Utf8NoBom -Path $metadataPath -Content (($metadataDocument | ConvertTo-Json -Depth 5) + "`n")
    Assert-Throws -Description "Tampered NuGet restore metadata" `
        -Pattern 'lock contentHash does not match restore metadata' `
        -Action { & $generator -OutputPath (Join-Path $temporaryRoot "metadata-tampered.md") -NuGetPackagesRoot $metadataTamperedCache }

    $tamperedCache = Join-Path $temporaryRoot "tampered-cache"
    $targetPackage = Join-Path (Join-Path $tamperedCache "microsoft.data.sqlite") "8.0.29"
    [IO.Directory]::CreateDirectory((Split-Path $targetPackage)) | Out-Null
    Copy-Item -LiteralPath $sourcePackage -Destination $targetPackage -Recurse
    Add-Content -LiteralPath (Join-Path $targetPackage "microsoft.data.sqlite.nuspec") -Value " " -Encoding UTF8
    Assert-Throws -Description "Tampered extracted package metadata" `
        -Pattern 'Extracted nuspec differs from the verified nupkg' `
        -Action { & $generator -OutputPath (Join-Path $temporaryRoot "tampered.md") -NuGetPackagesRoot $tamperedCache }

    $binaryTamperedCache = Join-Path $temporaryRoot "binary-tampered-cache"
    $binaryMsPackage = Join-Path (Join-Path $binaryTamperedCache "microsoft.data.sqlite") "8.0.29"
    $sourceCorePackage = Join-Path (Join-Path $nugetRoot "microsoft.data.sqlite.core") "8.0.29"
    $binaryCorePackage = Join-Path (Join-Path $binaryTamperedCache "microsoft.data.sqlite.core") "8.0.29"
    [IO.Directory]::CreateDirectory((Split-Path $binaryMsPackage)) | Out-Null
    [IO.Directory]::CreateDirectory((Split-Path $binaryCorePackage)) | Out-Null
    Copy-Item -LiteralPath $sourcePackage -Destination $binaryMsPackage -Recurse
    Copy-Item -LiteralPath $sourceCorePackage -Destination $binaryCorePackage -Recurse
    $tamperedDll = Get-ChildItem -LiteralPath $binaryCorePackage -File -Recurse -Filter Microsoft.Data.Sqlite.dll |
        Select-Object -First 1
    Assert-True ($null -ne $tamperedDll) "Binary tamper fixture DLL is missing."
    $dllAppendStream = [IO.File]::Open($tamperedDll.FullName, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $dllAppendStream.WriteByte(0x5a) } finally { $dllAppendStream.Dispose() }
    $binaryTamperedPublish = Join-Path $temporaryRoot "binary-tampered-publish"
    [IO.Directory]::CreateDirectory($binaryTamperedPublish) | Out-Null
    Copy-Item -LiteralPath $tamperedDll.FullName -Destination (Join-Path $binaryTamperedPublish $tamperedDll.Name)
    Assert-Throws -Description "Tampered extracted binary used in PublishRoot" `
        -Pattern 'Extracted package binary differs from the verified nupkg' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "binary-tampered.md") `
                -NuGetPackagesRoot $binaryTamperedCache -PublishRoot $binaryTamperedPublish
        }

    $fixtureRoot = Join-Path $temporaryRoot "missing-license-repo"
    $fixtureCache = Join-Path $temporaryRoot "missing-license-cache"
    New-LicenseLessFixture -Root $fixtureRoot -CacheRoot $fixtureCache
    Assert-Throws -Description "Package without license metadata" `
        -Pattern 'no license expression, file, or URL' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "missing-license.md") `
                -RepositoryRoot $fixtureRoot -NuGetPackagesRoot $fixtureCache
        }
    Assert-Throws -Description "Self-contained generation without a publish tree" `
        -Pattern '\-SelfContained requires \-PublishRoot' `
        -Action { & $generator -OutputPath (Join-Path $temporaryRoot "no-publish.md") -SelfContained }

    $webViewPackage = Join-Path (Join-Path $nugetRoot "microsoft.web.webview2") "1.0.4078.44"
    $webViewLoader = Get-ChildItem -LiteralPath $webViewPackage -File -Recurse -Filter WebView2Loader.dll |
        Where-Object { $_.FullName -match '\\runtimes\\win-x64\\native\\' } |
        Select-Object -First 1
    Assert-True ($null -ne $webViewLoader) "WebView2 native loader fixture is missing."
    $publishRoot = Join-Path $temporaryRoot "framework-publish"
    [IO.Directory]::CreateDirectory($publishRoot) | Out-Null
    Copy-Item -LiteralPath $webViewLoader.FullName -Destination (Join-Path $publishRoot $webViewLoader.Name)
    $publishNotice = Join-Path $temporaryRoot "publish-notice.md"
    & $generator -OutputPath $publishNotice -PublishRoot $publishRoot | Out-Null
    $publishContent = Get-Content -LiteralPath $publishNotice -Raw -Encoding UTF8
    Assert-True ($publishContent -match '(?m)^## Published binary inventory$') `
        "Publish binary inventory is absent."
    Assert-True ($publishContent -match 'NuGet Microsoft\.Web\.WebView2@1\.0\.4078\.44') `
        "WebView2 native binary provenance is absent."

    $windowsSdkPackage = Join-Path (Join-Path $nugetRoot "microsoft.windows.sdk.net.ref") "10.0.19041.56"
    $windowsSdkDll = Join-Path $windowsSdkPackage "lib\net8.0\Microsoft.Windows.SDK.NET.dll"
    Assert-True (Test-Path -LiteralPath $windowsSdkDll -PathType Leaf) `
        "Pinned Windows SDK targeting-pack assembly is missing."
    $windowsSdkPublish = Join-Path $temporaryRoot "windows-sdk-publish"
    [IO.Directory]::CreateDirectory($windowsSdkPublish) | Out-Null
    $publishedWindowsSdkDll = Join-Path $windowsSdkPublish "Microsoft.Windows.SDK.NET.dll"
    Copy-Item -LiteralPath $windowsSdkDll -Destination $publishedWindowsSdkDll
    $windowsSdkNotice = Join-Path $temporaryRoot "windows-sdk-notice.md"
    & $generator -OutputPath $windowsSdkNotice -PublishRoot $windowsSdkPublish | Out-Null
    $windowsSdkContent = Get-Content -LiteralPath $windowsSdkNotice -Raw -Encoding UTF8
    Assert-True ($windowsSdkContent -match 'Windows SDK targeting pack Microsoft\.Windows\.SDK\.NET\.Ref@10\.0\.19041\.56') `
        "Published Microsoft.Windows.SDK.NET.dll lacks pinned targeting-pack provenance."
    Assert-True ($windowsSdkContent -match 'Pinned \.NET SDK: "8\.0\.423"') `
        "Windows SDK targeting-pack provenance is not bound to pinned SDK 8.0.423."
    Assert-True ($windowsSdkContent -match 'SDK version-table SHA-256: "1a7e9f3bdcbfdfad5b45ebfef100c7a9e1069665279ee40e1e41a92001eb157f"') `
        "Pinned SDK targeting-pack version-table hash is absent or changed."
    Assert-True ($windowsSdkContent -match 'Recomputed targeting-pack contentHash: "AU8zaXGEu/UpxZi0XXN8NYTRQZus85L79K0nHQEKfhIqAbz1T48Vgh3hkYNcjdW0FhzLVAzoYRa9iOmz1JIn2g=="') `
        "Windows SDK targeting-pack signed contentHash is absent or changed."
    Assert-True ($windowsSdkContent -match 'Targeting-pack nupkg SHA-512: "s3ZqfV9sY1k\+SsFuEzJ9c20deuLVKW60BhU4I/jHktb9CRlCq37EwmvqYf68OeNiUW\+tQdSpSxYVhM7CDbzl4A=="') `
        "Windows SDK targeting-pack raw archive SHA-512 is absent or changed."
    Assert-True ($windowsSdkContent -match 'Repository signature verification: passed') `
        "Windows SDK targeting-pack signature verification evidence is absent."
    Assert-True ($windowsSdkContent -match 'Published assembly SHA-256: "0ec371d93798852e36461c8adddbeadce0f963a04752f0b64e54fe19c1c834a7"') `
        "Published Microsoft.Windows.SDK.NET.dll hash evidence is absent."
    Assert-True ($windowsSdkContent -match 'License evidence from verified nuspec: https://aka\.ms/WinSDKLicenseURL') `
        "Windows SDK targeting-pack legal evidence is absent."
    $windowsSdkAppendStream = [IO.File]::Open(
        $publishedWindowsSdkDll,
        [IO.FileMode]::Append,
        [IO.FileAccess]::Write,
        [IO.FileShare]::None)
    try { $windowsSdkAppendStream.WriteByte(0x5a) } finally { $windowsSdkAppendStream.Dispose() }
    Assert-Throws -Description "Tampered published Windows SDK targeting-pack assembly" `
        -Pattern 'no verified package, runtime, or controlled first-party provenance' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "windows-sdk-tampered.md") `
                -PublishRoot $windowsSdkPublish
        }

    $unexpectedLicenseCache = Join-Path $temporaryRoot "unexpected-windows-sdk-license-cache"
    New-UnsignedWindowsSdkFixture -CacheRoot $unexpectedLicenseCache `
        -LicenseUrl "https://example.invalid/not-the-windows-sdk-license"
    Assert-Throws -Description "Unexpected Windows SDK targeting-pack license URL" `
        -Pattern 'targeting pack has unexpected license evidence' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "windows-sdk-license-negative.md") `
                -WindowsSdkNuGetPackagesRoot $unexpectedLicenseCache
        }

    $unsignedTargetingPackCache = Join-Path $temporaryRoot "unsigned-windows-sdk-cache"
    New-UnsignedWindowsSdkFixture -CacheRoot $unsignedTargetingPackCache `
        -LicenseUrl "https://aka.ms/WinSDKLicenseURL"
    Assert-Throws -Description "Unsigned synchronized Windows SDK targeting-pack replacement" `
        -Pattern 'signature verification failed' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "windows-sdk-unsigned-negative.md") `
                -WindowsSdkNuGetPackagesRoot $unsignedTargetingPackCache
        }

    $firstPartyRoot = Join-Path $temporaryRoot "first-party-publish"
    [IO.Directory]::CreateDirectory($firstPartyRoot) | Out-Null
    $firstPartyBinary = Join-Path $firstPartyRoot "TokenScope.exe"
    Write-Utf8NoBom -Path $firstPartyBinary -Content "controlled first-party fixture"
    $firstPartyManifest = Join-Path $temporaryRoot "first-party-inventory.json"
    $firstPartyDocument = [ordered]@{
        contract = "tokenscope.first_party_binary_inventory/v1"
        entries = @(
            [ordered]@{
                relativePath = "TokenScope.exe"
                sha256 = (Get-FileHash -LiteralPath $firstPartyBinary -Algorithm SHA256).Hash.ToLowerInvariant()
                project = "TokenScope.App"
            }
        )
    }
    Write-Utf8NoBom -Path $firstPartyManifest -Content (($firstPartyDocument | ConvertTo-Json -Depth 5) + "`n")
    $firstPartyNotice = Join-Path $temporaryRoot "first-party-notice.md"
    & $generator -OutputPath $firstPartyNotice -PublishRoot $firstPartyRoot `
        -FirstPartyManifestPath $firstPartyManifest | Out-Null
    $firstPartyContent = Get-Content -LiteralPath $firstPartyNotice -Raw -Encoding UTF8
    Assert-True ($firstPartyContent -match 'TokenScope first-party TokenScope\.App') `
        "Controlled first-party provenance is absent."
    Add-Content -LiteralPath $firstPartyBinary -Value "tampered" -Encoding UTF8
    Assert-Throws -Description "First-party binary that differs from its controlled manifest" `
        -Pattern 'does not match its controlled inventory hash' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "first-party-tampered.md") `
                -PublishRoot $firstPartyRoot -FirstPartyManifestPath $firstPartyManifest
        }

    $evilRoot = Join-Path $temporaryRoot "evil-first-party-publish"
    [IO.Directory]::CreateDirectory($evilRoot) | Out-Null
    $evilBinary = Join-Path $evilRoot "TokenScope.Evil.dll"
    Write-Utf8NoBom -Path $evilBinary -Content "not an allowed first-party output"
    $evilManifest = Join-Path $temporaryRoot "evil-first-party-inventory.json"
    $evilDocument = [ordered]@{
        contract = "tokenscope.first_party_binary_inventory/v1"
        entries = @(
            [ordered]@{
                relativePath = "TokenScope.Evil.dll"
                sha256 = (Get-FileHash -LiteralPath $evilBinary -Algorithm SHA256).Hash.ToLowerInvariant()
                project = "TokenScope.App"
            }
        )
    }
    Write-Utf8NoBom -Path $evilManifest -Content (($evilDocument | ConvertTo-Json -Depth 5) + "`n")
    Assert-Throws -Description "TokenScope wildcard pseudo-first-party binary" `
        -Pattern 'outside the controlled App/CLI output allowlist' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "evil-first-party.md") `
                -PublishRoot $evilRoot -FirstPartyManifestPath $evilManifest
        }
    Assert-Throws -Description "First-party manifest without a publish tree" `
        -Pattern '\-FirstPartyManifestPath requires \-PublishRoot' `
        -Action {
            & $generator -OutputPath (Join-Path $temporaryRoot "manifest-no-publish.md") `
                -FirstPartyManifestPath $evilManifest
        }

    $selfContainedRoot = Join-Path $temporaryRoot "self-contained-publish"
    [IO.Directory]::CreateDirectory($selfContainedRoot) | Out-Null
    $dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source
    Copy-Item -LiteralPath $dotnetPath -Destination (Join-Path $selfContainedRoot "dotnet.exe")
    $selfContainedNotice = Join-Path $temporaryRoot "self-contained-notice.md"
    & $generator -OutputPath $selfContainedNotice -PublishRoot $selfContainedRoot -SelfContained | Out-Null
    $selfContainedContent = Get-Content -LiteralPath $selfContainedNotice -Raw -Encoding UTF8
    Assert-True ($selfContainedContent -match '(?m)^## Bundled Microsoft \.NET runtime$') `
        "Self-contained .NET legal text is absent."
    Assert-True ($selfContainedContent -match 'dotnet LICENSE\.txt \(SHA-256') `
        "Self-contained dotnet LICENSE hash is absent."
    Assert-True ($selfContainedContent -match 'dotnet ThirdPartyNotices\.txt \(SHA-256') `
        "Self-contained dotnet ThirdPartyNotices hash is absent."

    Write-Output "Third-party notice contract passed: dual NuGet hash chains, signed content verification, 10 tracked locks, 9 external packages, deterministic offline output, archive-bound legal/binary evidence, pinned Windows SDK targeting-pack provenance, source-manifest mode, controlled first-party provenance, native/runtime inventory, and fail-closed tamper/license checks."
}
finally {
    $resolvedTemporaryRoot = [IO.Path]::GetFullPath($temporaryRoot)
    if ($resolvedTemporaryRoot.StartsWith($temporaryBase + "\", [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $resolvedTemporaryRoot)) {
        Remove-Item -LiteralPath $resolvedTemporaryRoot -Recurse -Force
    }
}
