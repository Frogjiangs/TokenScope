[CmdletBinding()]
param(
    [string]$OutputDirectory = "",
    [string]$ExecutablePath = "",
    [switch]$SkipBuild,
    [switch]$SkipSmoke
)

$ErrorActionPreference = "Stop"
$specDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryRoot = (Resolve-Path (Join-Path $specDirectory "..\..")).Path
$workspaceRoot = (Resolve-Path (Join-Path $repositoryRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
    $OutputDirectory = Join-Path $workspaceRoot "outputs\tokenscope-ui-quick-acceptance-$stamp"
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$checks = New-Object System.Collections.Generic.List[object]

function Add-Check {
    param(
        [string]$Name,
        [bool]$Passed,
        [string]$Evidence
    )
    $script:checks.Add([pscustomobject]@{
        name = $Name
        passed = $Passed
        evidence = $Evidence
    })
}

$staticLog = Join-Path $OutputDirectory "ui-static.log"
$staticOutput = & node (Join-Path $specDirectory "ui-static.spec.mjs") 2>&1 | Out-String
$staticOutput | Set-Content -Encoding utf8 -LiteralPath $staticLog
Add-Check "ui-static" ($LASTEXITCODE -eq 0) $staticLog

$desktopStaticLog = Join-Path $OutputDirectory "desktop-static.log"
$desktopStaticOutput = & node (Join-Path $specDirectory "desktop-static.spec.mjs") 2>&1 | Out-String
$desktopStaticOutput | Set-Content -Encoding utf8 -LiteralPath $desktopStaticLog
Add-Check "desktop-static" ($LASTEXITCODE -eq 0) $desktopStaticLog

$appScript = Join-Path $repositoryRoot "src\TokenScope.App\wwwroot\app.js"
$syntaxLog = Join-Path $OutputDirectory "app-js-syntax.log"
$syntaxOutput = & node --check $appScript 2>&1 | Out-String
$syntaxOutput | Set-Content -Encoding utf8 -LiteralPath $syntaxLog
Add-Check "app-js-module-syntax" ($LASTEXITCODE -eq 0) $syntaxLog

$projectPath = Join-Path $repositoryRoot "src\TokenScope.App\TokenScope.App.csproj"
if (-not $SkipBuild) {
    $buildLog = Join-Path $OutputDirectory "release-build.log"
    $buildOutput = & dotnet build $projectPath -c Release --no-restore 2>&1 | Out-String
    $buildOutput | Set-Content -Encoding utf8 -LiteralPath $buildLog
    Add-Check "release-build" ($LASTEXITCODE -eq 0) $buildLog
}

if (-not $SkipSmoke) {
    $runtimeDirectory = Join-Path $OutputDirectory "smoke-runtime"
    $sessionsDirectory = Join-Path $OutputDirectory "smoke-sessions"
    New-Item -ItemType Directory -Force -Path $runtimeDirectory,$sessionsDirectory | Out-Null
    '{"codexOtelEnabled":false}' |
        Set-Content -Encoding ascii -LiteralPath (Join-Path $runtimeDirectory "settings.json")
    $executable = if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
        (Resolve-Path (
            Join-Path $repositoryRoot "src\TokenScope.App\bin\Release\net8.0-windows10.0.19041.0\TokenScope.exe"
        )).Path
    }
    else {
        (Resolve-Path -LiteralPath $ExecutablePath).Path
    }
    $process = Start-Process `
        -FilePath $executable `
        -ArgumentList @(
            "--smoke-test",
            "--data-dir", ('"{0}"' -f $runtimeDirectory),
            "--sessions-root", ('"{0}"' -f $sessionsDirectory)
        ) `
        -WindowStyle Hidden `
        -PassThru
    $completed = $process.WaitForExit(30000)
    if (-not $completed) {
        $running = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
        $matchesExecutable = $null -ne $running -and [string]::Equals(
            [IO.Path]::GetFullPath($running.Path),
            [IO.Path]::GetFullPath($executable),
            [StringComparison]::OrdinalIgnoreCase)
        if (-not $matchesExecutable) {
            throw "Smoke process timed out and its executable path could not be verified."
        }
        Stop-Process -Id $running.Id -Force
    }
    $smokeResult = Join-Path $runtimeDirectory "smoke-result.json"
    $smokePassed = $completed -and $process.ExitCode -eq 0 -and (Test-Path -LiteralPath $smokeResult)
    if ($smokePassed) {
        $parsedSmoke = Get-Content -Raw -Encoding utf8 -LiteralPath $smokeResult | ConvertFrom-Json
        $smokePassed = $parsedSmoke.status -eq "passed" -and $parsedSmoke.exitCode -eq 0
    }
    Add-Check "full-webview-smoke" $smokePassed $smokeResult
}

$allPassed = ($checks | Where-Object { -not $_.passed }).Count -eq 0
$resultPath = Join-Path $OutputDirectory "acceptance-results.json"
[pscustomobject]@{
    schemaVersion = 1
    generatedAt = (Get-Date).ToUniversalTime().ToString("o")
    verificationType = "static-build-and-hidden-webview-smoke"
    viewportContracts = @(
        [pscustomobject]@{ name = "laptop-compact"; width = 390; height = 590 },
        [pscustomobject]@{ name = "overlay"; width = 760; height = 160 },
        [pscustomobject]@{ name = "4k-full"; width = 3840; height = 2160 }
    )
    screenshotAutomation = "Requires an available in-app Browser session; not simulated by this runner."
    passed = $allPassed
    checks = $checks
} | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 -LiteralPath $resultPath

Get-Content -Raw -Encoding utf8 -LiteralPath $resultPath
if (-not $allPassed) {
    exit 1
}
