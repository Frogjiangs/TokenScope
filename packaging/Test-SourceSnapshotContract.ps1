[CmdletBinding(PositionalBinding = $false)]
param()

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Test-InstallerLiveRuntimeExclusionContract {
    param([Parameter(Mandatory = $true)][string]$ScriptText)

    $contractTokens = $null
    $contractErrors = $null
    $contractAst = [System.Management.Automation.Language.Parser]::ParseInput(
        $ScriptText,
        [ref]$contractTokens,
        [ref]$contractErrors)
    if ($contractErrors.Count -gt 0) {
        return $false
    }

    $assignments = @($contractAst.FindAll(
        {
            param($node)
            $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                $node.Left -is [System.Management.Automation.Language.VariableExpressionAst] -and
                $node.Left.VariablePath.UserPath -eq
                    "expectedLiveRuntimeExclusions"
        },
        $true))
    if ($assignments.Count -ne 1) {
        return $false
    }

    $observed = @($assignments[0].Right.FindAll(
        {
            param($node)
            $node -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
                $node.Parent -is [System.Management.Automation.Language.ArrayLiteralAst]
        },
        $true) | ForEach-Object { $_.Value } | Sort-Object)
    $expected = @(
        "runtime.log",
        "runtime.log.previous",
        "tokenscope.db",
        "tokenscope.db-shm",
        "tokenscope.db-wal",
        "tokenscope.db.writer.lock",
        "WebView2"
    ) | Sort-Object
    return $observed.Count -eq $expected.Count -and
        [string]::Join("`n", $observed).Equals(
            [string]::Join("`n", $expected),
            [System.StringComparison]::OrdinalIgnoreCase)
}

$publishScriptPath = Join-Path $PSScriptRoot "Publish-Portable.ps1"
$portableTestScriptPath = Join-Path $PSScriptRoot "Test-Portable.ps1"
$installerScriptPath = Join-Path $PSScriptRoot "Build-Installer.ps1"
$portableReadmePath = Join-Path $PSScriptRoot "README-portable.txt"
$tokens = $null
$parseErrors = $null
$publishAst = [System.Management.Automation.Language.Parser]::ParseFile(
    $publishScriptPath,
    [ref]$tokens,
    [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    throw "Publish-Portable.ps1 does not parse: $($parseErrors -join '; ')"
}

$requiredFunctions = @(
    "Get-RecordedSourceRevision",
    "Assert-CleanSourceTree",
    "Get-GitRevisionTreeEntries",
    "Export-GitBlob",
    "New-FirstPartyBinaryManifest")
foreach ($functionName in $requiredFunctions) {
    $functionAsts = @($publishAst.FindAll(
        {
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq $functionName
        },
        $true))
    if ($functionAsts.Count -ne 1) {
        throw "Expected exactly one production function named $functionName."
    }
    . ([scriptblock]::Create($functionAsts[0].Extent.Text))
}

$publishText = [System.IO.File]::ReadAllText($publishScriptPath)
$guardIndex = $publishText.IndexOf('$sourceTreeState = Assert-CleanSourceTree')
$releaseMutationIndex = $publishText.IndexOf(
    'New-Item -ItemType Directory -Path $releaseRoot')
if ($guardIndex -lt 0 -or
    $releaseMutationIndex -lt 0 -or
    $guardIndex -ge $releaseMutationIndex) {
    throw "The clean-tree guard must run before the release root is created."
}
if ($publishText -match '\$snapshotSourceFiles\s*=\s*Get-ChildItem\s+-LiteralPath\s+\$projectRoot') {
    throw "Portable publishing must not enumerate the working tree for source snapshot input."
}
$portableTestText = [System.IO.File]::ReadAllText($portableTestScriptPath)
if ($portableTestText -notmatch '\$provenance\.sourceTreeState\s+-ne\s+"clean"' -or
    $portableTestText -match 'dirty_snapshot') {
    throw "Portable verification must accept only clean source provenance."
}
$installerText = [System.IO.File]::ReadAllText($installerScriptPath)
if ($installerText -notmatch '\$verification\.sourceTreeState\s+-ne\s+"clean"' -or
    $installerText -match 'dirty_snapshot') {
    throw "Installer assembly must accept only clean source provenance."
}
if (-not (Test-InstallerLiveRuntimeExclusionContract $installerText)) {
    throw "Installer assembly must require the exact live-runtime exclusion set."
}
$installerExclusionMutation = [regex]::Replace(
    $installerText,
    '(?m)^[ \t]*"tokenscope\.db\.writer\.lock",[ \t]*\r?\n',
    '    # tokenscope.db.writer.lock remains mentioned outside the array.' +
        [Environment]::NewLine)
if ($installerExclusionMutation.Equals(
        $installerText,
        [System.StringComparison]::Ordinal) -or
    (Test-InstallerLiveRuntimeExclusionContract $installerExclusionMutation)) {
    throw "Installer exclusion contract did not reject a comment-only writer-lock mention."
}

foreach ($requiredPublishContract in @(
        'src\TokenScope.Cli\TokenScope.Cli.csproj',
        '--framework", $cliPublishFramework',
        'cli_target_framework=$cliPublishFramework',
        'Merge-ClosedWorldFileTree',
        'CLI publish conflicts with different shared payload content',
        'TokenScope.Cli.exe',
        'TokenScope.Cli.dll',
        'TokenScope.Cli.deps.json',
        'TokenScope.Cli.runtimeconfig.json',
        'FIRST-PARTY-BINARIES.json',
        'tokenscope.first_party_binary_inventory/v1',
        'FirstPartyManifestPath',
        'SourceManifestPath',
        'tools\ci\New-ThirdPartyNotices.ps1',
        'tokenscope.third_party_notices/v1',
        'tokenscope.portable-provenance/v2',
        'TokenScope.PortablePublishLog.v2')) {
    if (-not $publishText.Contains($requiredPublishContract)) {
        throw "Portable publishing is missing the CLI contract: $requiredPublishContract"
    }
}
foreach ($requiredPortableTestContract in @(
        'tokenscope.portable-verification/v3',
        'archiveContainsCli',
        'cliMissingStatusExitCode',
        'cliStatusExitCode',
        'cliDoctorExitCode',
        'cliReadOnlyContractPassed',
        'cli_target_framework',
        'net8.0-windows10.0.19041.0',
        'cliDataTreeFileHashMtimeSizeUnchanged',
        'thirdPartyNoticesRegeneratedByteIdentical',
        'firstPartyBinaryManifestExactMatch',
        'FirstPartyManifestPath',
        'SourceManifestPath',
        'regenerated-THIRD-PARTY-NOTICES.md',
        'database_missing')) {
    if (-not $portableTestText.Contains($requiredPortableTestContract)) {
        throw "Portable verification is missing the CLI contract: $requiredPortableTestContract"
    }
}
foreach ($requiredInstallerContract in @(
        'tokenscope.portable-verification/v3',
        'archiveContainsCli',
        'cliRequiredFileCount',
        'cliReadOnlyContractPassed',
        'cliDataTreeFileHashMtimeSizeUnchanged',
        'thirdPartyNoticesRegeneratedByteIdentical',
        'firstPartyBinaryManifestExactMatch',
        'FIRST-PARTY-BINARIES.json')) {
    if (-not $installerText.Contains($requiredInstallerContract)) {
        throw "Installer assembly is missing the CLI gate: $requiredInstallerContract"
    }
}
$portableReadmeText = [System.IO.File]::ReadAllText(
    $portableReadmePath,
    [System.Text.Encoding]::UTF8)
foreach ($requiredReadmeContract in @(
        '.\TokenScope.Cli.exe status',
        '.\TokenScope.Cli.exe doctor')) {
    if (-not $portableReadmeText.Contains($requiredReadmeContract)) {
        throw "Portable README is missing the CLI contract: $requiredReadmeContract"
    }
}
if ($portableReadmeText -notmatch '(?m)^-[^\r\n]*0 [^\r\n]*1 [^\r\n]*2 [^\r\n]*64 [^\r\n]*\r?$') {
    throw "Portable README is missing the ordered 0/1/2/64 exit-code contract."
}

$tempBase = [System.IO.Path]::GetFullPath(
    [System.IO.Path]::GetTempPath()).TrimEnd('\')
$testRoot = Join-Path $tempBase (
    "tokenscope-source-contract-$([System.Guid]::NewGuid().ToString('N'))")
New-Item -ItemType Directory -Path $testRoot | Out-Null
$resolvedTestRoot = [System.IO.Path]::GetFullPath($testRoot).TrimEnd('\')
if (-not $resolvedTestRoot.StartsWith(
    $tempBase + "\",
    [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Source snapshot contract test root escaped the temporary directory."
}

try {
    $repositoryRoot = Join-Path $resolvedTestRoot "repository"
    $snapshotRoot = Join-Path $resolvedTestRoot "snapshot"
    New-Item -ItemType Directory -Path $repositoryRoot | Out-Null
    New-Item -ItemType Directory -Path $snapshotRoot | Out-Null

    & git -C $repositoryRoot init --quiet
    if ($LASTEXITCODE -ne 0) {
        throw "Could not initialize the source snapshot contract repository."
    }
    & git -C $repositoryRoot config user.name "TokenScope Contract"
    & git -C $repositoryRoot config user.email "contract@example.invalid"
    & git -C $repositoryRoot config core.autocrlf false
    [System.IO.File]::WriteAllText(
        (Join-Path $repositoryRoot ".gitignore"),
        "ignored.canary`n",
        [System.Text.UTF8Encoding]::new($false))
    [System.IO.File]::WriteAllText(
        (Join-Path $repositoryRoot "tracked.txt"),
        "tracked blob`n",
        [System.Text.UTF8Encoding]::new($false))
    & git -C $repositoryRoot add -- ".gitignore" "tracked.txt"
    & git -C $repositoryRoot commit --quiet -m "source snapshot fixture"
    if ($LASTEXITCODE -ne 0) {
        throw "Could not commit the source snapshot contract fixture."
    }

    $ignoredCanaryPath = Join-Path $repositoryRoot "ignored.canary"
    [System.IO.File]::WriteAllText(
        $ignoredCanaryPath,
        "canary content must not be read",
        [System.Text.UTF8Encoding]::new($false))
    $sourceTreeState = Assert-CleanSourceTree -ProjectRoot $repositoryRoot
    if ($sourceTreeState -ne "clean") {
        throw "An ignored local canary must not make the tracked source tree dirty."
    }

    $sourceRevision = Get-RecordedSourceRevision -ProjectRoot $repositoryRoot
    $sourceEntries = @(Get-GitRevisionTreeEntries `
        -ProjectRoot $repositoryRoot `
        -Revision $sourceRevision)
    if ($sourceEntries.Count -ne 2 -or
        @($sourceEntries | Where-Object { $_.Path -eq "ignored.canary" }).Count -ne 0) {
        throw "Git tree selection admitted the ignored local canary."
    }

    $gitApplication = @(Get-Command -Name "git" -CommandType Application)[0]
    foreach ($sourceEntry in $sourceEntries) {
        $destinationPath = Join-Path `
            $snapshotRoot `
            $sourceEntry.Path.Replace('/', '\')
        Export-GitBlob `
            -GitPath $gitApplication.Source `
            -ProjectRoot $repositoryRoot `
            -ObjectId $sourceEntry.ObjectId `
            -DestinationPath $destinationPath
        $exportedObjectId = @(& git `
            -C $repositoryRoot `
            hash-object --no-filters -- $destinationPath)
        if ($LASTEXITCODE -ne 0 -or
            $exportedObjectId.Count -ne 1 -or
            $exportedObjectId[0] -ne $sourceEntry.ObjectId) {
            throw "Exported source content differs from its recorded Git blob."
        }
    }
    if (Test-Path -LiteralPath (Join-Path $snapshotRoot "ignored.canary")) {
        throw "The ignored local canary entered the source snapshot."
    }

    $firstPartyRoot = Join-Path $resolvedTestRoot "first-party"
    New-Item -ItemType Directory -Path $firstPartyRoot | Out-Null
    $expectedFirstPartyProjects = [ordered]@{
        "TokenScope.exe" = "TokenScope.App"
        "TokenScope.dll" = "TokenScope.App"
        "TokenScope.Core.dll" = "TokenScope.Core"
        "TokenScope.Cli.exe" = "TokenScope.Cli"
        "TokenScope.Cli.dll" = "TokenScope.Cli"
    }
    foreach ($binaryName in $expectedFirstPartyProjects.Keys) {
        [System.IO.File]::WriteAllText(
            (Join-Path $firstPartyRoot $binaryName),
            "fixture:$binaryName",
            [System.Text.UTF8Encoding]::new($false))
    }
    $firstPartyManifestPath = Join-Path `
        $firstPartyRoot `
        "FIRST-PARTY-BINARIES.json"
    $firstPartyManifestResult = New-FirstPartyBinaryManifest `
        -PublishRoot $firstPartyRoot `
        -OutputPath $firstPartyManifestPath `
        -SourceRevision "0000000000000000000000000000000000000000"
    $firstPartyManifest = Get-Content `
        -LiteralPath $firstPartyManifestPath `
        -Raw `
        -Encoding UTF8 | ConvertFrom-Json
    $firstPartyEntries = @($firstPartyManifest.entries)
    if ($firstPartyManifest.contract -ne
            "tokenscope.first_party_binary_inventory/v1" -or
        $firstPartyEntries.Count -ne 5 -or
        $firstPartyManifestResult.Entries -ne 5 -or
        $firstPartyManifestResult.Sha256 -ne
            (Get-FileHash -LiteralPath $firstPartyManifestPath -Algorithm SHA256).Hash.ToLowerInvariant()) {
        throw "First-party binary inventory contract is invalid."
    }
    foreach ($firstPartyEntry in $firstPartyEntries) {
        if (-not $expectedFirstPartyProjects.Contains(
                [string]$firstPartyEntry.relativePath) -or
            [string]$firstPartyEntry.project -ne
                $expectedFirstPartyProjects[[string]$firstPartyEntry.relativePath] -or
            [string]$firstPartyEntry.sha256 -ne
                (Get-FileHash `
                    -LiteralPath (Join-Path $firstPartyRoot $firstPartyEntry.relativePath) `
                    -Algorithm SHA256).Hash.ToLowerInvariant()) {
            throw "First-party binary inventory entry is invalid."
        }
    }
    [System.IO.File]::WriteAllText(
        (Join-Path $firstPartyRoot "TokenScope.Evil.dll"),
        "unknown first-party fixture",
        [System.Text.UTF8Encoding]::new($false))
    $unknownFirstPartyBlocked = $false
    try {
        [void](New-FirstPartyBinaryManifest `
            -PublishRoot $firstPartyRoot `
            -OutputPath (Join-Path $firstPartyRoot "SECOND-INVENTORY.json") `
            -SourceRevision "0000000000000000000000000000000000000000")
    }
    catch {
        $unknownFirstPartyBlocked = $_.Exception.Message -like (
            "*unknown TokenScope first-party binary: TokenScope.Evil.dll*")
    }
    if (-not $unknownFirstPartyBlocked) {
        throw "An unknown TokenScope.Evil.dll binary was not rejected."
    }

    [System.IO.File]::WriteAllText(
        (Join-Path $repositoryRoot "untracked.canary"),
        "dirty",
        [System.Text.UTF8Encoding]::new($false))
    $dirtyTreeBlocked = $false
    try {
        [void](Assert-CleanSourceTree -ProjectRoot $repositoryRoot)
    }
    catch {
        $dirtyTreeBlocked = $_.Exception.Message -like (
            "*requires a clean Git working tree*")
    }
    if (-not $dirtyTreeBlocked) {
        throw "An untracked source file did not block portable publishing."
    }

    Write-Output "Source snapshot contract passed."
}
finally {
    if (Test-Path -LiteralPath $resolvedTestRoot) {
        Remove-Item -LiteralPath $resolvedTestRoot -Recurse -Force
    }
}
