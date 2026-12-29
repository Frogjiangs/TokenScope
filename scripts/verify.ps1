[CmdletBinding()]
param(
    [ValidateSet("focused", "public-beta", "full")]
    [string]$Profile = "focused",

    [string]$SummaryPath = "",

    [switch]$SkipRestore,

    [switch]$ListOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
if (Test-Path Variable:PSNativeCommandUseErrorActionPreference) {
    $PSNativeCommandUseErrorActionPreference = $false
}

$repositoryRoot = [System.IO.Path]::GetFullPath(
    (Join-Path $PSScriptRoot ".."))
$powerShellExecutable = if (Get-Command pwsh -ErrorAction SilentlyContinue) {
    "pwsh"
}
else {
    "powershell"
}
$solutionPath = Join-Path $repositoryRoot "TokenScope.sln"
$globalJsonPath = Join-Path $repositoryRoot "global.json"
$nugetConfigPath = Join-Path $repositoryRoot "NuGet.Config"
$appScriptPath = Join-Path $repositoryRoot "src\TokenScope.App\wwwroot\app.js"
$uiStaticSpecPath = Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\ui-static.spec.mjs"
$desktopStaticSpecPath =
    Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\desktop-static.spec.mjs"
$apiSmokeSpecPath =
    Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\api-smoke.spec.mjs"
$runtimeAccuracySpecPath =
    Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\runtime-accuracy.spec.mjs"
$publicDemoFixturePath =
    Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\generate-public-demo-fixture.mjs"
$foregroundBrowserGatePath =
    Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\run-foreground-browser-gate.mjs"
$architectureGuardPath =
    Join-Path $repositoryRoot "tools\ci\Test-ArchitectureBoundaries.ps1"
$sbomContractPath =
    Join-Path $repositoryRoot "tools\ci\Test-NuGetLockSbom.ps1"
$resourceBudgetContractPath =
    Join-Path $repositoryRoot "tests\test-resource-budget-contract.ps1"
$sourceSnapshotContractPath =
    Join-Path $repositoryRoot "packaging\Test-SourceSnapshotContract.ps1"
$thirdPartyNoticeContractPath =
    Join-Path $repositoryRoot "tools\ci\Test-ThirdPartyNotices.ps1"
# A-42 / r47 PR-3: v1 capacity contracts, unified forecast UI regressions (forecast-ui,
# anthropic-forecast, unified-forecast-contract), and historical v0.4/v036 baselines
# preserved under tests/TokenScope.Ui.Specs/history/.
$forecastUiSpecs = @(
    "forecast-ui", "anthropic-forecast", "unified-forecast-contract"
)
$dashboardSpecs = @(
    "openai-capacity", "anthropic-capacity", "anthropic-ledger",
    "forecast-ui", "anthropic-forecast", "unified-forecast-contract",
    "t3-source-ui", "today-subagents", "dashboard-shell", "history-ui", "speed-ui", "chart-readouts-ui"
)

$requiredFiles = @(
    $solutionPath,
    $globalJsonPath,
    $nugetConfigPath,
    $appScriptPath,
    $uiStaticSpecPath,
    $desktopStaticSpecPath,
    $apiSmokeSpecPath,
    $runtimeAccuracySpecPath,
    $publicDemoFixturePath,
    $foregroundBrowserGatePath,
    $architectureGuardPath,
    $sbomContractPath
)
if ($Profile -ne "focused") {
    $requiredFiles += @(
        $resourceBudgetContractPath,
        $sourceSnapshotContractPath,
        $thirdPartyNoticeContractPath
    )
    foreach ($name in $forecastUiSpecs) {
        $requiredFiles += Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\$name.spec.mjs"
    }
}
if ($Profile -eq "full") {
    foreach ($name in $dashboardSpecs) {
        $specPath = Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\$name.spec.mjs"
        if ($requiredFiles -notcontains $specPath) {
            $requiredFiles += $specPath
        }
    }
}
foreach ($requiredFile in $requiredFiles) {
    if (-not (Test-Path -LiteralPath $requiredFile -PathType Leaf)) {
        throw "Required verification input is missing: $requiredFile"
    }
}

$expectedSdkVersion = (
    Get-Content -LiteralPath $globalJsonPath -Raw -Encoding UTF8 |
        ConvertFrom-Json
).sdk.version
if ([string]::IsNullOrWhiteSpace($expectedSdkVersion)) {
    throw "global.json does not declare sdk.version."
}

function New-VerificationStep {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,

        [Parameter(Mandatory = $true)]
        [string]$Executable,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [string[]]$Requires = @()
    )

    [pscustomobject][ordered]@{
        name = $Name
        executable = $Executable
        arguments = @($Arguments)
        requires = @($Requires)
    }
}

function New-SpecStep {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,

        [Parameter(Mandatory = $true)]
        [string]$Project,

        [string[]]$Filters = @()
    )

    $arguments = @(
        "run",
        "--project",
        $Project,
        "-c",
        "Release",
        "--no-build"
    )
    if ($Filters.Count -gt 0) {
        $arguments += "--"
        $arguments += $Filters
    }

    New-VerificationStep `
        -Name $Name `
        -Executable "dotnet" `
        -Arguments $arguments `
        -Requires @("release-build")
}

function Format-Command {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Executable,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    $displayArguments = foreach ($argument in $Arguments) {
        if ($argument -match "[\s`"]") {
            '"' + $argument.Replace('"', '\"') + '"'
        }
        else {
            $argument
        }
    }
    (@($Executable) + @($displayArguments)) -join " "
}

$steps = [System.Collections.Generic.List[object]]::new()
[void]$steps.Add((
    New-VerificationStep `
        -Name "dotnet-version" `
        -Executable "dotnet" `
        -Arguments @("--version")
))
[void]$steps.Add((
    New-VerificationStep `
        -Name "node-version" `
        -Executable "node" `
        -Arguments @("--version")
))

if (-not $SkipRestore) {
    [void]$steps.Add((
        New-VerificationStep `
            -Name "locked-restore" `
            -Executable "dotnet" `
            -Arguments @(
                "restore",
                $solutionPath,
                "--locked-mode",
                "--configfile",
                $nugetConfigPath
            ) `
            -Requires @("dotnet-version")
    ))
}

$buildRequirements = @("dotnet-version")
if (-not $SkipRestore) {
    $buildRequirements += "locked-restore"
}
[void]$steps.Add((
    New-VerificationStep `
        -Name "release-build" `
        -Executable "dotnet" `
        -Arguments @(
            "build",
            $solutionPath,
            "-c",
            "Release",
            "--no-restore"
        ) `
        -Requires $buildRequirements
))
[void]$steps.Add((
    New-VerificationStep `
        -Name "architecture-boundaries" `
        -Executable $powerShellExecutable `
        -Arguments @("-NoProfile", "-File", $architectureGuardPath) `
        -Requires @("release-build")
))
[void]$steps.Add((
    New-VerificationStep `
        -Name "nuget-lock-sbom-contract" `
        -Executable $powerShellExecutable `
        -Arguments @("-NoProfile", "-File", $sbomContractPath) `
        -Requires @("release-build")
))

$coreSpecs = "tests\TokenScope.Specs\TokenScope.Specs.csproj"
$usageSpecs = "tests\TokenScope.UsageSpecs\TokenScope.UsageSpecs.csproj"
$analyticsSpecs = "tests\TokenScope.AnalyticsSpecs\TokenScope.AnalyticsSpecs.csproj"
$historySpecs = "tests\TokenScope.History.Specs\TokenScope.History.Specs.csproj"
$otelSpecs = "tests\TokenScope.OtelSpecs\TokenScope.OtelSpecs.csproj"
$reliabilitySpecs =
    "tests\TokenScope.ReliabilitySpecs\TokenScope.ReliabilitySpecs.csproj"
$appSpecs = "tests\TokenScope.App.Specs\TokenScope.App.Specs.csproj"

$focusedCoreFilters = @(
    "Native and Web session read models share one project identity contract",
    "Session catalog paginates, sorts, aliases, and filters tags in SQLite",
    "Copied logical token events contribute exact usage only once"
)
$focusedUsageFilters = @(
    "fork sessions do not inflate root counts or cumulative provider/project totals",
    "historical ghosts do not inflate content children or usage dimensions",
    "linked Git worktrees aggregate only through one reliable repository identity"
)
$focusedHistoryFilters = @(
    "Token flow exposes exact coverage for custom and all-history windows",
    "Fork replay deduplicates copied prefix across checkpoint restart",
    "Access-denied history subtrees are isolated, retried, and recovered"
)
$focusedReliabilityFilters = @(
    "schema v8 classifies superseded and legacy-unknown audit evidence without changing exact totals",
    "session titles are derived from the earliest nonempty user line",
    "fork titles never inherit a parent user message",
    "collector isolates and recovers an access-denied subtree"
)
$publicBetaReliabilityFilters = @(
    $focusedReliabilityFilters
    "dashboard host falls back atomically when its stable port is occupied"
    "database repair is dry-run first and applies a verified backup"
    "accounting shadow rebuild is deterministic idempotent conserved and fully attributed"
    "local API requires a header token and disables caching"
    "status and doctor CLI are strictly read-only and fail closed"
    "support summary is authenticated and redacts private diagnostics"
    "runtime operation metrics stay bounded and separate failures"
    "source doctor coalesces concurrent inspections and recovers after cancellation and failure"
)

switch ($Profile) {
    "focused" {
        [void]$steps.Add((
            New-SpecStep `
                -Name "core-focused-specs" `
                -Project $coreSpecs `
                -Filters $focusedCoreFilters
        ))
        [void]$steps.Add((
            New-SpecStep `
                -Name "usage-focused-specs" `
                -Project $usageSpecs `
                -Filters $focusedUsageFilters
        ))
        [void]$steps.Add((
            New-SpecStep `
                -Name "history-focused-specs" `
                -Project $historySpecs `
                -Filters $focusedHistoryFilters
        ))
        [void]$steps.Add((
            New-SpecStep `
                -Name "reliability-focused-specs" `
                -Project $reliabilitySpecs `
                -Filters $focusedReliabilityFilters
        ))
    }
    "public-beta" {
        [void]$steps.Add((
            New-SpecStep -Name "core-specs" -Project $coreSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "usage-specs" -Project $usageSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "analytics-specs" -Project $analyticsSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "history-specs" -Project $historySpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "otel-specs" -Project $otelSpecs
        ))
        [void]$steps.Add((
            New-SpecStep `
                -Name "reliability-public-beta-specs" `
                -Project $reliabilitySpecs `
                -Filters $publicBetaReliabilityFilters
        ))
        [void]$steps.Add((
            New-SpecStep -Name "app-specs" -Project $appSpecs
        ))
    }
    "full" {
        [void]$steps.Add((
            New-SpecStep -Name "core-specs" -Project $coreSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "usage-specs" -Project $usageSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "analytics-specs" -Project $analyticsSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "history-specs" -Project $historySpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "otel-specs" -Project $otelSpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "reliability-specs" -Project $reliabilitySpecs
        ))
        [void]$steps.Add((
            New-SpecStep -Name "app-specs" -Project $appSpecs
        ))
    }
}

if ($Profile -ne "focused") {
    [void]$steps.Add((
        New-VerificationStep `
            -Name "resource-budget-contract" `
            -Executable $powerShellExecutable `
            -Arguments @("-NoProfile", "-File", $resourceBudgetContractPath)
    ))
    [void]$steps.Add((
        New-VerificationStep `
            -Name "source-snapshot-contract" `
            -Executable $powerShellExecutable `
            -Arguments @("-NoProfile", "-File", $sourceSnapshotContractPath)
    ))
    [void]$steps.Add((
        New-VerificationStep `
            -Name "third-party-notice-contract" `
            -Executable $powerShellExecutable `
            -Arguments @("-NoProfile", "-File", $thirdPartyNoticeContractPath)
    ))
}

[void]$steps.Add((
    New-VerificationStep `
        -Name "app-js-syntax" `
        -Executable "node" `
        -Arguments @("--check", $appScriptPath) `
        -Requires @("node-version")
))
[void]$steps.Add((
    New-VerificationStep `
        -Name "web-static-specs" `
        -Executable "node" `
        -Arguments @($uiStaticSpecPath) `
        -Requires @("node-version")
))
[void]$steps.Add((
    New-VerificationStep `
        -Name "desktop-static-specs" `
        -Executable "node" `
        -Arguments @($desktopStaticSpecPath) `
        -Requires @("node-version")
))

if ($Profile -ne "focused") {
    [void]$steps.Add((
        New-VerificationStep `
            -Name "public-demo-fixture-syntax" `
            -Executable "node" `
            -Arguments @("--check", $publicDemoFixturePath) `
            -Requires @("node-version")
    ))
    [void]$steps.Add((
        New-VerificationStep `
            -Name "api-smoke-specs" `
            -Executable "node" `
            -Arguments @($apiSmokeSpecPath) `
            -Requires @("node-version", "release-build")
    ))
    [void]$steps.Add((
        New-VerificationStep `
            -Name "runtime-accuracy-specs" `
            -Executable "node" `
            -Arguments @($runtimeAccuracySpecPath) `
            -Requires @("node-version", "release-build")
    ))
}

if ($Profile -eq "public-beta") {
    foreach ($name in $forecastUiSpecs) {
        [void]$steps.Add((
            New-VerificationStep `
                -Name "$name-specs" `
                -Executable "node" `
                -Arguments @("--unhandled-rejections=strict", (Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\$name.spec.mjs")) `
                -Requires @("node-version")
        ))
    }
}

if ($Profile -eq "full") {
    foreach ($name in $dashboardSpecs) {
        $specArgs = if ($forecastUiSpecs -contains $name) {
            @("--unhandled-rejections=strict", (Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\$name.spec.mjs"))
        }
        else {
            @((Join-Path $repositoryRoot "tests\TokenScope.Ui.Specs\$name.spec.mjs"))
        }
        [void]$steps.Add((
            New-VerificationStep `
                -Name "$name-specs" `
                -Executable "node" `
                -Arguments $specArgs `
                -Requires @("node-version")
        ))
    }
    [void]$steps.Add((
        New-VerificationStep `
            -Name "foreground-browser-gate" `
            -Executable "node" `
            -Arguments @(
                $foregroundBrowserGatePath,
                "--skip-build"
            ) `
            -Requires @("node-version", "release-build")
    ))
}

$startedAt = [DateTimeOffset]::UtcNow
$plan = @($steps | ForEach-Object {
    [pscustomobject][ordered]@{
        name = $_.name
        command = Format-Command `
            -Executable $_.executable `
            -Arguments $_.arguments
        requires = @($_.requires)
    }
})

if ($ListOnly) {
    $planSummary = [pscustomobject][ordered]@{
        schemaVersion = 1
        mode = "plan"
        profile = $Profile
        repositoryRoot = $repositoryRoot
        expectedSdkVersion = $expectedSdkVersion
        skipRestore = [bool]$SkipRestore
        steps = $plan
    }
    $planJson = $planSummary | ConvertTo-Json -Depth 8
    if (-not [string]::IsNullOrWhiteSpace($SummaryPath)) {
        $planSummaryPath = if ([System.IO.Path]::IsPathRooted($SummaryPath)) {
            [System.IO.Path]::GetFullPath($SummaryPath)
        }
        else {
            [System.IO.Path]::GetFullPath(
                (Join-Path $repositoryRoot $SummaryPath))
        }
        $planDirectory = Split-Path -Parent $planSummaryPath
        [void][System.IO.Directory]::CreateDirectory($planDirectory)
        [System.IO.File]::WriteAllText(
            $planSummaryPath,
            $planJson,
            [System.Text.UTF8Encoding]::new($false))
    }
    Write-Output $planJson
    exit 0
}

$resolvedSummaryPath = if (
    -not [string]::IsNullOrWhiteSpace($SummaryPath)
) {
    if ([System.IO.Path]::IsPathRooted($SummaryPath)) {
        [System.IO.Path]::GetFullPath($SummaryPath)
    }
    else {
        [System.IO.Path]::GetFullPath(
            (Join-Path $repositoryRoot $SummaryPath))
    }
}
else {
    $runDirectory = Join-Path (
        Join-Path ([System.IO.Path]::GetTempPath()) "TokenScopeVerify"
    ) ([Guid]::NewGuid().ToString("N"))
    Join-Path $runDirectory "summary.json"
}

$artifactDirectory = Split-Path -Parent $resolvedSummaryPath
$logsDirectory = Join-Path $artifactDirectory "logs"
[void][System.IO.Directory]::CreateDirectory($logsDirectory)

function Invoke-VerificationStep {
    param(
        [Parameter(Mandatory = $true)]
        [object]$Step
    )

    $stepStartedAt = [DateTimeOffset]::UtcNow
    $safeName = $Step.name -replace "[^a-zA-Z0-9._-]", "-"
    $logPath = Join-Path $logsDirectory ($safeName + ".log")
    $outputLines = @()
    $exitCode = 1

    try {
        Push-Location -LiteralPath $repositoryRoot
        try {
            $previousErrorActionPreference = $ErrorActionPreference
            $ErrorActionPreference = "Continue"
            try {
                $outputLines = @(
                    & $Step.executable @($Step.arguments) 2>&1 |
                        ForEach-Object { $_.ToString() }
                )
                $exitCode = $LASTEXITCODE
                if ($null -eq $exitCode) {
                    $exitCode = 0
                }
            }
            finally {
                $ErrorActionPreference = $previousErrorActionPreference
            }
        }
        finally {
            Pop-Location
        }
    }
    catch {
        $outputLines = @($_.Exception.Message)
        $exitCode = 127
    }

    [System.IO.File]::WriteAllLines(
        $logPath,
        [string[]]$outputLines,
        [System.Text.UTF8Encoding]::new($false))

    $resultLine = @(
        $outputLines |
            Where-Object { $_ -match "^RESULT\s" } |
            Select-Object -Last 1
    )
    $failureTail = @()
    if ($exitCode -ne 0) {
        $failureTail = @($outputLines | Select-Object -Last 12)
    }

    $completedAt = [DateTimeOffset]::UtcNow
    [pscustomobject][ordered]@{
        name = $Step.name
        command = Format-Command `
            -Executable $Step.executable `
            -Arguments $Step.arguments
        status = if ($exitCode -eq 0) { "passed" } else { "failed" }
        exitCode = [int]$exitCode
        startedAtUtc = $stepStartedAt.ToString("O")
        durationMs = [long](
            ($completedAt - $stepStartedAt).TotalMilliseconds)
        resultLine = if ($resultLine.Count -gt 0) {
            [string]$resultLine[0]
        }
        else {
            $null
        }
        logPath = $logPath
        failureTail = $failureTail
    }
}

$results = [System.Collections.Generic.List[object]]::new()
$statusByName = @{}
foreach ($step in $steps) {
    $failedRequirements = @(
        $step.requires |
            Where-Object {
                -not $statusByName.ContainsKey($_) -or
                $statusByName[$_] -ne "passed"
            }
    )
    if ($failedRequirements.Count -gt 0) {
        $skippedResult = [pscustomobject][ordered]@{
            name = $step.name
            command = Format-Command `
                -Executable $step.executable `
                -Arguments $step.arguments
            status = "skipped"
            exitCode = $null
            startedAtUtc = $null
            durationMs = 0
            resultLine = $null
            logPath = $null
            failureTail = @(
                "Blocked by: " + ($failedRequirements -join ", ")
            )
        }
        [void]$results.Add($skippedResult)
        $statusByName[$step.name] = "skipped"
        continue
    }

    $result = Invoke-VerificationStep -Step $step
    if (
        $step.name -eq "dotnet-version" -and
        $result.status -eq "passed"
    ) {
        $observedVersion = (
            Get-Content -LiteralPath $result.logPath -Raw -Encoding UTF8
        ).Trim()
        if ($observedVersion -ne $expectedSdkVersion) {
            $result.status = "failed"
            $result.exitCode = 3
            $result.failureTail = @(
                "SDK mismatch: expected $expectedSdkVersion, observed $observedVersion."
            )
        }
    }

    [void]$results.Add($result)
    $statusByName[$step.name] = $result.status
}

$completedAt = [DateTimeOffset]::UtcNow
$passed = @($results | Where-Object { $_.status -ne "passed" }).Count -eq 0
$summary = [pscustomobject][ordered]@{
    schemaVersion = 1
    mode = "verification"
    profile = $Profile
    repositoryRoot = $repositoryRoot
    expectedSdkVersion = $expectedSdkVersion
    skipRestore = [bool]$SkipRestore
    startedAtUtc = $startedAt.ToString("O")
    completedAtUtc = $completedAt.ToString("O")
    durationMs = [long](($completedAt - $startedAt).TotalMilliseconds)
    passed = $passed
    counts = [pscustomobject][ordered]@{
        total = $results.Count
        passed = @($results | Where-Object { $_.status -eq "passed" }).Count
        failed = @($results | Where-Object { $_.status -eq "failed" }).Count
        skipped = @($results | Where-Object { $_.status -eq "skipped" }).Count
    }
    summaryPath = $resolvedSummaryPath
    steps = @($results)
}

$summaryJson = $summary | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText(
    $resolvedSummaryPath,
    $summaryJson,
    [System.Text.UTF8Encoding]::new($false))
Write-Output $summaryJson

if ($passed) {
    exit 0
}
exit 1
