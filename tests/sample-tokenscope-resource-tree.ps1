param(
    [Parameter(Mandatory = $true)]
    [int]$TargetPid,

    [Parameter(Mandatory = $true)]
    [string]$ExpectedPath,

    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory,

    [ValidateRange(1, 86400)]
    [int]$DurationSeconds = 90,

    [ValidateRange(1, 3600)]
    [int]$IntervalSeconds = 1,

    [ValidateSet('observe', 'hidden', 'compact', 'dashboard', 'custom')]
    [string]$Scenario = 'observe',

    [ValidateSet('observe', 'hidden', 'compact', 'dashboard', 'custom')]
    [string]$BudgetProfile = 'observe',

    [switch]$EnforceBudget,

    [ValidateRange(0, 1048576)]
    [double]$CustomWorkingSetLimitMiB = 0,

    [ValidateRange(0, 1048576)]
    [double]$CustomPrivateLimitMiB = 0
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not ('TokenScope.ResourceSampling.ProcessIoReader' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace TokenScope.ResourceSampling
{
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessIoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    public static class ProcessIoReader
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            uint desiredAccess,
            bool inheritHandle,
            int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessIoCounters(
            IntPtr processHandle,
            out ProcessIoCounters counters);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        public static bool TryRead(
            int processId,
            out ProcessIoCounters counters,
            out int errorCode)
        {
            counters = new ProcessIoCounters();
            errorCode = 0;
            IntPtr handle = OpenProcess(
                ProcessQueryLimitedInformation,
                false,
                processId);
            if (handle == IntPtr.Zero)
            {
                errorCode = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                if (!GetProcessIoCounters(handle, out counters))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }

                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }
}
'@
}

function Get-ProcessWriteIoCounters {
    param([int]$ProcessId)

    $counters = [TokenScope.ResourceSampling.ProcessIoCounters]::new()
    $errorCode = 0
    try {
        $available = [TokenScope.ResourceSampling.ProcessIoReader]::TryRead(
            $ProcessId,
            [ref]$counters,
            [ref]$errorCode)
        if (-not $available) {
            return [pscustomobject]@{
                available = $false
                writeTransferCountBytes = $null
                writeOperationCount = $null
                error = "pid=$ProcessId io-counters-unavailable win32=$errorCode"
            }
        }

        return [pscustomobject]@{
            available = $true
            writeTransferCountBytes = [decimal]$counters.WriteTransferCount
            writeOperationCount = [decimal]$counters.WriteOperationCount
            error = $null
        }
    }
    catch {
        return [pscustomobject]@{
            available = $false
            writeTransferCountBytes = $null
            writeOperationCount = $null
            error = "pid=$ProcessId io-counters-error type=$($_.Exception.GetType().Name)"
        }
    }
}

function Get-TargetInfo {
    param([int]$ProcessId)

    # Request only fields that are part of the evidence contract. In
    # particular, do not materialize CommandLine while claiming the sampler
    # never reads or collects it.
    $row = Get-CimInstance Win32_Process `
        -Filter "ProcessId = $ProcessId" `
        -Property ProcessId, ParentProcessId, ExecutablePath, CreationDate
    if ($null -eq $row) {
        return $null
    }

    return [pscustomobject]@{
        ProcessId       = [int]$row.ProcessId
        ParentProcessId = [int]$row.ParentProcessId
        ExecutablePath  = [string]$row.ExecutablePath
        CreationDate    = $row.CreationDate
    }
}

function Get-TreeSnapshot {
    param(
        [int]$RootPid,
        [hashtable]$PreviousCpuSeconds,
        [double]$ElapsedSincePreviousSeconds,
        [int]$LogicalProcessorCount
    )

    $cimRows = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId)
    $childrenByParent = @{}
    foreach ($row in $cimRows) {
        $parentId = [int]$row.ParentProcessId
        if (-not $childrenByParent.ContainsKey($parentId)) {
            $childrenByParent[$parentId] = [System.Collections.Generic.List[int]]::new()
        }
        $childrenByParent[$parentId].Add([int]$row.ProcessId)
    }

    $knownIds = [System.Collections.Generic.HashSet[int]]::new()
    $pendingIds = [System.Collections.Generic.Queue[int]]::new()
    $pendingIds.Enqueue($RootPid)
    while ($pendingIds.Count -gt 0) {
        $currentId = $pendingIds.Dequeue()
        if (-not $knownIds.Add($currentId)) {
            continue
        }

        if ($childrenByParent.ContainsKey($currentId)) {
            foreach ($childId in $childrenByParent[$currentId]) {
                $pendingIds.Enqueue($childId)
            }
        }
    }

    $currentCpuSeconds = @{}
    $processRows = [System.Collections.Generic.List[object]]::new()
    $workingSetBytes = [int64]0
    $privateBytes = [int64]0
    $handleCount = [int64]0
    $threadCount = [int64]0
    $cpuDeltaSeconds = [double]0
    $errors = [System.Collections.Generic.List[string]]::new()
    $ioErrors = [System.Collections.Generic.List[string]]::new()
    $ioWriteTransferCountBytes = [decimal]0
    $ioWriteOperationCount = [decimal]0
    $ioCoveredProcessCount = 0

    foreach ($processId in ($knownIds | Sort-Object)) {
        try {
            $process = Get-Process -Id $processId -ErrorAction Stop
            $cpuSeconds = [double]$process.TotalProcessorTime.TotalSeconds
            $currentCpuSeconds[$processId] = $cpuSeconds
            $workingSetBytes += [int64]$process.WorkingSet64
            $privateBytes += [int64]$process.PrivateMemorySize64
            $handleCount += [int64]$process.HandleCount
            $threadCount += [int64]$process.Threads.Count

            if ($PreviousCpuSeconds.ContainsKey($processId)) {
                $delta = $cpuSeconds - [double]$PreviousCpuSeconds[$processId]
                if ($delta -gt 0) {
                    $cpuDeltaSeconds += $delta
                }
            }

            $writeIo = Get-ProcessWriteIoCounters -ProcessId $processId
            if ($writeIo.available) {
                $ioWriteTransferCountBytes +=
                    [decimal]$writeIo.writeTransferCountBytes
                $ioWriteOperationCount += [decimal]$writeIo.writeOperationCount
                $ioCoveredProcessCount += 1
            }
            else {
                $ioErrors.Add([string]$writeIo.error)
            }

            $processRows.Add([pscustomobject]@{
                processId      = $processId
                workingSetBytes = [int64]$process.WorkingSet64
                privateBytes    = [int64]$process.PrivateMemorySize64
                handleCount     = [int64]$process.HandleCount
                threadCount     = [int64]$process.Threads.Count
                cpuTotalSeconds = [math]::Round($cpuSeconds, 6)
                ioWriteCountersAvailable = [bool]$writeIo.available
                ioWriteTransferCountBytes = if ($writeIo.available) {
                    [decimal]$writeIo.writeTransferCountBytes
                } else { $null }
                ioWriteOperationCount = if ($writeIo.available) {
                    [decimal]$writeIo.writeOperationCount
                } else { $null }
            })
        }
        catch {
            $errors.Add("pid=$processId unavailable")
        }
    }

    $cpuPercentNormalized = 0.0
    if ($ElapsedSincePreviousSeconds -gt 0 -and $LogicalProcessorCount -gt 0) {
        $cpuPercentNormalized =
            ($cpuDeltaSeconds / $ElapsedSincePreviousSeconds / $LogicalProcessorCount) * 100.0
    }


    $ioExpectedProcessCount = $processRows.Count
    $ioCoverageComplete = (
        $ioExpectedProcessCount -gt 0 -and
        $ioCoveredProcessCount -eq $ioExpectedProcessCount
    )
    $ioCoverageRatio = if ($ioExpectedProcessCount -gt 0) {
        [math]::Round(
            $ioCoveredProcessCount / [double]$ioExpectedProcessCount,
            6)
    }
    else {
        $null
    }

    return [pscustomobject]@{
        rootAlive                  = $currentCpuSeconds.ContainsKey($RootPid)
        processIds                = @($currentCpuSeconds.Keys | Sort-Object)
        treeProcessCount           = $currentCpuSeconds.Count
        workingSetBytes            = $workingSetBytes
        privateBytes               = $privateBytes
        handleCount                = $handleCount
        threadCount                = $threadCount
        cpuDeltaSeconds            = [math]::Round($cpuDeltaSeconds, 6)
        cpuPercentNormalized       = [math]::Round($cpuPercentNormalized, 6)
        currentCpuSeconds          = $currentCpuSeconds
        processRows                = @($processRows)
        errors                     = @($errors)
        ioWriteTransferCountBytes  = if ($ioCoveredProcessCount -gt 0) {
            $ioWriteTransferCountBytes
        } else { $null }
        ioWriteOperationCount      = if ($ioCoveredProcessCount -gt 0) {
            $ioWriteOperationCount
        } else { $null }
        ioExpectedProcessCount     = $ioExpectedProcessCount
        ioCoveredProcessCount      = $ioCoveredProcessCount
        ioCoverageComplete         = $ioCoverageComplete
        ioCoveragePartial          = -not $ioCoverageComplete
        ioCoverageRatio            = $ioCoverageRatio
        ioErrors                    = @($ioErrors)
    }
}

function Get-Statistics {
    param([double[]]$Values)

    if ($Values.Count -eq 0) {
        return $null
    }

    $sorted = @($Values | Sort-Object)
    $p50Index = [math]::Max(0, [math]::Ceiling(0.50 * $sorted.Count) - 1)
    $p95Index = [math]::Max(0, [math]::Ceiling(0.95 * $sorted.Count) - 1)
    return [pscustomobject]@{
        average = [math]::Round(($Values | Measure-Object -Average).Average, 6)
        p50     = [math]::Round($sorted[$p50Index], 6)
        p95     = [math]::Round($sorted[$p95Index], 6)
        maximum = [math]::Round(($Values | Measure-Object -Maximum).Maximum, 6)
        minimum = [math]::Round(($Values | Measure-Object -Minimum).Minimum, 6)
    }
}

function Format-LogStatistic {
    param(
        [object]$Statistics,
        [string]$PropertyName
    )

    # No valid observations means the distribution is unknown, not zero.
    if ($null -eq $Statistics) {
        return 'unavailable'
    }
    return $Statistics.$PropertyName
}

function Resolve-Budget {
    param(
        [string]$RequestedScenario,
        [string]$RequestedBudgetProfile,
        [bool]$ShouldEnforce,
        [double]$CustomWorkingSetMiB,
        [double]$CustomPrivateMiB,
        [System.Collections.IDictionary]$BoundParameters
    )

    $hasScenario = $BoundParameters.ContainsKey('Scenario')
    $hasBudgetProfile = $BoundParameters.ContainsKey('BudgetProfile')
    if (
        $hasScenario -and
        $hasBudgetProfile -and
        -not [string]::Equals(
            $RequestedScenario,
            $RequestedBudgetProfile,
            [System.StringComparison]::OrdinalIgnoreCase)
    ) {
        throw 'Scenario and BudgetProfile must match when both are supplied.'
    }

    $resolvedProfile = if ($hasBudgetProfile) {
        $RequestedBudgetProfile
    }
    else {
        $RequestedScenario
    }
    if ([string]::IsNullOrWhiteSpace($resolvedProfile)) {
        $resolvedProfile = 'observe'
    }

    if ($ShouldEnforce -and $resolvedProfile -eq 'observe') {
        throw 'EnforceBudget requires hidden, compact, dashboard, or custom.'
    }

    $presetLimitMiB = switch ($resolvedProfile) {
        'hidden' { 120.0 }
        'compact' { 250.0 }
        'dashboard' { 650.0 }
        default { $null }
    }
    if ($resolvedProfile -eq 'custom') {
        if ($CustomWorkingSetMiB -le 0 -or $CustomPrivateMiB -le 0) {
            throw 'Custom budget requires positive working-set and private-memory limits.'
        }
    }
    elseif ($CustomWorkingSetMiB -ne 0 -or $CustomPrivateMiB -ne 0) {
        throw 'Custom memory limits are valid only with the custom budget profile.'
    }

    return [pscustomobject][ordered]@{
        scenario = $resolvedProfile
        profile = $resolvedProfile
        enforce = $ShouldEnforce
        workingSetLimitMiB = if ($resolvedProfile -eq 'custom') {
            $CustomWorkingSetMiB
        }
        else {
            $presetLimitMiB
        }
        privateLimitMiB = if ($resolvedProfile -eq 'custom') {
            $CustomPrivateMiB
        }
        else {
            $presetLimitMiB
        }
    }
}

function Get-LinearSlopePerMinute {
    param(
        [double[]]$XSeconds,
        [double[]]$YValues
    )

    if ($XSeconds.Count -lt 2 -or $XSeconds.Count -ne $YValues.Count) {
        return 0.0
    }

    $xMean = ($XSeconds | Measure-Object -Average).Average
    $yMean = ($YValues | Measure-Object -Average).Average
    $numerator = 0.0
    $denominator = 0.0
    for ($index = 0; $index -lt $XSeconds.Count; $index++) {
        $xOffset = $XSeconds[$index] - $xMean
        $numerator += $xOffset * ($YValues[$index] - $yMean)
        $denominator += $xOffset * $xOffset
    }

    if ($denominator -le 0) {
        return 0.0
    }

    return ($numerator / $denominator) * 60.0
}

$budget = Resolve-Budget `
    -RequestedScenario $Scenario `
    -RequestedBudgetProfile $BudgetProfile `
    -ShouldEnforce $EnforceBudget.IsPresent `
    -CustomWorkingSetMiB $CustomWorkingSetLimitMiB `
    -CustomPrivateMiB $CustomPrivateLimitMiB `
    -BoundParameters $PSBoundParameters

$expectedFullPath = [System.IO.Path]::GetFullPath($ExpectedPath)
if (-not (Test-Path -LiteralPath $expectedFullPath -PathType Leaf)) {
    throw "Expected target executable does not exist: $expectedFullPath"
}
$targetFile = Get-Item -LiteralPath $expectedFullPath
$targetVersionInfo = $targetFile.VersionInfo
$targetSha256 = (Get-FileHash -LiteralPath $expectedFullPath -Algorithm SHA256).Hash
$outputFullPath = [System.IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $outputFullPath) {
    $reservedOutputs = @('summary.json', 'samples.json', 'run.log')
    $existingReservedOutputs = @($reservedOutputs | Where-Object {
        Test-Path -LiteralPath (Join-Path $outputFullPath $_)
    })
    if ($existingReservedOutputs.Count -gt 0) {
        throw "Output directory already contains result files: $outputFullPath"
    }
}

$startInfo = Get-TargetInfo -ProcessId $TargetPid
if ($null -eq $startInfo) {
    throw "Target PID $TargetPid does not exist."
}

$startPathMatches = [string]::Equals(
    [System.IO.Path]::GetFullPath($startInfo.ExecutablePath),
    $expectedFullPath,
    [System.StringComparison]::OrdinalIgnoreCase)
if (-not $startPathMatches) {
    throw "Target executable path mismatch."
}

[void][System.IO.Directory]::CreateDirectory($outputFullPath)
$logicalProcessorCount = [Environment]::ProcessorCount
$requestedSampleCount = [math]::Floor($DurationSeconds / $IntervalSeconds)
if ($requestedSampleCount -lt 1) {
    $requestedSampleCount = 1
}

$baseline = Get-TreeSnapshot `
    -RootPid $TargetPid `
    -PreviousCpuSeconds @{} `
    -ElapsedSincePreviousSeconds 0 `
    -LogicalProcessorCount $logicalProcessorCount
if (-not $baseline.rootAlive) {
    throw "Target PID $TargetPid disappeared before baseline sampling."
}

$runStartUtc = [DateTimeOffset]::UtcNow
$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$previousCpuSeconds = $baseline.currentCpuSeconds
$previousElapsedSeconds = 0.0
$samples = [System.Collections.Generic.List[object]]::new()

for ($sampleIndex = 1; $sampleIndex -le $requestedSampleCount; $sampleIndex++) {
    # Avoid catch-up bursts after a slow WMI query: every recorded observation
    # is separated from the previous observation by at least the requested interval.
    Start-Sleep -Seconds $IntervalSeconds

    $elapsedSeconds = $stopwatch.Elapsed.TotalSeconds
    $intervalElapsedSeconds = $elapsedSeconds - $previousElapsedSeconds
    $tree = Get-TreeSnapshot `
        -RootPid $TargetPid `
        -PreviousCpuSeconds $previousCpuSeconds `
        -ElapsedSincePreviousSeconds $intervalElapsedSeconds `
        -LogicalProcessorCount $logicalProcessorCount
    $sampleTargetInfo = Get-TargetInfo -ProcessId $TargetPid
    $sampleTargetPath = if ($null -ne $sampleTargetInfo) {
        $sampleTargetInfo.ExecutablePath
    }
    else {
        $null
    }
    $samplePathMatches = if (
        $null -ne $sampleTargetInfo -and
        -not [string]::IsNullOrWhiteSpace($sampleTargetPath)
    ) {
        [string]::Equals(
            [System.IO.Path]::GetFullPath($sampleTargetPath),
            $expectedFullPath,
            [System.StringComparison]::OrdinalIgnoreCase)
    }
    else {
        $false
    }

    $samples.Add([pscustomobject]@{
        sampleIndex               = $sampleIndex
        timestampUtc              = [DateTimeOffset]::UtcNow.ToString('o')
        elapsedSeconds            = [math]::Round($elapsedSeconds, 6)
        intervalElapsedSeconds    = [math]::Round($intervalElapsedSeconds, 6)
        targetAlive               = $tree.rootAlive
        targetExecutablePath      = $sampleTargetPath
        targetPathExactMatch      = $samplePathMatches
        treeProcessCount          = $tree.treeProcessCount
        processIds                = $tree.processIds
        workingSetBytes           = $tree.workingSetBytes
        privateBytes              = $tree.privateBytes
        handleCount               = $tree.handleCount
        threadCount               = $tree.threadCount
        cpuDeltaSeconds           = $tree.cpuDeltaSeconds
        cpuPercentNormalized      = $tree.cpuPercentNormalized
        perProcess                = $tree.processRows
        collectionErrors          = $tree.errors
        ioWriteTransferCountBytes = $tree.ioWriteTransferCountBytes
        ioWriteOperationCount     = $tree.ioWriteOperationCount
        ioWriteExpectedProcessCount = $tree.ioExpectedProcessCount
        ioWriteCoveredProcessCount = $tree.ioCoveredProcessCount
        ioWriteCoverageComplete   = $tree.ioCoverageComplete
        ioWriteCoveragePartial    = $tree.ioCoveragePartial
        ioWriteCoverageRatio      = $tree.ioCoverageRatio
        ioWriteCollectionErrors   = $tree.ioErrors
    })

    $previousCpuSeconds = $tree.currentCpuSeconds
    $previousElapsedSeconds = $elapsedSeconds
}

$stopwatch.Stop()
$endInfo = Get-TargetInfo -ProcessId $TargetPid
$endAlive = $null -ne $endInfo
$endPath = if ($endAlive) { $endInfo.ExecutablePath } else { $null }
$endPathMatches = if (
    $endAlive -and
    -not [string]::IsNullOrWhiteSpace($endPath)
) {
    [string]::Equals(
        [System.IO.Path]::GetFullPath($endPath),
        $expectedFullPath,
        [System.StringComparison]::OrdinalIgnoreCase)
}
else {
    $false
}

$validSamples = @($samples | Where-Object { $_.targetAlive })
$workingSetValues = [double[]]@($validSamples | ForEach-Object { $_.workingSetBytes })
$privateByteValues = [double[]]@($validSamples | ForEach-Object { $_.privateBytes })
$cpuValues = [double[]]@($validSamples | ForEach-Object { $_.cpuPercentNormalized })
$treeCountValues = [double[]]@($validSamples | ForEach-Object { $_.treeProcessCount })
$handleCountValues = [double[]]@($validSamples | ForEach-Object { $_.handleCount })
$threadCountValues = [double[]]@($validSamples | ForEach-Object { $_.threadCount })
$elapsedValues = [double[]]@($validSamples | ForEach-Object { $_.elapsedSeconds })

$workingSetStatsBytes = Get-Statistics -Values $workingSetValues
$privateByteStatsBytes = Get-Statistics -Values $privateByteValues
$cpuStatsPercent = Get-Statistics -Values $cpuValues
$treeCountStats = Get-Statistics -Values $treeCountValues
$handleCountStats = Get-Statistics -Values $handleCountValues
$threadCountStats = Get-Statistics -Values $threadCountValues

$stableSkipCount = if ($validSamples.Count -ge 4) {
    [math]::Floor($validSamples.Count / 2)
}
else {
    0
}
$stableSamples = @($validSamples | Select-Object -Skip $stableSkipCount)
$stableElapsedValues = [double[]]@(
    $stableSamples | ForEach-Object { $_.elapsedSeconds }
)
$stableWorkingSetValues = [double[]]@(
    $stableSamples | ForEach-Object { $_.workingSetBytes }
)
$stablePrivateValues = [double[]]@(
    $stableSamples | ForEach-Object { $_.privateBytes }
)
$stableWorkingSetSlopeMiBPerMinute = [math]::Round(
    (Get-LinearSlopePerMinute `
        -XSeconds $stableElapsedValues `
        -YValues $stableWorkingSetValues) / 1MB,
    3)
$stablePrivateSlopeMiBPerMinute = [math]::Round(
    (Get-LinearSlopePerMinute `
        -XSeconds $stableElapsedValues `
        -YValues $stablePrivateValues) / 1MB,
    3)

$windowCount = [math]::Min(10, $validSamples.Count)
$firstWindow = @($validSamples | Select-Object -First $windowCount)
$lastWindow = @($validSamples | Select-Object -Last $windowCount)
$firstWorkingSetAverage = if ($windowCount -gt 0) {
    ($firstWindow.workingSetBytes | Measure-Object -Average).Average
} else { 0.0 }
$lastWorkingSetAverage = if ($windowCount -gt 0) {
    ($lastWindow.workingSetBytes | Measure-Object -Average).Average
} else { 0.0 }
$firstPrivateAverage = if ($windowCount -gt 0) {
    ($firstWindow.privateBytes | Measure-Object -Average).Average
} else { 0.0 }
$lastPrivateAverage = if ($windowCount -gt 0) {
    ($lastWindow.privateBytes | Measure-Object -Average).Average
} else { 0.0 }

$workingSetThreshold = [math]::Max(25MB, $firstWorkingSetAverage * 0.20)
$privateThreshold = [math]::Max(15MB, $firstPrivateAverage * 0.20)
$workingSetGrowth = $lastWorkingSetAverage - $firstWorkingSetAverage
$privateGrowth = $lastPrivateAverage - $firstPrivateAverage
$workingSetAbnormal = $workingSetGrowth -gt $workingSetThreshold
$privateAbnormal = $privateGrowth -gt $privateThreshold
$workingSetSustainedGrowth = (
    $workingSetAbnormal -and
    $stableWorkingSetSlopeMiBPerMinute -gt 0
)
$privateSustainedGrowth = (
    $privateAbnormal -and
    $stablePrivateSlopeMiBPerMinute -gt 0
)

$ioSnapshots = [System.Collections.Generic.List[object]]::new()
$ioSnapshots.Add([pscustomobject]@{
    elapsedSeconds = 0.0
    perProcess = $baseline.processRows
    ioWriteTransferCountBytes = $baseline.ioWriteTransferCountBytes
    ioWriteOperationCount = $baseline.ioWriteOperationCount
    ioWriteExpectedProcessCount = $baseline.ioExpectedProcessCount
    ioWriteCoveredProcessCount = $baseline.ioCoveredProcessCount
    ioWriteCoverageComplete = $baseline.ioCoverageComplete
    ioWriteCoveragePartial = $baseline.ioCoveragePartial
    ioWriteCoverageRatio = $baseline.ioCoverageRatio
    ioWriteCollectionErrors = $baseline.ioErrors
})
foreach ($sample in $samples) {
    $ioSnapshots.Add($sample)
}

$ioExpectedProcessObservations = [int](
    $ioSnapshots.ioWriteExpectedProcessCount |
        Measure-Object -Sum).Sum
$ioCoveredProcessObservations = [int](
    $ioSnapshots.ioWriteCoveredProcessCount |
        Measure-Object -Sum).Sum
$ioCompleteSnapshotCount = @($ioSnapshots | Where-Object {
    $_.ioWriteCoverageComplete
}).Count
$ioPartialSnapshotCount = $ioSnapshots.Count - $ioCompleteSnapshotCount
$ioCoverageRatio = if ($ioExpectedProcessObservations -gt 0) {
    [math]::Round(
        $ioCoveredProcessObservations /
            [double]$ioExpectedProcessObservations,
        6)
}
else {
    $null
}
$ioCollectionErrors = @(
    $ioSnapshots | ForEach-Object { $_.ioWriteCollectionErrors }
)

$firstIoSnapshot = $ioSnapshots[0]
$lastIoSnapshot = $ioSnapshots[$ioSnapshots.Count - 1]
$firstIoProcessIds = @(
    $firstIoSnapshot.perProcess |
        Where-Object { $_.ioWriteCountersAvailable } |
        ForEach-Object { [int]$_.processId } |
        Sort-Object
)
$lastIoProcessIds = @(
    $lastIoSnapshot.perProcess |
        Where-Object { $_.ioWriteCountersAvailable } |
        ForEach-Object { [int]$_.processId } |
        Sort-Object
)
$ioProcessSetChanged = @(
    Compare-Object -ReferenceObject $firstIoProcessIds `
        -DifferenceObject $lastIoProcessIds
).Count -gt 0
$ioFirstLastComparable = (
    $firstIoSnapshot.ioWriteCoverageComplete -and
    $lastIoSnapshot.ioWriteCoverageComplete -and
    -not $ioProcessSetChanged
)
$ioFirstLastWriteTransferDeltaBytes = $null
$ioFirstLastWriteOperationDelta = $null
if ($ioFirstLastComparable) {
    $transferDelta = (
        [decimal]$lastIoSnapshot.ioWriteTransferCountBytes -
        [decimal]$firstIoSnapshot.ioWriteTransferCountBytes
    )
    $operationDelta = (
        [decimal]$lastIoSnapshot.ioWriteOperationCount -
        [decimal]$firstIoSnapshot.ioWriteOperationCount
    )
    if ($transferDelta -ge 0 -and $operationDelta -ge 0) {
        $ioFirstLastWriteTransferDeltaBytes = $transferDelta
        $ioFirstLastWriteOperationDelta = $operationDelta
    }
    else {
        $ioFirstLastComparable = $false
    }
}

$firstIoByProcess = @{}
$lastIoByProcess = @{}
$ioObservationCountByProcess = @{}
foreach ($ioSnapshot in $ioSnapshots) {
    foreach ($processRow in $ioSnapshot.perProcess) {
        if (-not $processRow.ioWriteCountersAvailable) {
            continue
        }

        $processKey = [string]$processRow.processId
        $counterRow = [pscustomobject]@{
            writeTransferCountBytes =
                [decimal]$processRow.ioWriteTransferCountBytes
            writeOperationCount = [decimal]$processRow.ioWriteOperationCount
        }
        if (-not $firstIoByProcess.ContainsKey($processKey)) {
            $firstIoByProcess[$processKey] = $counterRow
            $ioObservationCountByProcess[$processKey] = 0
        }
        $lastIoByProcess[$processKey] = $counterRow
        $ioObservationCountByProcess[$processKey] =
            [int]$ioObservationCountByProcess[$processKey] + 1
    }
}

$ioObservedWriteTransferDeltaBytes = [decimal]0
$ioObservedWriteOperationDelta = [decimal]0
$ioCounterResetProcessIds = [System.Collections.Generic.List[int]]::new()
$ioSingleObservationProcessCount = 0
foreach ($processKey in $firstIoByProcess.Keys) {
    $firstCounters = $firstIoByProcess[$processKey]
    $lastCounters = $lastIoByProcess[$processKey]
    $transferDelta = (
        [decimal]$lastCounters.writeTransferCountBytes -
        [decimal]$firstCounters.writeTransferCountBytes
    )
    $operationDelta = (
        [decimal]$lastCounters.writeOperationCount -
        [decimal]$firstCounters.writeOperationCount
    )
    if ($transferDelta -lt 0 -or $operationDelta -lt 0) {
        $ioCounterResetProcessIds.Add([int]$processKey)
        continue
    }

    if ([int]$ioObservationCountByProcess[$processKey] -eq 1) {
        $ioSingleObservationProcessCount += 1
    }
    $ioObservedWriteTransferDeltaBytes += $transferDelta
    $ioObservedWriteOperationDelta += $operationDelta
}

$ioRateElapsedSeconds = [double]$lastIoSnapshot.elapsedSeconds
$ioHasObservedProcesses = $firstIoByProcess.Count -gt 0
$ioBytesPerMinute = if (
    $ioHasObservedProcesses -and
    $ioRateElapsedSeconds -gt 0
) {
    [math]::Round(
        [double]$ioObservedWriteTransferDeltaBytes /
            $ioRateElapsedSeconds * 60.0,
        3)
}
else {
    $null
}
$ioOperationsPerMinute = if (
    $ioHasObservedProcesses -and
    $ioRateElapsedSeconds -gt 0
) {
    [math]::Round(
        [double]$ioObservedWriteOperationDelta /
            $ioRateElapsedSeconds * 60.0,
        3)
}
else {
    $null
}
$ioEvidencePartial = (
    $ioPartialSnapshotCount -gt 0 -or
    $ioCounterResetProcessIds.Count -gt 0 -or
    $ioSingleObservationProcessCount -gt 0
)

$findings = [System.Collections.Generic.List[object]]::new()
if (
    $null -ne $budget.workingSetLimitMiB -and
    $null -ne $workingSetStatsBytes -and
    ($workingSetStatsBytes.maximum / 1MB) -gt $budget.workingSetLimitMiB
) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'working_set_budget_exceeded'
        metric = 'total_tree_working_set_mib'
        observed = [math]::Round($workingSetStatsBytes.maximum / 1MB, 3)
        limit = $budget.workingSetLimitMiB
    })
}
if (
    $null -ne $budget.privateLimitMiB -and
    $null -ne $privateByteStatsBytes -and
    ($privateByteStatsBytes.maximum / 1MB) -gt $budget.privateLimitMiB
) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'private_memory_budget_exceeded'
        metric = 'total_tree_private_memory_mib'
        observed = [math]::Round($privateByteStatsBytes.maximum / 1MB, 3)
        limit = $budget.privateLimitMiB
    })
}
if ($workingSetSustainedGrowth) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'sustained_working_set_growth'
        metric = 'total_tree_working_set_mib'
        observedGrowthMiB = [math]::Round($workingSetGrowth / 1MB, 3)
        growthThresholdMiB = [math]::Round($workingSetThreshold / 1MB, 3)
        stableSlopeMiBPerMinute = $stableWorkingSetSlopeMiBPerMinute
    })
}
if ($privateSustainedGrowth) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'sustained_private_memory_growth'
        metric = 'total_tree_private_memory_mib'
        observedGrowthMiB = [math]::Round($privateGrowth / 1MB, 3)
        growthThresholdMiB = [math]::Round($privateThreshold / 1MB, 3)
        stableSlopeMiBPerMinute = $stablePrivateSlopeMiBPerMinute
    })
}
$pathMismatchSamples = @($samples | Where-Object {
    -not $_.targetPathExactMatch
})
if (-not $endPathMatches -or $pathMismatchSamples.Count -gt 0) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'target_executable_path_changed'
        metric = 'target_executable_path'
        expected = $expectedFullPath
        mismatchSampleCount = $pathMismatchSamples.Count
        endAlive = $endAlive
        endPathExactMatch = $endPathMatches
    })
}

$samplingComplete = (
    $samples.Count -eq $requestedSampleCount -and
    $validSamples.Count -eq $requestedSampleCount
)
$samplesWithCollectionErrors = @($samples | Where-Object {
    $_.collectionErrors.Count -gt 0
})
$collectionErrorCount = @(
    $samplesWithCollectionErrors | ForEach-Object {
        $_.collectionErrors
    }
).Count
if (-not $samplingComplete) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'sampling_incomplete'
        metric = 'process_tree_sample_coverage'
        requestedSampleCount = $requestedSampleCount
        recordedSampleCount = $samples.Count
        validSampleCount = $validSamples.Count
    })
}
if ($samplesWithCollectionErrors.Count -gt 0) {
    $findings.Add([pscustomobject][ordered]@{
        code = 'collection_incomplete'
        metric = 'process_tree_member_coverage'
        affectedSampleCount = $samplesWithCollectionErrors.Count
        collectionErrorCount = $collectionErrorCount
    })
}
$assessmentPassed = $findings.Count -eq 0
$enforcementPassed = -not $budget.enforce -or $assessmentPassed

$summary = [ordered]@{
    schemaVersion = 2
    testName = 'TokenScope read-only process-tree resource sample'
    scenario = $budget.scenario
    startedAtUtc = $runStartUtc.ToString('o')
    endedAtUtc = [DateTimeOffset]::UtcNow.ToString('o')
    requestedDurationSeconds = $DurationSeconds
    observedDurationSeconds = [math]::Round($stopwatch.Elapsed.TotalSeconds, 6)
    intervalSeconds = $IntervalSeconds
    requestedSampleCount = $requestedSampleCount
    sampleCount = $samples.Count
    validSampleCount = $validSamples.Count
    sampleRange = [ordered]@{
        firstTimestampUtc = if ($samples.Count -gt 0) {
            $samples[0].timestampUtc
        } else { $null }
        lastTimestampUtc = if ($samples.Count -gt 0) {
            $samples[$samples.Count - 1].timestampUtc
        } else { $null }
        firstElapsedSeconds = if ($samples.Count -gt 0) {
            $samples[0].elapsedSeconds
        } else { $null }
        lastElapsedSeconds = if ($samples.Count -gt 0) {
            $samples[$samples.Count - 1].elapsedSeconds
        } else { $null }
        stablePhaseFirstSampleIndex = if ($stableSamples.Count -gt 0) {
            $stableSamples[0].sampleIndex
        } else { $null }
        stablePhaseLastSampleIndex = if ($stableSamples.Count -gt 0) {
            $stableSamples[$stableSamples.Count - 1].sampleIndex
        } else { $null }
        stablePhaseSampleCount = $stableSamples.Count
    }
    system = [ordered]@{
        osDescription = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        osArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        processArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
        logicalProcessorCount = $logicalProcessorCount
    }
    target = [ordered]@{
        processId = $TargetPid
        expectedExecutablePath = $expectedFullPath
        startExecutablePath = $startInfo.ExecutablePath
        startPathExactMatch = $startPathMatches
        startAlive = $true
        endExecutablePath = $endPath
        endPathExactMatch = $endPathMatches
        endAlive = $endAlive
        aliveForEverySample = (@($samples | Where-Object { -not $_.targetAlive }).Count -eq 0)
        sha256 = $targetSha256
        fileVersion = $targetVersionInfo.FileVersion
        productVersion = $targetVersionInfo.ProductVersion
    }
    budget = [ordered]@{
        profile = $budget.profile
        enforce = $budget.enforce
        workingSetLimitMiB = $budget.workingSetLimitMiB
        privateLimitMiB = $budget.privateLimitMiB
        independentlyEvaluated = $true
        metricsInterchangeable = $false
        metricContract = 'Working set and private memory describe different OS accounting views; neither substitutes for the other.'
        findings = @($findings)
        assessmentPassed = $assessmentPassed
        passed = if ($budget.profile -eq 'observe') {
            $null
        } else {
            $assessmentPassed
        }
        enforcementPassed = $enforcementPassed
    }
    workingSetBytes = $workingSetStatsBytes
    workingSetMiB = if ($null -ne $workingSetStatsBytes) {
        [ordered]@{
            average = [math]::Round($workingSetStatsBytes.average / 1MB, 3)
            p50 = [math]::Round($workingSetStatsBytes.p50 / 1MB, 3)
            p95 = [math]::Round($workingSetStatsBytes.p95 / 1MB, 3)
            maximum = [math]::Round($workingSetStatsBytes.maximum / 1MB, 3)
            minimum = [math]::Round($workingSetStatsBytes.minimum / 1MB, 3)
        }
    } else { $null }
    privateBytes = $privateByteStatsBytes
    privateMiB = if ($null -ne $privateByteStatsBytes) {
        [ordered]@{
            average = [math]::Round($privateByteStatsBytes.average / 1MB, 3)
            p50 = [math]::Round($privateByteStatsBytes.p50 / 1MB, 3)
            p95 = [math]::Round($privateByteStatsBytes.p95 / 1MB, 3)
            maximum = [math]::Round($privateByteStatsBytes.maximum / 1MB, 3)
            minimum = [math]::Round($privateByteStatsBytes.minimum / 1MB, 3)
        }
    } else { $null }
    cpuPercentNormalized = $cpuStatsPercent
    treeProcessCount = $treeCountStats
    handleCount = $handleCountStats
    threadCount = $threadCountStats
    totalHandleCount = $handleCountStats
    totalThreadCount = $threadCountStats
    writeIo = [ordered]@{
        schemaVersion = 1
        source = 'Windows GetProcessIoCounters'
        scope = 'Target process and recursive descendants observed during sampling'
        method = 'For each observed PID, sum its non-negative last-minus-first cumulative counters. Rates are observed lower bounds because a process may write before its first observation or live entirely between samples.'
        firstSnapshot = [ordered]@{
            elapsedSeconds = [double]$firstIoSnapshot.elapsedSeconds
            processIds = $firstIoProcessIds
            writeTransferCountBytes =
                $firstIoSnapshot.ioWriteTransferCountBytes
            writeOperationCount = $firstIoSnapshot.ioWriteOperationCount
            coverageComplete = $firstIoSnapshot.ioWriteCoverageComplete
        }
        lastSnapshot = [ordered]@{
            elapsedSeconds = [double]$lastIoSnapshot.elapsedSeconds
            processIds = $lastIoProcessIds
            writeTransferCountBytes =
                $lastIoSnapshot.ioWriteTransferCountBytes
            writeOperationCount = $lastIoSnapshot.ioWriteOperationCount
            coverageComplete = $lastIoSnapshot.ioWriteCoverageComplete
        }
        firstLastComparable = $ioFirstLastComparable
        processSetChanged = $ioProcessSetChanged
        firstLastWriteTransferDeltaBytes =
            $ioFirstLastWriteTransferDeltaBytes
        firstLastWriteOperationDelta = $ioFirstLastWriteOperationDelta
        observedProcessCount = $firstIoByProcess.Count
        observedWriteTransferDeltaBytes = if ($ioHasObservedProcesses) {
            $ioObservedWriteTransferDeltaBytes
        } else { $null }
        observedWriteOperationDelta = if ($ioHasObservedProcesses) {
            $ioObservedWriteOperationDelta
        } else { $null }
        rateElapsedSeconds = [math]::Round($ioRateElapsedSeconds, 6)
        bytesPerMinute = $ioBytesPerMinute
        operationsPerMinute = $ioOperationsPerMinute
        evidencePartial = $ioEvidencePartial
        coverage = [ordered]@{
            snapshotCount = $ioSnapshots.Count
            completeSnapshotCount = $ioCompleteSnapshotCount
            partialSnapshotCount = $ioPartialSnapshotCount
            expectedProcessObservationCount = $ioExpectedProcessObservations
            coveredProcessObservationCount = $ioCoveredProcessObservations
            processObservationCoverageRatio = $ioCoverageRatio
            singleObservationProcessCount = $ioSingleObservationProcessCount
            counterResetProcessCount = $ioCounterResetProcessIds.Count
            counterResetProcessIds = @($ioCounterResetProcessIds)
            collectionErrorCount = $ioCollectionErrors.Count
            collectionErrors = $ioCollectionErrors
        }
    }
    growthAssessment = [ordered]@{
        method = 'Compare last 10-sample mean with first 10-sample mean. Sustained growth requires WS above max(25 MiB, 20%) or PB above max(15 MiB, 20%), plus a positive stable-phase slope.'
        windowSampleCount = $windowCount
        firstWorkingSetAverageMiB = [math]::Round($firstWorkingSetAverage / 1MB, 3)
        lastWorkingSetAverageMiB = [math]::Round($lastWorkingSetAverage / 1MB, 3)
        workingSetGrowthMiB = [math]::Round($workingSetGrowth / 1MB, 3)
        workingSetThresholdMiB = [math]::Round($workingSetThreshold / 1MB, 3)
        workingSetSlopeMiBPerMinute = [math]::Round(
            (Get-LinearSlopePerMinute -XSeconds $elapsedValues -YValues $workingSetValues) / 1MB,
            3)
        workingSetAbnormal = $workingSetAbnormal
        firstPrivateAverageMiB = [math]::Round($firstPrivateAverage / 1MB, 3)
        lastPrivateAverageMiB = [math]::Round($lastPrivateAverage / 1MB, 3)
        privateGrowthMiB = [math]::Round($privateGrowth / 1MB, 3)
        privateThresholdMiB = [math]::Round($privateThreshold / 1MB, 3)
        privateSlopeMiBPerMinute = [math]::Round(
            (Get-LinearSlopePerMinute -XSeconds $elapsedValues -YValues $privateByteValues) / 1MB,
            3)
        stablePhaseMethod = 'Use the second half of valid samples when at least four samples exist; otherwise use all valid samples.'
        stableWorkingSetSlopeMiBPerMinute = $stableWorkingSetSlopeMiBPerMinute
        stablePrivateSlopeMiBPerMinute = $stablePrivateSlopeMiBPerMinute
        workingSetSustainedGrowth = $workingSetSustainedGrowth
        privateSustainedGrowth = $privateSustainedGrowth
        privateAbnormal = $privateAbnormal
        abnormalGrowth = ($workingSetSustainedGrowth -or $privateSustainedGrowth)
    }
    collection = [ordered]@{
        scope = 'Target process and recursive descendants by ParentProcessId'
        metricOnly = $true
        uiOperations = 0
        targetLifecycleOperations = 0
        contentOrCredentialReads = 0
        commandLineReads = 0
        promptOrResponseReads = 0
        rawSampleContent = 'Process IDs, target executable path, timestamps, and resource metrics including cumulative write-I/O counters only.'
        samplesWithCollectionErrors = $samplesWithCollectionErrors.Count
        collectionErrorCount = $collectionErrorCount
        writeIoCoveragePartial = $ioEvidencePartial
        writeIoCollectionErrorCount = $ioCollectionErrors.Count
    }
    samplingComplete = $samplingComplete
    passed = (
        $startPathMatches -and
        $endPathMatches -and
        $endAlive -and
        $samplingComplete -and
        $enforcementPassed)
}

$samplesDocument = [ordered]@{
    schemaVersion = 2
    scenario = $budget.scenario
    targetProcessId = $TargetPid
    expectedExecutablePath = $expectedFullPath
    privacy = [ordered]@{
        commandLinesCollected = $false
        promptsOrResponsesCollected = $false
        contentOrCredentialsCollected = $false
        executablePathsCollected = 'target only'
    }
    samples = @($samples)
}

$summaryPath = Join-Path $outputFullPath 'summary.json'
$samplesPath = Join-Path $outputFullPath 'samples.json'
$logPath = Join-Path $outputFullPath 'run.log'

[System.IO.File]::WriteAllText(
    $summaryPath,
    ($summary | ConvertTo-Json -Depth 12),
    [System.Text.UTF8Encoding]::new($false))
[System.IO.File]::WriteAllText(
    $samplesPath,
    ($samplesDocument | ConvertTo-Json -Depth 12),
    [System.Text.UTF8Encoding]::new($false))

$logLines = @(
    "test=TokenScope read-only process-tree resource sample"
    "startedAtUtc=$($summary.startedAtUtc)"
    "endedAtUtc=$($summary.endedAtUtc)"
    "targetPid=$TargetPid"
    "scenario=$($budget.scenario)"
    "budgetProfile=$($budget.profile)"
    "enforceBudget=$($budget.enforce)"
    "startPathExactMatch=$startPathMatches"
    "endAlive=$endAlive"
    "endPathExactMatch=$endPathMatches"
    "sampleCount=$($samples.Count)"
    "validSampleCount=$($validSamples.Count)"
    "averageWorkingSetMiB=$(Format-LogStatistic $summary.workingSetMiB 'average')"
    "p95WorkingSetMiB=$(Format-LogStatistic $summary.workingSetMiB 'p95')"
    "maxWorkingSetMiB=$(Format-LogStatistic $summary.workingSetMiB 'maximum')"
    "averagePrivateMiB=$(Format-LogStatistic $summary.privateMiB 'average')"
    "p95PrivateMiB=$(Format-LogStatistic $summary.privateMiB 'p95')"
    "maxPrivateMiB=$(Format-LogStatistic $summary.privateMiB 'maximum')"
    "averageNormalizedCpuPercent=$(Format-LogStatistic $summary.cpuPercentNormalized 'average')"
    "p95NormalizedCpuPercent=$(Format-LogStatistic $summary.cpuPercentNormalized 'p95')"
    "maxNormalizedCpuPercent=$(Format-LogStatistic $summary.cpuPercentNormalized 'maximum')"
    "averageTreeProcessCount=$(Format-LogStatistic $summary.treeProcessCount 'average')"
    "maxTreeProcessCount=$(Format-LogStatistic $summary.treeProcessCount 'maximum')"
    "p50HandleCount=$(Format-LogStatistic $summary.handleCount 'p50')"
    "p95HandleCount=$(Format-LogStatistic $summary.handleCount 'p95')"
    "maxHandleCount=$(Format-LogStatistic $summary.handleCount 'maximum')"
    "p50ThreadCount=$(Format-LogStatistic $summary.threadCount 'p50')"
    "p95ThreadCount=$(Format-LogStatistic $summary.threadCount 'p95')"
    "maxThreadCount=$(Format-LogStatistic $summary.threadCount 'maximum')"
    "observedWriteTransferDeltaBytes=$($summary.writeIo.observedWriteTransferDeltaBytes)"
    "observedWriteOperationDelta=$($summary.writeIo.observedWriteOperationDelta)"
    "writeBytesPerMinute=$($summary.writeIo.bytesPerMinute)"
    "writeOperationsPerMinute=$($summary.writeIo.operationsPerMinute)"
    "writeIoEvidencePartial=$($summary.writeIo.evidencePartial)"
    "writeIoCoverageRatio=$($summary.writeIo.coverage.processObservationCoverageRatio)"
    "abnormalGrowth=$($summary.growthAssessment.abnormalGrowth)"
    "stableWorkingSetSlopeMiBPerMinute=$($summary.growthAssessment.stableWorkingSetSlopeMiBPerMinute)"
    "stablePrivateSlopeMiBPerMinute=$($summary.growthAssessment.stablePrivateSlopeMiBPerMinute)"
    "budgetFindingCodes=$(@($findings | ForEach-Object { $_.code }) -join ',')"
    "passed=$($summary.passed)"
)
[System.IO.File]::WriteAllLines(
    $logPath,
    $logLines,
    [System.Text.UTF8Encoding]::new($false))

$summary | ConvertTo-Json -Depth 12
if ($budget.enforce -and -not [bool]$summary.passed) {
    exit 2
}
exit 0
