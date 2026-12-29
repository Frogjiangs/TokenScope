[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$root = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
$core = Join-Path $root "src\TokenScope.Core"
$app = Join-Path $root "src\TokenScope.App"
$cli = Join-Path $root "src\TokenScope.Cli"
$checks = [System.Collections.Generic.List[string]]::new()

function Get-BoundarySourceFiles {
    param([Parameter(Mandatory = $true)][string]$Path)

    @(
        Get-ChildItem -LiteralPath $Path -Recurse -File |
            Where-Object { $_.FullName -notmatch "\\(bin|obj)\\" } |
            Where-Object { $_.Extension -in ".cs", ".csproj", ".xaml" }
    )
}

function Assert-NoPattern {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][string]$Name
    )

    $matches = @(
        Get-BoundarySourceFiles -Path $Path |
            Select-String -Pattern $Pattern
    )
    if ($matches.Count -ne 0) {
        throw "$Name failed at $($matches[0].Path):$($matches[0].LineNumber)."
    }
    [void]$checks.Add($Name)
}

function Assert-PatternOnlyInAllowedFiles {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][string[]]$AllowedRelativePaths,
        [Parameter(Mandatory = $true)][string]$Name
    )

    $resolvedPath = [IO.Path]::GetFullPath($Path).TrimEnd("\")
    $allowed = New-Object "Collections.Generic.HashSet[string]" (
        [StringComparer]::OrdinalIgnoreCase)
    foreach ($allowedRelativePath in $AllowedRelativePaths) {
        [void]$allowed.Add($allowedRelativePath.Replace("/", "\"))
    }

    $matches = @(
        Get-BoundarySourceFiles -Path $Path |
            Select-String -Pattern $Pattern
    )
    foreach ($match in $matches) {
        $relativePath = $match.Path.Substring($resolvedPath.Length).TrimStart("\")
        if (-not $allowed.Contains($relativePath)) {
            throw "$Name failed at $($match.Path):$($match.LineNumber)."
        }
    }
    [void]$checks.Add($Name)
}

function Assert-NoRawPattern {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Pattern,
        [Parameter(Mandatory = $true)][string]$Name
    )

    foreach ($sourceFile in Get-BoundarySourceFiles -Path $Path) {
        $content = [IO.File]::ReadAllText($sourceFile.FullName, [Text.Encoding]::UTF8)
        $match = [regex]::Match($content, $Pattern)
        if ($match.Success) {
            $lineNumber = 1 + ([regex]::Matches(
                $content.Substring(0, $match.Index),
                "\r?\n")).Count
            throw "$Name failed at $($sourceFile.FullName):$lineNumber."
        }
    }
    [void]$checks.Add($Name)
}

# The WPF App composition root may construct Core storage services. Other UI
# sources must stay out of Core storage, accounting, and SQLite implementation.
Assert-NoPattern -Path $core -Pattern "System\.Windows|Windows\.Forms|WebView2|TokenScope\.App" -Name "Core stays independent from desktop UI"
Assert-NoPattern -Path $app -Pattern "TokenScope\.Core\.Accounting|Microsoft\.Data\.Sqlite|\b(PRAGMA|SELECT|INSERT|(?<!Last )UPDATE|DELETE)\s" -Name "App stays out of accounting and SQLite internals"
Assert-PatternOnlyInAllowedFiles -Path $app -Pattern "TokenScope\.Core\.Storage" -AllowedRelativePaths @("App.xaml.cs") -Name "App Core storage dependency is limited to its composition root"

$canonicalLedgerWritePattern = "(?is)\b(?:INSERT(?:\s+OR\s+(?:ABORT|FAIL|IGNORE|REPLACE|ROLLBACK))?\s+INTO|UPDATE|DELETE\s+FROM)\s+(?:main\s*\.\s*)?(?:token_samples|logical_token_conflicts)\b"
$derivedReadModels = Join-Path $core "Storage\TelemetryRepository.DerivedReadModels.cs"
if (-not (Test-Path -LiteralPath $derivedReadModels -PathType Leaf)) {
    throw "The derived read-model module is missing."
}
Assert-NoRawPattern -Path $derivedReadModels -Pattern $canonicalLedgerWritePattern -Name "Derived read models do not write the canonical token ledger"

Assert-NoRawPattern -Path $cli -Pattern $canonicalLedgerWritePattern -Name "CLI does not write the canonical token ledger"
Assert-NoRawPattern -Path $cli -Pattern "(?im)^\s*(?:(?:public|internal|private|protected)\s+)?(?:(?:static|sealed|partial)\s+)*(?:class|record|interface)\s+\w*(?:Accounting|Ledger|ExactEligibility)\w*\b" -Name "CLI does not declare an accounting implementation"
Assert-NoRawPattern -Path $cli -Pattern "(?im)^\s*(?:(?:public|internal|private|protected)\s+)?(?:static\s+)?[\w<>,?\[\]\s]+\s+(?:BuildCanonicalExactEligibilitySql|CalculateExactToken(?:s|Total)?|ComputeExactToken(?:s|Total)?)\s*\(" -Name "CLI does not declare canonical accounting helpers"

$contractPath = Join-Path $core "Accounting\TokenAccountingContract.cs"
if (-not (Test-Path -LiteralPath $contractPath -PathType Leaf)) {
    throw "The canonical token accounting contract is missing."
}
[void]$checks.Add("Canonical token accounting contract exists in Core")

$fingerprintPath = Join-Path $core "Storage\TelemetryRepository.HistoryFingerprintsV10.cs"
if (-not (Test-Path -LiteralPath $fingerprintPath -PathType Leaf)) {
    throw "The isolated fingerprint storage module is missing."
}
[void]$checks.Add("Fingerprint storage remains an isolated Core partial")

foreach ($project in Get-ChildItem -LiteralPath $core -Filter *.csproj -File) {
    [xml]$xml = Get-Content -LiteralPath $project.FullName -Raw -Encoding UTF8
    $projectReferences = @(
        $xml.SelectNodes("//ProjectReference") |
            ForEach-Object { $_.GetAttribute("Include") }
    )
    if (@($projectReferences | Where-Object { $_ -match "TokenScope\.App" }).Count -ne 0) {
        throw "TokenScope.Core must not reference TokenScope.App."
    }
}
[void]$checks.Add("Core project references do not point to App")

$count = $checks.Count
$checks | ForEach-Object { Write-Output "PASS $_" }
Write-Output "RESULT total=$count passed=$count failed=0"
