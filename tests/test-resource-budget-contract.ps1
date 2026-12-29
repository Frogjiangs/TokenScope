[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (Test-Path Variable:PSNativeCommandUseErrorActionPreference) {
    $PSNativeCommandUseErrorActionPreference = $false
}

$samplerPath = Join-Path $PSScriptRoot 'sample-tokenscope-resource-tree.ps1'
if (-not (Test-Path -LiteralPath $samplerPath -PathType Leaf)) {
    throw "Resource sampler is missing: $samplerPath"
}

$powerShellExecutable = (Get-Process -Id $PID).Path
$temporaryBase = [System.IO.Path]::GetFullPath(
    [System.IO.Path]::GetTempPath())
$temporaryRoot = Join-Path $temporaryBase (
    'TokenScopeResourceBudgetContract-' + [Guid]::NewGuid().ToString('N'))
$ownedFixtures = [System.Collections.Generic.List[object]]::new()

function Assert-Contract {
    param(
        [bool]$Condition,
        [string]$Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

function Invoke-SamplerCommand {
    param(
        [string]$Name,
        [string[]]$Arguments,
        [string]$WritePath
    )

    $outputDirectory = Join-Path $temporaryRoot $Name
    $stdoutPath = Join-Path $temporaryRoot ($Name + '.stdout.log')
    $stderrPath = Join-Path $temporaryRoot ($Name + '.stderr.log')
    $sampler = Start-Process -FilePath $powerShellExecutable `
        -ArgumentList $Arguments -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    try {
        $null = $sampler.Handle
        $sampler.WaitForExit()
        $exitCode = $sampler.ExitCode
    }
    finally {
        $sampler.Dispose()
    }
    $output = @(Get-Content -LiteralPath $stdoutPath)
    $output += @(Get-Content -LiteralPath $stderrPath)

    $summaryPath = Join-Path $outputDirectory 'summary.json'
    $samplesPath = Join-Path $outputDirectory 'samples.json'
    $runLogPath = Join-Path $outputDirectory 'run.log'
    $summary = if (Test-Path -LiteralPath $summaryPath -PathType Leaf) {
        Get-Content -LiteralPath $summaryPath -Raw -Encoding UTF8 |
            ConvertFrom-Json
    }
    else {
        $null
    }
    $samplesDocument = if (Test-Path -LiteralPath $samplesPath -PathType Leaf) {
        Get-Content -LiteralPath $samplesPath -Raw -Encoding UTF8 |
            ConvertFrom-Json
    }
    else {
        $null
    }

    return [pscustomobject]@{
        exitCode = [int]$exitCode
        output = $output
        summaryPath = $summaryPath
        summary = $summary
        samples = $samplesDocument
        runLogPath = $runLogPath
        writePath = $WritePath
    }
}

function Invoke-SamplerCase {
    param(
        [string]$Name,
        [string[]]$AdditionalArguments,
        [int]$DurationSeconds = 1,
        [int]$TargetLifetimeSeconds = 60,
        [switch]$SpawnChild,
        [switch]$WriteWorkload
    )

    $escapedPowerShellPath = $powerShellExecutable.Replace("'", "''")
    $outputDirectory = Join-Path $temporaryRoot $Name
    $writePath = Join-Path $temporaryRoot ($Name + '-write-workload.bin')
    $escapedWritePath = $writePath.Replace("'", "''")
    $stopName = 'Local\TokenScopeResourceBudgetContract-' +
        [Guid]::NewGuid().ToString('N')
    $waitForStop = @"
`$stopSignal = [System.Threading.EventWaitHandle]::OpenExisting('$stopName')
try {
    [void]`$stopSignal.WaitOne([TimeSpan]::FromSeconds($TargetLifetimeSeconds))
}
finally {
    `$stopSignal.Dispose()
}
"@
    $targetScript = if ($SpawnChild) {
        $childScript = if ($WriteWorkload) {
            @"
`$stopSignal = [System.Threading.EventWaitHandle]::OpenExisting('$stopName')
`$buffer = [byte[]]::new(65536)
`$stream = [System.IO.FileStream]::new(
    '$escapedWritePath',
    [System.IO.FileMode]::Create,
    [System.IO.FileAccess]::Write,
    [System.IO.FileShare]::Read,
    4096,
    [System.IO.FileOptions]::WriteThrough)
try {
    `$deadline = [DateTime]::UtcNow.AddSeconds($TargetLifetimeSeconds)
    while ([DateTime]::UtcNow -lt `$deadline) {
        `$stream.Write(`$buffer, 0, `$buffer.Length)
        `$stream.Flush(`$true)
        if (`$stopSignal.WaitOne(50)) {
            break
        }
    }
}
finally {
    `$stream.Dispose()
    `$stopSignal.Dispose()
}
"@
        }
        else {
            $waitForStop
        }
        $encodedChildScript = [Convert]::ToBase64String(
            [Text.Encoding]::Unicode.GetBytes($childScript))
        @"
`$stopSignal = [System.Threading.EventWaitHandle]::OpenExisting('$stopName')
`$child = `$null
try {
    `$child = Start-Process -FilePath '$escapedPowerShellPath' -ArgumentList @('-NoProfile', '-NonInteractive', '-EncodedCommand', '$encodedChildScript') -WindowStyle Hidden -PassThru
    [void]`$stopSignal.WaitOne([TimeSpan]::FromSeconds($TargetLifetimeSeconds))
}
finally {
    [void]`$stopSignal.Set()
    if (`$null -ne `$child) {
        try {
            if (-not `$child.WaitForExit(5000)) { exit 1 }
        }
        finally {
            `$child.Dispose()
            `$stopSignal.Dispose()
        }
    }
    else {
        `$stopSignal.Dispose()
    }
}
"@
    }
    else {
        $waitForStop
    }
    $encodedTargetScript = [Convert]::ToBase64String(
        [Text.Encoding]::Unicode.GetBytes($targetScript))
    $stopSignal = [System.Threading.EventWaitHandle]::new(
        $false, [System.Threading.EventResetMode]::ManualReset, $stopName)
    try {
        $target = Start-Process `
            -FilePath $powerShellExecutable `
            -ArgumentList @(
                '-NoProfile',
                '-NonInteractive',
                '-EncodedCommand',
                $encodedTargetScript
            ) `
            -WindowStyle Hidden `
            -PassThru
    }
    catch {
        $stopSignal.Dispose()
        throw
    }
    $ownedFixtures.Add([pscustomobject]@{ process = $target; stop = $stopSignal })
    if ($SpawnChild) {
        $childRows = @()
        for ($attempt = 0; $attempt -lt 30; $attempt++) {
            $childRows = @(Get-CimInstance Win32_Process `
                -Filter "ParentProcessId = $($target.Id)" `
                -Property ProcessId)
            if ($childRows.Count -gt 0) {
                break
            }
            Start-Sleep -Milliseconds 100
        }
        if ($childRows.Count -eq 0) {
            throw 'Temporary aggregation target did not start its child.'
        }
        foreach ($childRow in $childRows) {
            try {
                [void](Get-Process -Id ([int]$childRow.ProcessId) -ErrorAction Stop)
            }
            catch {
                throw 'Temporary aggregation child disappeared before sampling.'
            }
        }
    }
    $arguments = @(
        '-NoProfile',
        '-NonInteractive',
        '-File',
        ('"{0}"' -f $samplerPath),
        '-TargetPid',
        $target.Id.ToString(),
        '-ExpectedPath',
        ('"{0}"' -f $powerShellExecutable),
        '-OutputDirectory',
        ('"{0}"' -f $outputDirectory),
        '-DurationSeconds',
        $DurationSeconds.ToString(),
        '-IntervalSeconds',
        '1'
    ) + $AdditionalArguments

    try {
        Invoke-SamplerCommand -Name $Name -Arguments $arguments -WritePath $writePath
    }
    finally {
        [void]$stopSignal.Set()
    }
}

function Invoke-IncompleteSamplerCase {
    param(
        [string]$Name,
        [int]$ValidSamples,
        [switch]$Enforce
    )

    # The nested shell is the whole fixture. Simulate its disappearance at
    # the query boundary instead of racing its startup against a 3 s sleep.
    $arguments = @(
        '-NoProfile', '-NonInteractive', '-File',
        ('"{0}"' -f $missingFixturePath),
        '-Sampler', ('"{0}"' -f $samplerPath),
        '-OutputDirectory', ('"{0}"' -f (Join-Path $temporaryRoot $Name)),
        '-ValidSamples', $ValidSamples.ToString()
    )
    if ($Enforce) {
        $arguments += '-Enforce'
    }
    Invoke-SamplerCommand -Name $Name -Arguments $arguments
}

function Assert-IncompleteArtifacts {
    param(
        [object]$Case,
        [int]$ExpectedValidSamples
    )

    Assert-Contract `
        -Condition (
            $null -ne $Case.samples -and
            (Test-Path -LiteralPath $Case.runLogPath -PathType Leaf) -and
            $Case.summary.requestedDurationSeconds -eq 3 -and
            $Case.summary.intervalSeconds -eq 1 -and
            $Case.summary.requestedSampleCount -eq 3 -and
            $Case.summary.sampleCount -eq 3 -and
            $Case.summary.validSampleCount -eq $ExpectedValidSamples -and
            @($Case.samples.samples | Where-Object targetAlive).Count -eq
                $ExpectedValidSamples -and
            -not $Case.summary.samplingComplete -and
            -not $Case.summary.target.endAlive -and
            -not $Case.summary.passed) `
        -Message 'Incomplete sampling lost its original schedule, artifacts or failure evidence.'

    $log = @(Get-Content -LiteralPath $Case.runLogPath -Encoding UTF8)
    if ($ExpectedValidSamples -eq 0) {
        Assert-Contract `
            -Condition (
                $null -eq $Case.summary.workingSetMiB -and
                $null -eq $Case.summary.privateMiB -and
                $null -eq $Case.summary.cpuPercentNormalized -and
                $null -eq $Case.summary.treeProcessCount -and
                $null -eq $Case.summary.handleCount -and
                $null -eq $Case.summary.threadCount -and
                $log -contains 'averageWorkingSetMiB=unavailable' -and
                $log -contains 'p95PrivateMiB=unavailable' -and
                $log -contains 'maxNormalizedCpuPercent=unavailable' -and
                $log -contains 'maxTreeProcessCount=unavailable' -and
                $log -contains 'p50HandleCount=unavailable' -and
                $log -contains 'p50ThreadCount=unavailable') `
            -Message 'Zero valid samples must leave unavailable distributions in JSON and the log.'
    }
    else {
        Assert-Contract `
            -Condition (
                $null -ne $Case.summary.workingSetMiB -and
                $Case.summary.workingSetMiB.average -gt 0 -and
                $log -notcontains 'averageWorkingSetMiB=unavailable') `
            -Message 'Partial sampling discarded the distribution of its valid observations.'
    }
}

try {
    [void][System.IO.Directory]::CreateDirectory($temporaryRoot)
    $missingFixturePath = Join-Path $temporaryRoot 'missing-samples-fixture.ps1'
    @'
[CmdletBinding()]
param(
    [string]$Sampler,
    [string]$OutputDirectory,
    [int]$ValidSamples,
    [switch]$Enforce
)
$ErrorActionPreference = 'Stop'
$process = Microsoft.PowerShell.Management\Get-Process -Id $PID
$resourceFixture = @{
    processId = $PID
    # The first resource lookup is the genuine baseline, not a timed sample.
    successfulLookups = 1 + $ValidSamples
    lookups = 0
}
function Get-Process {
    [CmdletBinding()]
    param([int]$Id)
    if ($Id -eq $resourceFixture.processId) {
        $resourceFixture.lookups++
        if ($resourceFixture.lookups -gt $resourceFixture.successfulLookups) {
            throw 'Synthetic target no longer available.'
        }
    }
    Microsoft.PowerShell.Management\Get-Process @PSBoundParameters
}
function Get-CimInstance {
    [CmdletBinding()]
    param([string]$ClassName, [string]$Filter, [string[]]$Property)
    if (
        $Filter -eq "ProcessId = $($resourceFixture.processId)" -and
        $resourceFixture.lookups -gt $resourceFixture.successfulLookups
    ) {
        return
    }
    CimCmdlets\Get-CimInstance @PSBoundParameters
}
$options = @{
    TargetPid = $process.Id
    ExpectedPath = $process.Path
    OutputDirectory = $OutputDirectory
    DurationSeconds = 3
    IntervalSeconds = 1
}
if ($Enforce) {
    $options.BudgetProfile = 'custom'
    $options.CustomWorkingSetLimitMiB = 4096
    $options.CustomPrivateLimitMiB = 4096
    $options.EnforceBudget = $true
}
& $Sampler @options
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $missingFixturePath -Encoding UTF8

    $observe = Invoke-SamplerCase -Name 'observe' -AdditionalArguments @()
    Assert-Contract `
        -Condition ($observe.exitCode -eq 0) `
        -Message "Observe mode failed ($($observe.exitCode)): $($observe.output -join ' ')"
    Assert-Contract `
        -Condition ($null -ne $observe.summary) `
        -Message 'Observe mode omitted summary.json.'
    $observeContractPassed = (
        $observe.summary.scenario -eq 'observe' -and
        -not $observe.summary.budget.enforce -and
        $observe.summary.workingSetMiB.p50 -ge 0 -and
        $observe.summary.handleCount.maximum -ge 0 -and
        $observe.summary.threadCount.maximum -ge 0 -and
        $observe.summary.target.sha256.Length -eq 64)
    Assert-Contract `
        -Condition $observeContractPassed `
        -Message 'Observe summary omitted its reproducibility or distribution contract.'

    $treeAggregate = Invoke-SamplerCase `
        -Name 'tree-aggregate' `
        -AdditionalArguments @() `
        -SpawnChild
    Assert-Contract `
        -Condition (
            $treeAggregate.exitCode -eq 0 -and
            $null -ne $treeAggregate.summary -and
            $null -ne $treeAggregate.samples) `
        -Message (
            'Parent-child aggregation case omitted its artifacts. ' +
            "exit=$($treeAggregate.exitCode); " +
            "output=$($treeAggregate.output -join ' | ')")
    $aggregateSample = @($treeAggregate.samples.samples)[0]
    $aggregateWorkingSet = [int64](
        $aggregateSample.perProcess.workingSetBytes |
            Measure-Object -Sum).Sum
    $aggregatePrivate = [int64](
        $aggregateSample.perProcess.privateBytes |
            Measure-Object -Sum).Sum
    $aggregateHandles = [int64](
        $aggregateSample.perProcess.handleCount |
            Measure-Object -Sum).Sum
    $aggregateThreads = [int64](
        $aggregateSample.perProcess.threadCount |
            Measure-Object -Sum).Sum
    $aggregateWriteBytes = [decimal](
        $aggregateSample.perProcess.ioWriteTransferCountBytes |
            Measure-Object -Sum).Sum
    $aggregateWriteOperations = [decimal](
        $aggregateSample.perProcess.ioWriteOperationCount |
            Measure-Object -Sum).Sum
    Assert-Contract `
        -Condition (
            $aggregateSample.treeProcessCount -ge 2 -and
            $treeAggregate.summary.treeProcessCount.maximum -ge 2 -and
            $aggregateSample.workingSetBytes -eq $aggregateWorkingSet -and
            $aggregateSample.privateBytes -eq $aggregatePrivate -and
            $aggregateSample.handleCount -eq $aggregateHandles -and
            $aggregateSample.threadCount -eq $aggregateThreads -and
            $treeAggregate.summary.workingSetBytes.maximum -eq
                $aggregateWorkingSet -and
            $treeAggregate.summary.privateBytes.maximum -eq
                $aggregatePrivate -and
            $treeAggregate.summary.totalHandleCount.maximum -eq
                $aggregateHandles -and
            $treeAggregate.summary.totalThreadCount.maximum -eq
                $aggregateThreads -and
            $aggregateSample.ioWriteCoverageComplete -and
            -not $aggregateSample.ioWriteCoveragePartial -and
            $aggregateSample.ioWriteCoveredProcessCount -eq
                $aggregateSample.ioWriteExpectedProcessCount -and
            $aggregateSample.ioWriteTransferCountBytes -eq
                $aggregateWriteBytes -and
            $aggregateSample.ioWriteOperationCount -eq
                $aggregateWriteOperations -and
            $aggregateWriteBytes -ge 0 -and
            $aggregateWriteOperations -ge 0) `
        -Message 'Resource totals did not aggregate the controlled child process.'
    $writeAggregate = Invoke-SamplerCase `
        -Name 'tree-write-aggregate' `
        -AdditionalArguments @() `
        -DurationSeconds 2 `
        -SpawnChild `
        -WriteWorkload
    Assert-Contract `
        -Condition (
            $writeAggregate.exitCode -eq 0 -and
            $null -ne $writeAggregate.summary -and
            $null -ne $writeAggregate.samples) `
        -Message (
            'Parent-child write case omitted its artifacts. ' +
            "exit=$($writeAggregate.exitCode); " +
            "output=$($writeAggregate.output -join ' | ')")
    foreach ($writeSample in @($writeAggregate.samples.samples)) {
        $writeSampleBytes = [decimal](
            $writeSample.perProcess.ioWriteTransferCountBytes |
                Measure-Object -Sum).Sum
        $writeSampleOperations = [decimal](
            $writeSample.perProcess.ioWriteOperationCount |
                Measure-Object -Sum).Sum
        Assert-Contract `
            -Condition (
                $writeSample.treeProcessCount -ge 2 -and
                $writeSample.ioWriteCoverageComplete -and
                -not $writeSample.ioWriteCoveragePartial -and
                $writeSample.ioWriteCoveredProcessCount -eq
                    $writeSample.ioWriteExpectedProcessCount -and
                $writeSample.ioWriteTransferCountBytes -eq
                    $writeSampleBytes -and
                $writeSample.ioWriteOperationCount -eq
                    $writeSampleOperations -and
                $writeSampleBytes -ge 0 -and
                $writeSampleOperations -ge 0) `
            -Message 'A controlled child-write sample lost tree aggregation or I/O coverage.'
    }
    $writeSummary = $writeAggregate.summary.writeIo
    Assert-Contract `
        -Condition (
            (Test-Path -LiteralPath $writeAggregate.writePath -PathType Leaf) -and
            (Get-Item -LiteralPath $writeAggregate.writePath).Length -gt 0 -and
            $writeSummary.source -eq 'Windows GetProcessIoCounters' -and
            $writeSummary.coverage.partialSnapshotCount -eq 0 -and
            $writeSummary.coverage.collectionErrorCount -eq 0 -and
            -not $writeSummary.evidencePartial -and
            $writeSummary.firstLastComparable -and
            $writeSummary.firstLastWriteTransferDeltaBytes -gt 0 -and
            $writeSummary.firstLastWriteOperationDelta -gt 0 -and
            $writeSummary.observedWriteTransferDeltaBytes -gt 0 -and
            $writeSummary.observedWriteOperationDelta -gt 0 -and
            $writeSummary.bytesPerMinute -gt 0 -and
            $writeSummary.operationsPerMinute -gt 0) `
        -Message 'Controlled child writes were not captured as complete, growing tree I/O counters.'

    $customPass = Invoke-SamplerCase `
        -Name 'custom-pass' `
        -AdditionalArguments @(
            '-BudgetProfile', 'custom',
            '-CustomWorkingSetLimitMiB', '4096',
            '-CustomPrivateLimitMiB', '4096',
            '-EnforceBudget'
        )
    Assert-Contract `
        -Condition ($customPass.exitCode -eq 0) `
        -Message 'Custom pass did not exit 0.'
    $customPassContractPassed = (
        $null -ne $customPass.summary -and
        $customPass.summary.budget.profile -eq 'custom' -and
        $customPass.summary.budget.enforce -and
        $customPass.summary.budget.passed)
    Assert-Contract `
        -Condition $customPassContractPassed `
        -Message 'Custom pass summary did not record the enforced budget.'

    $customFail = Invoke-SamplerCase `
        -Name 'custom-fail' `
        -AdditionalArguments @(
            '-Scenario', 'custom',
            '-CustomWorkingSetLimitMiB', '0.001',
            '-CustomPrivateLimitMiB', '0.001',
            '-EnforceBudget'
        )
    Assert-Contract `
        -Condition ($customFail.exitCode -eq 2) `
        -Message 'Custom failure did not exit 2.'
    Assert-Contract `
        -Condition ($null -ne $customFail.summary) `
        -Message 'Custom failure omitted summary.json.'
    $failureCodes = @($customFail.summary.budget.findings | ForEach-Object {
        $_.code
    })
    $customFailureContractPassed = (
        $failureCodes -contains 'working_set_budget_exceeded' -and
        $failureCodes -contains 'private_memory_budget_exceeded' -and
        -not $customFail.summary.budget.passed)
    Assert-Contract `
        -Condition $customFailureContractPassed `
        -Message 'Custom failure summary omitted independent memory findings.'

    $observeIncomplete = Invoke-IncompleteSamplerCase `
        -Name 'observe-incomplete' `
        -ValidSamples 0
    Assert-Contract `
        -Condition ($null -ne $observeIncomplete.summary) `
        -Message 'Observe incomplete sampling omitted summary.json.'
    $observeIncompleteCodes = @(
        $observeIncomplete.summary.budget.findings | ForEach-Object { $_.code }
    )
    Assert-Contract `
        -Condition ($observeIncomplete.exitCode -eq 0) `
        -Message 'Observe mode enforced an incomplete sample.'
    Assert-Contract `
        -Condition (
            $observeIncompleteCodes -contains 'sampling_incomplete' -and
            $observeIncompleteCodes -contains 'collection_incomplete' -and
            -not $observeIncomplete.summary.budget.enforce -and
            $observeIncomplete.summary.budget.enforcementPassed) `
        -Message 'Observe mode did not record incomplete sampling.'
    Assert-IncompleteArtifacts -Case $observeIncomplete -ExpectedValidSamples 0

    $enforcedIncomplete = Invoke-IncompleteSamplerCase `
        -Name 'enforced-incomplete' `
        -ValidSamples 1 -Enforce
    Assert-Contract `
        -Condition ($null -ne $enforcedIncomplete.summary) `
        -Message 'Enforced incomplete sampling omitted summary.json.'
    $enforcedIncompleteCodes = @(
        $enforcedIncomplete.summary.budget.findings |
            ForEach-Object { $_.code }
    )
    Assert-Contract `
        -Condition (
            $enforcedIncomplete.exitCode -eq 2 -and
            -not $enforcedIncomplete.summary.passed -and
            $enforcedIncompleteCodes -contains 'sampling_incomplete' -and
            $enforcedIncompleteCodes -contains 'collection_incomplete') `
        -Message 'Enforced incomplete sampling did not preserve summary and exit 2.'
    Assert-IncompleteArtifacts -Case $enforcedIncomplete -ExpectedValidSamples 1

    $enforcedZeroValid = Invoke-IncompleteSamplerCase `
        -Name 'enforced-zero-valid' -ValidSamples 0 -Enforce
    Assert-Contract `
        -Condition ($null -ne $enforcedZeroValid.summary) `
        -Message 'An enforced sample with no valid observations omitted summary.json.'
    $zeroValidCodes = @($enforcedZeroValid.summary.budget.findings |
        ForEach-Object { $_.code })
    Assert-Contract `
        -Condition (
            $enforcedZeroValid.exitCode -eq 2 -and
            -not $enforcedZeroValid.summary.budget.enforcementPassed -and
            $zeroValidCodes -contains 'sampling_incomplete' -and
            $zeroValidCodes -contains 'collection_incomplete') `
        -Message 'An enforced sample with no valid observations must record both findings and exit 2.'
    Assert-IncompleteArtifacts -Case $enforcedZeroValid -ExpectedValidSamples 0

    $invalid = Invoke-SamplerCase `
        -Name 'invalid-boundary' `
        -AdditionalArguments @(
            '-BudgetProfile', 'custom',
            '-CustomWorkingSetLimitMiB', '0',
            '-CustomPrivateLimitMiB', '1',
            '-EnforceBudget'
        )
    Assert-Contract `
        -Condition ($invalid.exitCode -ne 0) `
        -Message 'Invalid custom boundary failed open.'
    Assert-Contract `
        -Condition ($null -eq $invalid.summary) `
        -Message 'Invalid custom boundary produced a misleading success summary.'

}
finally {
    $allFixturesExited = $true
    foreach ($fixture in $ownedFixtures) {
        [void]$fixture.stop.Set()
    }
    foreach ($fixture in $ownedFixtures) {
        try {
            if (-not $fixture.process.WaitForExit(5000) -or $fixture.process.ExitCode -ne 0) {
                $allFixturesExited = $false
                Write-Warning "Temporary fixture $($fixture.process.Id) did not exit cleanly."
            }
        }
        finally {
            $fixture.process.Dispose()
            $fixture.stop.Dispose()
        }
    }

    $resolvedTemporaryRoot = [System.IO.Path]::GetFullPath($temporaryRoot)
    $safeTemporaryPrefix = $temporaryBase.TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar) +
        [System.IO.Path]::DirectorySeparatorChar
    if (
        $allFixturesExited -and
        $resolvedTemporaryRoot.StartsWith(
            $safeTemporaryPrefix,
            [System.StringComparison]::OrdinalIgnoreCase) -and
        [System.IO.Path]::GetFileName($resolvedTemporaryRoot).StartsWith(
            'TokenScopeResourceBudgetContract-',
            [System.StringComparison]::Ordinal)
    ) {
        if (Test-Path -LiteralPath $resolvedTemporaryRoot) {
            [System.IO.Directory]::Delete($resolvedTemporaryRoot, $true)
        }
    }
    if (-not $allFixturesExited) {
        throw "Temporary resource fixture did not exit cleanly; artifacts retained in $temporaryRoot"
    }
}

Write-Output 'RESULT resource-budget-contract passed=9 failed=0'
