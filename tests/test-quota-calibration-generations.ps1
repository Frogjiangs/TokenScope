[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$Results = (Join-Path $PSScriptRoot 'TestResults')
)

$ErrorActionPreference = 'Stop'
$root = Join-Path $Results ("quota-archives-" + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $PSScriptRoot 'TokenScope.AnalyticsSpecs/TokenScope.AnalyticsSpecs.csproj'
Write-Output "Private fixtures: $root"
foreach ($generation in 1,2) {
    & $Dotnet build $project -c Release "-p:CodexUsageLedgerGeneration=$generation" -o "$root/gen$generation" -nologo -v:minimal -nodeReuse:false -p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { throw "Ledger $generation build failed." }
}

foreach ($first in 1,2) {
    $second = 3 - $first
    $dir = New-Item -ItemType Directory -Path "$root/$first-to-$second"
    foreach ($phase in 'seed','resume') {
        foreach ($generation in $first,$second) {
            & $Dotnet "$root/gen$generation/TokenScope.AnalyticsSpecs.dll" --quota-archive-probe $generation $dir.FullName $phase
            if ($LASTEXITCODE -ne 0) { throw "Ledger $generation $phase failed on $first-to-$second." }
        }
    }
}
