[CmdletBinding()]
param(
    [string]$OutputDirectory = "",
    [string]$EdgePath = "",
    [switch]$SkipBuild,
    [ValidateRange(5, 120)]
    [int]$CliStartupTimeoutSeconds = 30,
    [ValidateRange(5, 120)]
    [int]$EdgeTimeoutSeconds = 30,
    [ValidateSet("healthy", "semantic-conflict", "dense-public")]
    [string]$FixtureMode = "healthy"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$specDirectory = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryRoot = (Resolve-Path (Join-Path $specDirectory "..\..")).Path
$workspaceRoot = (Resolve-Path (Join-Path $repositoryRoot "..\..")).Path
$outputsRoot = Join-Path $workspaceRoot "outputs"
New-Item -ItemType Directory -Force -Path $outputsRoot | Out-Null

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss_fff"
    $OutputDirectory = Join-Path $outputsRoot "tokenscope-viewport-acceptance-$stamp"
}

$outputFullPath = [IO.Path]::GetFullPath($OutputDirectory)
$outputsFullPath = [IO.Path]::GetFullPath($outputsRoot).TrimEnd(
    [IO.Path]::DirectorySeparatorChar,
    [IO.Path]::AltDirectorySeparatorChar)
$outputsPrefix = $outputsFullPath + [IO.Path]::DirectorySeparatorChar
if (-not $outputFullPath.StartsWith($outputsPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "OutputDirectory must be a new child of '$outputsFullPath'."
}
if (Test-Path -LiteralPath $outputFullPath) {
    throw "OutputDirectory already exists: $outputFullPath"
}
New-Item -ItemType Directory -Path $outputFullPath | Out-Null

$runtimeDirectory = Join-Path $outputFullPath "runtime"
$edgeProfilesDirectory = Join-Path $outputFullPath "edge-profiles"
New-Item -ItemType Directory -Path $runtimeDirectory,$edgeProfilesDirectory | Out-Null

$summaryPath = Join-Path $outputFullPath "summary.json"
$commandsPath = Join-Path $outputFullPath "commands.txt"
$cliStdoutPath = Join-Path $outputFullPath "cli.stdout.log"
$cliStderrPath = Join-Path $outputFullPath "cli.stderr.log"
$buildLogPath = Join-Path $outputFullPath "cli-build.log"
$endpointPath = Join-Path $runtimeDirectory "dashboard.endpoint"
$settingsPath = Join-Path $runtimeDirectory "settings.json"
$databasePath = Join-Path $runtimeDirectory "tokenscope.db"
$fixtureSeedPath = Join-Path $outputFullPath "semantic-conflict-seed.mjs"
$fixtureSeedLogPath = Join-Path $outputFullPath "semantic-conflict-seed.log"
$publicDemoGeneratorPath = Join-Path $specDirectory "generate-public-demo-fixture.mjs"
$publicDemoSessionsRoot = Join-Path $outputFullPath "dense-public-sessions"
$publicDemoManifestPath = Join-Path $publicDemoSessionsRoot "public-demo-manifest.json"
$publicDemoGeneratorLogPath = Join-Path $outputFullPath "dense-public-generator.log"
$publicDemoApiPath = Join-Path $outputFullPath "dense-public-api-seed.json"
$diagnosticsApiPath = Join-Path $outputFullPath "api-diagnostics.json"
$overviewApiPath = Join-Path $outputFullPath "api-overview.json"
$packagedSessionsRoot = (Resolve-Path (
    Join-Path $repositoryRoot "packaging\fixtures\codex-sessions"
)).Path
$sessionsRoot = $packagedSessionsRoot
$cliProject = Join-Path $repositoryRoot "src\TokenScope.Cli\TokenScope.Cli.csproj"
$cliDll = Join-Path $repositoryRoot "src\TokenScope.Cli\bin\Release\net8.0\TokenScope.Cli.dll"

$commands = New-Object System.Collections.Generic.List[string]
$results = New-Object System.Collections.Generic.List[object]
$checks = New-Object System.Collections.Generic.List[object]
$cliProcess = $null
$fatalError = $null
$dashboardUri = $null
$token = $null
$overviewIndexedSessions = $null
$overviewChildSessions = $null
$semanticConflictApiGate = $null
$publicDemoManifest = $null
$publicDemoFixtureGate = $null
$publicDemoApiGate = $null
$publicDemoLiveTailGate = $null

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

function Get-ExecutablePath {
    param([System.Diagnostics.Process]$Process)

    $running = Get-Process -Id $Process.Id -ErrorAction SilentlyContinue
    if ($null -eq $running) {
        return $null
    }
    try {
        return [IO.Path]::GetFullPath($running.Path)
    }
    catch {
        return $null
    }
}

function Stop-VerifiedProcess {
    param(
        [System.Diagnostics.Process]$Process,
        [string]$ExpectedExecutable,
        [string]$Purpose
    )

    if ($null -eq $Process) {
        return
    }
    $running = Get-Process -Id $Process.Id -ErrorAction SilentlyContinue
    if ($null -eq $running) {
        return
    }

    $actualPath = Get-ExecutablePath -Process $Process
    $expectedPath = [IO.Path]::GetFullPath($ExpectedExecutable)
    if ($null -eq $actualPath -or -not [string]::Equals(
        $actualPath,
        $expectedPath,
        [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to stop $Purpose PID $($Process.Id): executable path was not verified."
    }

    Stop-Process -Id $Process.Id -Force
    $running.WaitForExit(5000) | Out-Null
}

function Get-PngDimensions {
    param([string]$Path)

    $bytes = [IO.File]::ReadAllBytes($Path)
    $signature = [byte[]](137, 80, 78, 71, 13, 10, 26, 10)
    if ($bytes.Length -lt 24) {
        throw "PNG is too short: $Path"
    }
    for ($index = 0; $index -lt $signature.Length; $index++) {
        if ($bytes[$index] -ne $signature[$index]) {
            throw "PNG signature is invalid: $Path"
        }
    }

    $width = [uint32](
        ([uint32]$bytes[16] -shl 24) -bor
        ([uint32]$bytes[17] -shl 16) -bor
        ([uint32]$bytes[18] -shl 8) -bor
        [uint32]$bytes[19])
    $height = [uint32](
        ([uint32]$bytes[20] -shl 24) -bor
        ([uint32]$bytes[21] -shl 16) -bor
        ([uint32]$bytes[22] -shl 8) -bor
        [uint32]$bytes[23])
    return [pscustomobject]@{ width = [int]$width; height = [int]$height }
}

function Get-ViewUri {
    param(
        [uri]$Endpoint,
        [string]$View
    )

    $builder = [UriBuilder]$Endpoint
    $builder.Query = "view=$([uri]::EscapeDataString($View))"
    return $builder.Uri
}

function Get-RedactedUri {
    param([uri]$Uri)

    $builder = [UriBuilder]$Uri
    if (-not [string]::IsNullOrWhiteSpace($builder.Fragment)) {
        $builder.Fragment = "token=REDACTED"
    }
    return $builder.Uri.AbsoluteUri
}

function Invoke-CdpCommand {
    param(
        [System.Net.WebSockets.ClientWebSocket]$Socket,
        [int]$Id,
        [string]$Method,
        [hashtable]$Parameters,
        [int]$TimeoutMilliseconds
    )

    $payload = @{
        id = $Id
        method = $Method
        params = $Parameters
    } | ConvertTo-Json -Depth 20 -Compress
    $payloadBytes = [Text.Encoding]::UTF8.GetBytes($payload)
    $sendCancellation = [Threading.CancellationTokenSource]::new()
    try {
        $sendCancellation.CancelAfter($TimeoutMilliseconds)
        $null = $Socket.SendAsync(
            [ArraySegment[byte]]::new($payloadBytes),
            [Net.WebSockets.WebSocketMessageType]::Text,
            $true,
            $sendCancellation.Token).GetAwaiter().GetResult()
    }
    finally {
        $sendCancellation.Dispose()
    }

    while ($true) {
        $stream = [IO.MemoryStream]::new()
        try {
            do {
                $buffer = New-Object byte[] 65536
                $receiveCancellation = [Threading.CancellationTokenSource]::new()
                try {
                    $receiveCancellation.CancelAfter($TimeoutMilliseconds)
                    $receiveResult = $Socket.ReceiveAsync(
                        [ArraySegment[byte]]::new($buffer),
                        $receiveCancellation.Token).GetAwaiter().GetResult()
                }
                finally {
                    $receiveCancellation.Dispose()
                }
                if ($receiveResult.MessageType -eq
                    [Net.WebSockets.WebSocketMessageType]::Close) {
                    throw "The Edge DevTools socket closed before '$Method' completed."
                }
                $stream.Write($buffer, 0, $receiveResult.Count)
            } while (-not $receiveResult.EndOfMessage)

            $message = [Text.Encoding]::UTF8.GetString($stream.ToArray()) |
                ConvertFrom-Json
            if ($null -ne $message.id -and [int]$message.id -eq $Id) {
                if ($null -ne $message.error) {
                    throw "CDP '$Method' failed: $($message.error.message)"
                }
                return $message.result
            }
        }
        finally {
            $stream.Dispose()
        }
    }
}

function Invoke-CdpEvaluation {
    param(
        [System.Net.WebSockets.ClientWebSocket]$Socket,
        [ref]$CommandId,
        [string]$Expression,
        [int]$TimeoutMilliseconds,
        [bool]$AwaitPromise = $false
    )

    $CommandId.Value++
    $result = Invoke-CdpCommand `
        -Socket $Socket `
        -Id $CommandId.Value `
        -Method "Runtime.evaluate" `
        -Parameters @{
            expression = $Expression
            returnByValue = $true
            awaitPromise = $AwaitPromise
        } `
        -TimeoutMilliseconds $TimeoutMilliseconds
    if ($null -ne $result.exceptionDetails) {
        $details = $result.exceptionDetails | ConvertTo-Json -Depth 6 -Compress
        throw "CDP evaluation failed: $details"
    }
    return $result.result.value
}

function Invoke-ViewportCapture {
    param(
        [pscustomobject]$Case,
        [string]$BrowserExecutable,
        [uri]$Endpoint
    )

    $semanticConflictExpected =
        $script:FixtureMode -eq "semantic-conflict"
    $semanticConflictExpectedJs = if ($semanticConflictExpected) {
        "true"
    }
    else {
        "false"
    }
    $targetDashboardMode = if ($Case.view -eq "full") {
        "advanced"
    }
    else {
        ""
    }
    $targetDashboardModeJs = if ([string]::IsNullOrWhiteSpace($targetDashboardMode)) {
        "null"
    }
    else {
        "`"$targetDashboardMode`""
    }
    $viewUri = Get-ViewUri -Endpoint $Endpoint -View $Case.view
    $screenshotPath = Join-Path $script:outputFullPath "$($Case.name).png"
    $profilePath = Join-Path $script:edgeProfilesDirectory $Case.name
    $stdoutPath = Join-Path $script:outputFullPath "$($Case.name).edge.stdout.log"
    $stderrPath = Join-Path $script:outputFullPath "$($Case.name).edge.stderr.log"
    New-Item -ItemType Directory -Path $profilePath | Out-Null

    $edgeArgumentString = @(
        "--headless=new"
        "--disable-gpu"
        "--disable-extensions"
        "--disable-background-networking"
        "--disable-component-update"
        "--disable-sync"
        "--no-first-run"
        "--no-default-browser-check"
        "--force-color-profile=srgb"
        "--run-all-compositor-stages-before-draw"
        "--remote-debugging-port=0"
        "--window-size=$($Case.width),$($Case.height)"
        "--user-data-dir=`"$profilePath`""
        "`"$($viewUri.AbsoluteUri)`""
    ) -join " "
    $redactedCommand = @(
        "`"$BrowserExecutable`""
        "--headless=new"
        "--disable-gpu"
        "--disable-extensions"
        "--disable-background-networking"
        "--disable-component-update"
        "--disable-sync"
        "--no-first-run"
        "--no-default-browser-check"
        "--force-color-profile=srgb"
        "--run-all-compositor-stages-before-draw"
        "--remote-debugging-port=0"
        "--window-size=$($Case.width),$($Case.height)"
        "--user-data-dir=`"$profilePath`""
        "`"$(Get-RedactedUri -Uri $viewUri)`""
    ) -join " "
    $script:commands.Add($redactedCommand)

    $edgeProcess = $null
    $stdoutTask = $null
    $stderrTask = $null
    $completed = $false
    $exitCode = $null
    $captureError = $null
    $domMetrics = $null
    $domPassed = $false
    $socket = $null
    try {
        $startInfo = [Diagnostics.ProcessStartInfo]::new()
        $startInfo.FileName = $BrowserExecutable
        $startInfo.Arguments = $edgeArgumentString
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $edgeProcess = [Diagnostics.Process]::new()
        $edgeProcess.StartInfo = $startInfo
        if (-not $edgeProcess.Start()) {
            throw "Edge did not start for '$($Case.name)'."
        }
        $stdoutTask = $edgeProcess.StandardOutput.ReadToEndAsync()
        $stderrTask = $edgeProcess.StandardError.ReadToEndAsync()

        $edgeDeadline = [DateTime]::UtcNow.AddSeconds($script:EdgeTimeoutSeconds)
        $devToolsPortPath = Join-Path $profilePath "DevToolsActivePort"
        while ([DateTime]::UtcNow -lt $edgeDeadline -and
            -not (Test-Path -LiteralPath $devToolsPortPath)) {
            if ($edgeProcess.HasExited) {
                throw "Edge exited before publishing DevToolsActivePort for '$($Case.name)'."
            }
            Start-Sleep -Milliseconds 100
        }
        if (-not (Test-Path -LiteralPath $devToolsPortPath)) {
            throw "Edge did not publish DevToolsActivePort for '$($Case.name)'."
        }

        $portLines = @(Get-Content -Encoding ascii -LiteralPath $devToolsPortPath)
        $devToolsPort = 0
        if ($portLines.Count -lt 1 -or
            -not [int]::TryParse($portLines[0], [ref]$devToolsPort) -or
            $devToolsPort -lt 1) {
            throw "DevToolsActivePort was invalid for '$($Case.name)'."
        }

        $pageTarget = $null
        $viewOrigin = $viewUri.GetLeftPart([UriPartial]::Authority)
        while ([DateTime]::UtcNow -lt $edgeDeadline -and $null -eq $pageTarget) {
            try {
                $targets = Invoke-RestMethod `
                    -UseBasicParsing `
                    -Uri "http://127.0.0.1:$devToolsPort/json/list" `
                    -TimeoutSec 2
                $pageTarget = @($targets |
                    Where-Object {
                        $_.type -eq "page" -and
                        $_.webSocketDebuggerUrl -and
                        $_.url.StartsWith(
                            $viewOrigin,
                            [StringComparison]::OrdinalIgnoreCase)
                    } |
                    Select-Object -First 1)[0]
            }
            catch {
            }
            if ($null -eq $pageTarget) {
                Start-Sleep -Milliseconds 100
            }
        }
        if ($null -eq $pageTarget) {
            throw "Edge did not expose a page target for '$($Case.name)'."
        }

        $socket = [Net.WebSockets.ClientWebSocket]::new()
        $connectCancellation = [Threading.CancellationTokenSource]::new()
        try {
            $remainingMilliseconds = [Math]::Max(
                1000,
                [int]($edgeDeadline - [DateTime]::UtcNow).TotalMilliseconds)
            $connectCancellation.CancelAfter($remainingMilliseconds)
            $null = $socket.ConnectAsync(
                [uri]$pageTarget.webSocketDebuggerUrl,
                $connectCancellation.Token).GetAwaiter().GetResult()
        }
        finally {
            $connectCancellation.Dispose()
        }

        $cdpCommandId = 0
        $cdpCommandId++
        Invoke-CdpCommand `
            -Socket $socket `
            -Id $cdpCommandId `
            -Method "Page.enable" `
            -Parameters @{} `
            -TimeoutMilliseconds 5000 | Out-Null
        $cdpCommandId++
        Invoke-CdpCommand `
            -Socket $socket `
            -Id $cdpCommandId `
            -Method "Runtime.enable" `
            -Parameters @{} `
            -TimeoutMilliseconds 5000 | Out-Null
        Invoke-CdpEvaluation `
            -Socket $socket `
            -CommandId ([ref]$cdpCommandId) `
            -Expression @"
(() => {
  if (window.__tokenscopeViewportErrorGateInstalled) return true;
  window.__tokenscopeViewportErrorGateInstalled = true;
  window.__tokenscopeViewportErrors = [];
  const record = (kind, message, source = "", line = 0, column = 0) => {
    window.__tokenscopeViewportErrors.push({
      kind,
      message: String(message || "unknown error").slice(0, 2000),
      source: String(source || "").slice(0, 1000),
      line: Number(line) || 0,
      column: Number(column) || 0
    });
  };
  window.addEventListener("error", event => record(
    "error",
    event.error?.stack || event.message,
    event.filename,
    event.lineno,
    event.colno
  ), true);
  window.addEventListener("unhandledrejection", event => record(
    "unhandledrejection",
    event.reason?.stack || event.reason || "unhandled rejection"
  ), true);
  return true;
})()
"@ `
            -TimeoutMilliseconds 3000 | Out-Null
        $cdpCommandId++
        Invoke-CdpCommand `
            -Socket $socket `
            -Id $cdpCommandId `
            -Method "Emulation.setDeviceMetricsOverride" `
            -Parameters @{
                width = [int]$Case.width
                height = [int]$Case.height
                deviceScaleFactor = [double]$Case.scale
                mobile = $false
                screenWidth = [int]$Case.width
                screenHeight = [int]$Case.height
            } `
            -TimeoutMilliseconds 5000 | Out-Null

        $pageReady = $false
        while ([DateTime]::UtcNow -lt $edgeDeadline) {
            try {
                $pageReady = [bool](Invoke-CdpEvaluation `
                    -Socket $socket `
                    -CommandId ([ref]$cdpCommandId) `
                    -Expression @"
(() => document.readyState === "complete"
  && document.body?.dataset?.view === "$($Case.view)"
  && ($targetDashboardModeJs === null
    || (() => {
      if (document.body?.dataset?.dashboardMode === $targetDashboardModeJs) return true;
      document.querySelector('[data-dashboard-mode="$targetDashboardMode"]')?.click();
      return false;
    })())
  && document.querySelectorAll(".card[data-card-id]").length > 0
  && ($targetDashboardModeJs === null
    || document.querySelector('[data-card-id="runway-analytics"] > .layout-card-content'))
  && (!$semanticConflictExpectedJs
    || document.querySelector("#diagnostic-badge")?.textContent.trim() === "DEGRADED"))()
"@ `
                    -TimeoutMilliseconds 3000)
            }
            catch {
                $pageReady = $false
            }
            if ($pageReady) {
                break
            }
            Start-Sleep -Milliseconds 100
        }
        if (-not $pageReady) {
            throw "The dashboard did not reach a rendered state for '$($Case.name)'."
        }

        $cdpCommandId++
        Invoke-CdpCommand `
            -Socket $socket `
            -Id $cdpCommandId `
            -Method "Emulation.setDeviceMetricsOverride" `
            -Parameters @{
                width = [int]$Case.width
                height = [int]$Case.height
                deviceScaleFactor = [double]$Case.scale
                mobile = $false
                screenWidth = [int]$Case.width
                screenHeight = [int]$Case.height
            } `
            -TimeoutMilliseconds 5000 | Out-Null
        Invoke-CdpEvaluation `
            -Socket $socket `
            -CommandId ([ref]$cdpCommandId) `
            -Expression "new Promise(resolve => setTimeout(() => resolve(true), 1500))" `
            -TimeoutMilliseconds 3000 `
            -AwaitPromise $true | Out-Null
        if ($Case.view -eq "full") {
            Invoke-CdpEvaluation `
                -Socket $socket `
                -CommandId ([ref]$cdpCommandId) `
                -Expression @"
(() => {
  const card = document.querySelector('[data-card-id="runway-analytics"]');
  if (!card) return false;
  if (typeof setLayoutCardHeight === "function") {
    setLayoutCardHeight(card, 260);
  } else {
    card.dataset.layoutHeight = "260";
    card.classList.add("layout-height-fixed");
    card.style.setProperty("--layout-card-height", "260px");
  }
  return true;
})()
"@ `
                -TimeoutMilliseconds 3000 | Out-Null
        }
        Invoke-CdpEvaluation `
            -Socket $socket `
            -CommandId ([ref]$cdpCommandId) `
            -Expression "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))" `
            -TimeoutMilliseconds 3000 `
            -AwaitPromise $true | Out-Null

        $domMetrics = Invoke-CdpEvaluation `
            -Socket $socket `
            -CommandId ([ref]$cdpCommandId) `
            -Expression @"
(() => {
  const tolerance = 1;
  const expectedViewport = {
    width: $($Case.width),
    height: $($Case.height),
    devicePixelRatio: $($Case.scale)
  };
  const root = document.documentElement;
  const body = document.body;
  const isVisible = element => {
    const style = getComputedStyle(element);
    const rect = element.getBoundingClientRect();
    return style.display !== "none"
      && style.visibility !== "hidden"
      && rect.width > 0
      && rect.height > 0;
  };
  const cards = [...document.querySelectorAll(".card[data-card-id]")]
    .filter(isVisible)
    .map(element => {
      const rect = element.getBoundingClientRect();
      return {
        id: element.dataset.cardId || "",
        left: rect.left,
        right: rect.right,
        top: rect.top,
        bottom: rect.bottom,
        width: rect.width,
        height: rect.height,
        withinViewport: rect.left >= -tolerance
          && rect.right <= window.innerWidth + tolerance
      };
    });
  const compactCardOverlaps = [];
  if (document.body.dataset.view === "compact") {
    for (let leftIndex = 0; leftIndex < cards.length; leftIndex += 1) {
      for (let rightIndex = leftIndex + 1; rightIndex < cards.length; rightIndex += 1) {
        const leftCard = cards[leftIndex];
        const rightCard = cards[rightIndex];
        const horizontalOverlap = Math.min(leftCard.right, rightCard.right)
          - Math.max(leftCard.left, rightCard.left);
        const verticalOverlap = Math.min(leftCard.bottom, rightCard.bottom)
          - Math.max(leftCard.top, rightCard.top);
        if (horizontalOverlap > tolerance && verticalOverlap > tolerance) {
          compactCardOverlaps.push([leftCard.id, rightCard.id]);
        }
      }
    }
  }
  const cardIds = [...document.querySelectorAll(".card[data-card-id]")]
    .map(element => element.dataset.cardId || "");
  const duplicateCardIds = [...new Set(cardIds.filter(
    (id, index) => cardIds.indexOf(id) !== index
  ))];
  const elementIds = [...document.querySelectorAll("[id]")]
    .map(element => element.id);
  const duplicateElementIds = [...new Set(elementIds.filter(
    (id, index) => elementIds.indexOf(id) !== index
  ))];
  const qualityRows = [...document.querySelectorAll(".diagnostic-row")]
    .filter(row =>
      row.querySelector("details code")?.textContent.trim()
        === "codex-accounting-quality");
  const diagnosticBadge =
    document.querySelector("#diagnostic-badge")?.textContent.trim() || "";
  const sourceHealth =
    document.querySelector("#source-health")?.textContent.trim() || "";
  const diagnosticModules =
    document.querySelectorAll('[data-card-id="diagnostics"]').length;
  const moduleIdentityGate = diagnosticModules === 1
    && duplicateCardIds.length === 0
    && duplicateElementIds.length === 0;
  const semanticConflictGate = !$semanticConflictExpectedJs || (
    diagnosticBadge === "DEGRADED"
    && diagnosticBadge !== "HEALTHY"
    && sourceHealth === "\u9700\u8981\u68c0\u67e5"
    && sourceHealth !== "\u6570\u636e\u5b9e\u65f6"
    && qualityRows.length === 1
    && qualityRows[0].classList.contains("degraded")
    && qualityRows[0].querySelector(".diagnostic-state")
      ?.textContent.trim() === "\u90e8\u5206\u94fe\u8def"
    && qualityRows[0].querySelector("small")
      ?.textContent.includes(
        "\u51b2\u7a81\u6570\u636e\u5df2\u9694\u79bb")
  );
  const grid = document.querySelector("#dashboard-grid");
  const gridRect = grid?.getBoundingClientRect();
  const gridColumns = grid
    ? getComputedStyle(grid).gridTemplateColumns.trim().split(/\s+/).filter(Boolean)
    : [];
  const expectedCompactColumns = window.innerWidth <= 480 ? 1 : 2;
  const documentOverflowFree = root.scrollWidth <= root.clientWidth + tolerance
    && body.scrollWidth <= body.clientWidth + tolerance
    && body.scrollWidth <= window.innerWidth + tolerance;
  const viewportMetricsMatch = window.innerWidth === expectedViewport.width
    && window.innerHeight === expectedViewport.height
    && Math.abs(window.devicePixelRatio - expectedViewport.devicePixelRatio) < 0.01;
  const compactCardsWithinViewport = document.body.dataset.view !== "compact"
    || cards.every(card => card.withinViewport);
  const compactGridValid = document.body.dataset.view !== "compact"
    || (gridColumns.length === expectedCompactColumns
      && gridRect.left >= -tolerance
      && gridRect.right <= window.innerWidth + tolerance);
  const overlay = document.querySelector("#overlay-strip");
  const overlayRect = overlay?.getBoundingClientRect();
  const overlayChildren = overlay
    ? [...overlay.children].filter(isVisible)
    : [];
  const overlayVisible = document.body.dataset.view !== "overlay" || (
    isVisible(overlay)
    && overlayRect.left >= -tolerance
    && overlayRect.right <= window.innerWidth + tolerance
    && overlayRect.top >= -tolerance
    && overlayRect.bottom <= window.innerHeight + tolerance
    && overlayChildren.length === overlay.children.length
  );
  const capacityDeltaText = document.querySelector(
    '[data-capacity-metric="quota-delta"] strong'
  )?.textContent.trim() || "";
  const negativeCapacityDeltaVisible = /^-\d/.test(capacityDeltaText);
  const expectedCriticalCardIds = document.body.dataset.view === "full"
    ? [
      "usage-summary", "quota", "live", "runtime", "advanced-token-flow",
      "runway-analytics", "history", "quota-history", "processes", "sessions",
      "diagnostics"
    ]
    : document.body.dataset.view === "compact"
      ? ["usage-summary", "quota", "live", "runtime", "runway-analytics", "diagnostics"]
      : [];
  const criticalCardChecks = expectedCriticalCardIds.map(id => {
    const card = document.querySelector('.card[data-card-id="' + id + '"]');
    const heading = card?.querySelector("h2")?.innerText.trim() || "";
    const text = card?.innerText.replace(/\s+/g, " ").trim() || "";
    return {
      id,
      exists: Boolean(card),
      visible: Boolean(card && isVisible(card)),
      heading,
      textLength: text.length,
      nonEmpty: Boolean(heading && text.length > heading.length)
    };
  });
  const criticalCardsNonEmpty = criticalCardChecks.every(check =>
    check.exists && check.visible && check.nonEmpty);

  const criticalElementSelector = [
    ".card-head h2",
    ".card-head .source-badge",
    ".card-tools label",
    ".card-tools button",
    ".card-tools select",
    ".usage-summary-periods strong",
    ".usage-summary-periods small",
    ".usage-capacity-estimate strong",
    ".usage-capacity-estimate small",
    ".metric-split span",
    ".metric-split strong",
    ".advanced-control-grid label",
    ".advanced-control-grid input",
    ".advanced-control-grid select",
    ".advanced-control-grid button",
    ".advanced-analytics-meta",
    ".runway-panel header span",
    ".runway-panel header strong",
    ".runway-primary",
    ".runway-panel p",
    ".runway-panel small",
    ".history-custom-range label",
    ".history-custom-range input",
    ".history-custom-range button",
    ".chart-legend span",
    ".process-tree strong",
    ".process-tree small",
    ".process-resource-values",
    ".session-catalog-controls input",
    ".session-catalog-controls select",
    ".session-catalog-controls button",
    ".session-title-cell strong",
    ".session-title-cell small",
    ".project-cell strong",
    ".project-cell small",
    ".diagnostic-row strong",
    ".diagnostic-row small",
    ".diagnostic-row code",
    "#overlay-strip > *"
  ].join(",");
  const explicitHorizontalScrollAncestor = element => {
    let current = element.parentElement;
    while (current && current !== document.body) {
      const style = getComputedStyle(current);
      if (/^(auto|scroll)$/.test(style.overflowX)
          && current.scrollWidth > current.clientWidth + tolerance) {
        return current;
      }
      current = current.parentElement;
    }
    return null;
  };
  const hasIntentionalVisualHiddenAncestor = element => {
    let current = element;
    while (current && current !== document.body) {
      const style = getComputedStyle(current);
      const rect = current.getBoundingClientRect();
      const zeroClip = /^rect\(0(?:px)?,\s*0(?:px)?,\s*0(?:px)?,\s*0(?:px)?\)$/
        .test(style.clip.replace(/\s+/g, ""))
        || style.clipPath.replace(/\s+/g, "").toLowerCase() === "inset(50%)";
      const overflowHidden = style.overflow === "hidden"
        || (style.overflowX === "hidden" && style.overflowY === "hidden");
      if (style.position === "absolute"
          && rect.width <= 1
          && rect.height <= 1
          && overflowHidden
          && zeroClip) {
        return true;
      }
      current = current.parentElement;
    }
    return false;
  };
  const criticalElementText = element => (element.innerText
    || element.value
    || element.getAttribute("placeholder")
    || element.getAttribute("aria-label")
    || "").replace(/\s+/g, " ").trim();
  const criticalElementChecks = [...document.querySelectorAll(criticalElementSelector)]
    .filter(element => {
      const emptyPassiveCode = element.matches("code")
        && !element.matches("input, select, button")
        && !criticalElementText(element);
      return !element.closest("[hidden], .sr-only")
        && !hasIntentionalVisualHiddenAncestor(element)
        && !emptyPassiveCode
        && isVisible(element);
    })
    .map((element, index) => {
      const rect = element.getBoundingClientRect();
      const style = getComputedStyle(element);
      const scrollAncestor = explicitHorizontalScrollAncestor(element);
      const isControl = element.matches("input, select, button");
      const text = criticalElementText(element);
      const withinViewport = rect.left >= -tolerance
        && rect.right <= window.innerWidth + tolerance;
      const contentOverflows = !isControl
        && element.clientWidth > 0
        && element.scrollWidth > element.clientWidth + tolerance;
      const wrappingAllowed = !["nowrap", "pre"].includes(style.whiteSpace)
        && (
          ["anywhere", "break-word"].includes(style.overflowWrap)
          || ["break-all", "break-word"].includes(style.wordBreak)
          || !contentOverflows
        );
      const geometryReachable = withinViewport || Boolean(scrollAncestor);
      const contentReachable = !contentOverflows
        || wrappingAllowed
        || Boolean(scrollAncestor);
      const controlUsable = !isControl || (rect.width >= 24 && rect.height >= 20);
      const textGeometryUsable = isControl || (rect.width > 1 && rect.height > 1);
      return {
        index,
        tag: element.tagName.toLowerCase(),
        className: String(element.className || "").slice(0, 160),
        text: text.slice(0, 160),
        left: rect.left,
        right: rect.right,
        width: rect.width,
        clientWidth: element.clientWidth,
        scrollWidth: element.scrollWidth,
        whiteSpace: style.whiteSpace,
        overflowWrap: style.overflowWrap,
        wordBreak: style.wordBreak,
        scrollAncestor: scrollAncestor?.className || null,
        textGeometryUsable,
        passed: Boolean(text)
          && geometryReachable
          && contentReachable
          && controlUsable
          && textGeometryUsable
      };
    });
  const criticalElementViolations = criticalElementChecks.filter(check => !check.passed);
  const criticalElementsUnclipped = criticalElementChecks.length > 0
    && criticalElementViolations.length === 0;

  const quotaChart = document.querySelector("#quota-history-chart");
  const quotaSvg = quotaChart?.querySelector("svg");
  const quotaSeriesPaths = quotaSvg
    ? [...quotaSvg.querySelectorAll(".quota-history-line")]
    : [];
  const quotaUnexpectedSeries = quotaSvg
    ? [...quotaSvg.querySelectorAll(
      '.quota-history-series, .quota-history-fit-line, .quota-history-smoothed-line, polyline[class*="quota-history"]'
    )]
    : [];
  const quotaPath = quotaSeriesPaths[0] || null;
  const quotaPathData = quotaPath?.getAttribute("d")?.trim() || "";
  const quotaPathCommands = quotaPathData.match(/[A-Za-z]/g) || [];
  const quotaPathNumbers = quotaPathData.match(/-?\d+(?:\.\d+)?/g) || [];
  const quotaPathOnlyMoveLine = quotaPathData === ""
    || (
      quotaPathCommands.length > 0
      && quotaPathCommands[0] === "M"
      && quotaPathCommands.every(command => command === "M" || command === "L")
      && quotaPathNumbers.every(value => Number.isFinite(Number(value)))
      && !/NaN|Infinity/i.test(quotaPathData)
    );
  const quotaSubpaths = quotaPathData.match(/M[^M]*/g) || [];
  const singletonSubpaths = quotaSubpaths
    .filter(subpath => !(subpath.match(/L/g) || []).length)
    .map(subpath => {
      const match = /^M(-?\d+(?:\.\d+)?),(-?\d+(?:\.\d+)?)/.exec(subpath.trim());
      return match ? { x: Number(match[1]), y: Number(match[2]) } : null;
    })
    .filter(Boolean);
  const singletonMarkers = quotaChart
    ? [...quotaChart.querySelectorAll(".quota-history-single-sample circle")]
      .map(circle => ({
        x: Number(circle.getAttribute("cx")),
        y: Number(circle.getAttribute("cy")),
        radius: Number(circle.getAttribute("r")),
        title: circle.querySelector("title")?.textContent.trim() || ""
      }))
    : [];
  const samePoint = (left, right) => Math.abs(left.x - right.x) <= 0.05
    && Math.abs(left.y - right.y) <= 0.05;
  const quotaSingletonMarkerGate = singletonMarkers.length === singletonSubpaths.length
    && singletonMarkers.every(marker =>
      Number.isFinite(marker.x)
      && Number.isFinite(marker.y)
      && marker.radius > 0
      && Boolean(marker.title)
      && singletonSubpaths.some(point => samePoint(marker, point)))
    && singletonSubpaths.every(point =>
      singletonMarkers.some(marker => samePoint(marker, point)));
  const quotaEmptyStateConsistent = quotaPathData
    ? !quotaChart?.classList.contains("empty")
    : Boolean(quotaChart?.classList.contains("empty"));
  const quotaSeriesGate = document.body.dataset.view !== "full" || (
    isVisible(quotaChart)
    && quotaSeriesPaths.length === 1
    && quotaUnexpectedSeries.length === 0
    && quotaPathOnlyMoveLine
    && quotaSingletonMarkerGate
    && quotaEmptyStateConsistent
  );

  const runwayCard = document.querySelector('[data-card-id="runway-analytics"]');
  const runwayScrollRegion = runwayCard?.querySelector(".layout-card-scroll-region");
  const runwayPanels = runwayScrollRegion
    ? [...runwayScrollRegion.querySelectorAll(".runway-modes > .runway-panel")]
    : [];
  let runwayScrollMetrics = null;
  let runwayFixedHeightGate = document.body.dataset.view !== "full";
  if (document.body.dataset.view === "full" && runwayCard && runwayScrollRegion) {
    const originalScrollTop = runwayScrollRegion.scrollTop;
    const maximumScrollTop = Math.max(
      0,
      runwayScrollRegion.scrollHeight - runwayScrollRegion.clientHeight
    );
    runwayScrollRegion.scrollTop = maximumScrollTop;
    const actualScrollTop = runwayScrollRegion.scrollTop;
    const regionRect = runwayScrollRegion.getBoundingClientRect();
    const lastPanelRect = runwayPanels.at(-1)?.getBoundingClientRect() || null;
    const reachedEnd = maximumScrollTop <= tolerance
      || Math.abs(actualScrollTop - maximumScrollTop) <= tolerance;
    const lastPanelReachable = Boolean(lastPanelRect)
      && lastPanelRect.bottom <= regionRect.bottom + tolerance
      && lastPanelRect.bottom >= regionRect.top - tolerance;
    const fixedHeight = Math.abs(runwayCard.getBoundingClientRect().height - 260) <= tolerance
      && runwayCard.classList.contains("layout-height-fixed");
    runwayFixedHeightGate = fixedHeight
      && runwayScrollRegion.clientHeight > 0
      && runwayPanels.length === 3
      && reachedEnd
      && lastPanelReachable;
    runwayScrollMetrics = {
      fixedHeight,
      cardHeight: runwayCard.getBoundingClientRect().height,
      clientHeight: runwayScrollRegion.clientHeight,
      scrollHeight: runwayScrollRegion.scrollHeight,
      maximumScrollTop,
      actualScrollTop,
      panelCount: runwayPanels.length,
      reachedEnd,
      lastPanelReachable
    };
    runwayScrollRegion.scrollTop = originalScrollTop;
  }
  const runtimeErrors = Array.isArray(window.__tokenscopeViewportErrors)
    ? window.__tokenscopeViewportErrors.slice(0, 20)
    : [];
  const runtimeErrorGate = runtimeErrors.length === 0;
  return {
    view: document.body.dataset.view,
    innerWidth: window.innerWidth,
    innerHeight: window.innerHeight,
    devicePixelRatio: window.devicePixelRatio,
    expectedViewport,
    viewportMetricsMatch,
    documentElement: {
      scrollWidth: root.scrollWidth,
      clientWidth: root.clientWidth
    },
    body: {
      scrollWidth: body.scrollWidth,
      clientWidth: body.clientWidth
    },
    documentOverflowFree,
    visibleCardCount: cards.length,
    cardViolations: cards.filter(card => !card.withinViewport),
    compactCardOverlaps,
    cardIds,
    duplicateCardIds,
    duplicateElementIds,
    diagnosticBadge,
    sourceHealth,
    diagnosticModules,
    accountingQualityRows: qualityRows.length,
    accountingQualityClass: qualityRows[0]?.className || null,
    moduleIdentityGate,
    semanticConflictExpected: $semanticConflictExpectedJs,
    semanticConflictGate,
    grid: gridRect ? {
      left: gridRect.left,
      right: gridRect.right,
      width: gridRect.width,
      computedColumns: gridColumns,
      expectedCompactColumns
    } : null,
    compactCardsWithinViewport,
    compactGridValid,
    overlayVisible,
    capacityDeltaText,
    negativeCapacityDeltaVisible,
    targetDashboardMode: $targetDashboardModeJs,
    criticalCardChecks,
    criticalCardsNonEmpty,
    criticalElementCount: criticalElementChecks.length,
    criticalElementViolations,
    criticalElementsUnclipped,
    quotaHistory: {
      visible: Boolean(quotaChart && isVisible(quotaChart)),
      seriesPathCount: quotaSeriesPaths.length,
      unexpectedSeriesCount: quotaUnexpectedSeries.length,
      pathDataLength: quotaPathData.length,
      pathCommandCount: quotaPathCommands.length,
      pathCommandKinds: [...new Set(quotaPathCommands)],
      pathOnlyMoveLine: quotaPathOnlyMoveLine,
      subpathCount: quotaSubpaths.length,
      singletonSubpathCount: singletonSubpaths.length,
      singletonMarkerCount: singletonMarkers.length,
      singletonMarkerGate: quotaSingletonMarkerGate,
      emptyStateConsistent: quotaEmptyStateConsistent,
      passed: quotaSeriesGate
    },
    runwayFixedHeight: runwayScrollMetrics,
    runwayFixedHeightGate,
    runtimeErrors,
    runtimeErrorGate,
    passed: viewportMetricsMatch
      && documentOverflowFree
      && compactCardsWithinViewport
      && compactGridValid
      && compactCardOverlaps.length === 0
      && overlayVisible
      && !negativeCapacityDeltaVisible
      && moduleIdentityGate
      && semanticConflictGate
      && criticalCardsNonEmpty
      && criticalElementsUnclipped
      && quotaSeriesGate
      && runwayFixedHeightGate
      && runtimeErrorGate
  };
})()
"@ `
            -TimeoutMilliseconds 5000
        $domPassed = [bool]$domMetrics.passed
        if (-not $domPassed) {
            $captureError = "DOM overflow gate failed for '$($Case.name)'."
        }

        if ($semanticConflictExpected -and $Case.view -eq "full") {
            Invoke-CdpEvaluation `
                -Socket $socket `
                -CommandId ([ref]$cdpCommandId) `
                -Expression @"
(() => {
  document.querySelector('[data-card-id="diagnostics"]')
    ?.scrollIntoView({ block: "center", inline: "nearest" });
  return new Promise(resolve =>
    requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))));
})()
"@ `
                -TimeoutMilliseconds 3000 `
                -AwaitPromise $true | Out-Null
        }

        $cdpCommandId++
        $captureResult = Invoke-CdpCommand `
            -Socket $socket `
            -Id $cdpCommandId `
            -Method "Page.captureScreenshot" `
            -Parameters @{
                format = "png"
                fromSurface = $true
                captureBeyondViewport = $false
            } `
            -TimeoutMilliseconds 15000
        if ([string]::IsNullOrWhiteSpace($captureResult.data)) {
            throw "CDP did not return screenshot data for '$($Case.name)'."
        }
        [IO.File]::WriteAllBytes(
            $screenshotPath,
            [Convert]::FromBase64String($captureResult.data))
        $script:commands.Add(
            "CDP $($Case.name): Emulation.setDeviceMetricsOverride($($Case.width)x$($Case.height)@$($Case.scale)); Runtime.evaluate visual/runtime gate; Page.captureScreenshot -> `"$screenshotPath`"")

        try {
            $cdpCommandId++
            Invoke-CdpCommand `
                -Socket $socket `
                -Id $cdpCommandId `
                -Method "Browser.close" `
                -Parameters @{} `
                -TimeoutMilliseconds 3000 | Out-Null
        }
        catch {
        }
        if ($null -ne $socket) {
            $socket.Dispose()
            $socket = $null
        }
        $completed = $edgeProcess.WaitForExit(5000)
        if (-not $completed) {
            Stop-VerifiedProcess `
                -Process $edgeProcess `
                -ExpectedExecutable $BrowserExecutable `
                -Purpose "Edge viewport capture"
            throw "Edge did not close after capture for '$($Case.name)'."
        }
        $edgeProcess.WaitForExit()
        $exitCode = $edgeProcess.ExitCode
        if ($exitCode -ne 0) {
            throw "Edge exited with code $exitCode for '$($Case.name)'."
        }
    }
    catch {
        if ($null -eq $captureError) {
            $captureError = $_.Exception.Message
        }
        if ($null -ne $edgeProcess) {
            Stop-VerifiedProcess `
                -Process $edgeProcess `
                -ExpectedExecutable $BrowserExecutable `
                -Purpose "Edge viewport capture cleanup"
        }
    }
    finally {
        if ($null -ne $socket) {
            $socket.Dispose()
        }
        if ($null -ne $stdoutTask) {
            $stdoutTask.GetAwaiter().GetResult() |
                Set-Content -LiteralPath $stdoutPath -Encoding utf8
        }
        elseif (-not (Test-Path -LiteralPath $stdoutPath)) {
            Set-Content -LiteralPath $stdoutPath -Encoding utf8 -Value ""
        }
        if ($null -ne $stderrTask) {
            $stderrTask.GetAwaiter().GetResult() |
                Set-Content -LiteralPath $stderrPath -Encoding utf8
        }
        elseif (-not (Test-Path -LiteralPath $stderrPath)) {
            Set-Content -LiteralPath $stderrPath -Encoding utf8 -Value ""
        }
    }

    $actual = $null
    $sha256 = $null
    $byteLength = $null
    $dimensionPassed = $false
    if (Test-Path -LiteralPath $screenshotPath) {
        try {
            $actual = Get-PngDimensions -Path $screenshotPath
            $sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $screenshotPath).Hash.ToLowerInvariant()
            $byteLength = (Get-Item -LiteralPath $screenshotPath).Length
            $dimensionPassed = $actual.width -eq $Case.expectedPixelWidth -and
                $actual.height -eq $Case.expectedPixelHeight
            if (-not $dimensionPassed -and $null -eq $captureError) {
                $captureError = "Expected $($Case.expectedPixelWidth)x$($Case.expectedPixelHeight), got $($actual.width)x$($actual.height)."
            }
        }
        catch {
            if ($null -eq $captureError) {
                $captureError = $_.Exception.Message
            }
        }
    }

    $passed = $completed -and $exitCode -eq 0 -and $dimensionPassed -and $domPassed -and
        -not [string]::IsNullOrWhiteSpace($sha256) -and $byteLength -gt 0
    $result = [pscustomobject]@{
        name = $Case.name
        view = $Case.view
        requestedCssViewport = [pscustomobject]@{
            width = $Case.width
            height = $Case.height
        }
        deviceScaleFactor = $Case.scale
        targetDashboardMode = if ([string]::IsNullOrWhiteSpace($targetDashboardMode)) {
            $null
        }
        else {
            $targetDashboardMode
        }
        expectedPixelDimensions = [pscustomobject]@{
            width = $Case.expectedPixelWidth
            height = $Case.expectedPixelHeight
        }
        actualPixelDimensions = if ($null -eq $actual) {
            $null
        }
        else {
            [pscustomobject]@{ width = $actual.width; height = $actual.height }
        }
        sha256 = $sha256
        byteLength = $byteLength
        screenshot = $screenshotPath
        edgeStdout = $stdoutPath
        edgeStderr = $stderrPath
        exitCode = $exitCode
        domOverflowGate = $domMetrics
        passed = $passed
        error = $captureError
    }
    $script:results.Add($result)
    Add-Check -Name "viewport-$($Case.name)" -Passed $passed -Evidence $screenshotPath
}

try {
    if ($FixtureMode -eq "dense-public") {
        if (-not (Test-Path -LiteralPath $publicDemoGeneratorPath)) {
            throw "Dense-public fixture generator not found: $publicDemoGeneratorPath"
        }

        $nodePath = (Get-Command node -ErrorAction Stop).Source
        $nodePath = (Resolve-Path -LiteralPath $nodePath).Path
        # Keep every generated baseline strictly before the live-tail events.
        # The generator anchors date-only fixtures at 12:00 UTC, which is still
        # in the future when this matrix runs during the first half of a UTC day.
        $anchorDate = [DateTime]::UtcNow.AddDays(-1).ToString("yyyy-MM-dd")
        $commands.Add(
            "`"$nodePath`" --no-warnings `"$publicDemoGeneratorPath`" `"$publicDemoSessionsRoot`" $anchorDate")
        $generatorOutput = & $nodePath --no-warnings `
            $publicDemoGeneratorPath `
            $publicDemoSessionsRoot `
            $anchorDate 2>&1
        $generatorExitCode = $LASTEXITCODE
        $generatorOutput |
            Set-Content -LiteralPath $publicDemoGeneratorLogPath -Encoding utf8
        Add-Check `
            -Name "dense-public-generator" `
            -Passed ($generatorExitCode -eq 0) `
            -Evidence $publicDemoGeneratorLogPath
        if ($generatorExitCode -ne 0) {
            throw "Dense-public fixture generation failed with exit code $generatorExitCode."
        }
        if (-not (Test-Path -LiteralPath $publicDemoManifestPath)) {
            throw "Dense-public fixture manifest was not generated."
        }

        $publicDemoManifest = Get-Content `
            -Raw `
            -Encoding utf8 `
            -LiteralPath $publicDemoManifestPath |
            ConvertFrom-Json
        $generatedJsonlCount = @(
            Get-ChildItem `
                -LiteralPath $publicDemoSessionsRoot `
                -Filter "*.jsonl" `
                -File `
                -Recurse
        ).Count
        $titleEntries = @($publicDemoManifest.titleMap)
        $tagEntries = @($publicDemoManifest.tagMap)
        $liveTailEntries = @($publicDemoManifest.liveTailMap)
        $uniqueTitleSessionCount = @(
            $titleEntries.sessionId |
                Sort-Object -Unique
        ).Count
        $uniqueTagSessionCount = @(
            $tagEntries.sessionId |
                Sort-Object -Unique
        ).Count
        $publicDemoFixtureGate = [pscustomobject]@{
            schema = [string]$publicDemoManifest.schema
            rootSessions = [int]$publicDemoManifest.rootSessions
            technicalSessions = [int]$publicDemoManifest.technicalSessions
            jsonlFiles = $generatedJsonlCount
            titleEntries = $titleEntries.Count
            tagEntries = $tagEntries.Count
            uniqueTitleSessions = $uniqueTitleSessionCount
            uniqueTagSessions = $uniqueTagSessionCount
            liveTailEntries = $liveTailEntries.Count
            expectedExactTokenTotal = [long]$publicDemoManifest.expectedExactTokenTotal
            passed =
                $publicDemoManifest.schema -eq "tokenscope.public-demo/v1" -and
                [int]$publicDemoManifest.rootSessions -eq 50 -and
                [int]$publicDemoManifest.technicalSessions -eq 100 -and
                $generatedJsonlCount -eq 150 -and
                $titleEntries.Count -eq 50 -and
                $tagEntries.Count -eq 50 -and
                $liveTailEntries.Count -eq 50 -and
                [long]$publicDemoManifest.expectedExactTokenTotal -gt 0 -and
                $uniqueTitleSessionCount -eq 50 -and
                $uniqueTagSessionCount -eq 50
        }
        Add-Check `
            -Name "dense-public-fixture-contract" `
            -Passed ([bool]$publicDemoFixtureGate.passed) `
            -Evidence $publicDemoManifestPath
        if (-not $publicDemoFixtureGate.passed) {
            throw "Dense-public fixture did not satisfy its 50 Root / 100 technical-session contract."
        }

        $sessionsRoot = [IO.Path]::GetFullPath($publicDemoSessionsRoot)
    }

    $settingsJson = @{
        codexOtelEnabled = $false
        captureMessageContent = $false
        historyBackfillEnabled = $false
        warmSessionLimit = 8
    } | ConvertTo-Json
    Set-Content -LiteralPath $settingsPath -Encoding ascii -Value $settingsJson

    if ([string]::IsNullOrWhiteSpace($EdgePath)) {
        $edgeCandidates = @(
            "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            "C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        )
        $EdgePath = $edgeCandidates |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
    }
    if ([string]::IsNullOrWhiteSpace($EdgePath) -or -not (Test-Path -LiteralPath $EdgePath)) {
        throw "Microsoft Edge was not found. Pass -EdgePath explicitly."
    }
    $EdgePath = (Resolve-Path -LiteralPath $EdgePath).Path

    $dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source
    $dotnetPath = (Resolve-Path -LiteralPath $dotnetPath).Path
    if (-not $SkipBuild) {
        $commands.Add(
            "`"$dotnetPath`" build `"$cliProject`" -c Release --no-restore -p:RestoreLockedMode=true")
        $buildOutput = & $dotnetPath build $cliProject `
            -c Release `
            --no-restore `
            -p:RestoreLockedMode=true 2>&1
        $buildExitCode = $LASTEXITCODE
        $buildOutput | Set-Content -LiteralPath $buildLogPath -Encoding utf8
        Add-Check -Name "cli-release-build" -Passed ($buildExitCode -eq 0) -Evidence $buildLogPath
        if ($buildExitCode -ne 0) {
            throw "TokenScope.Cli Release build failed with exit code $buildExitCode."
        }
    }

    if (-not (Test-Path -LiteralPath $cliDll)) {
        throw "TokenScope.Cli output not found: $cliDll"
    }

    $cliArgumentString = @(
        "`"$cliDll`""
        "--data-dir"
        "`"$runtimeDirectory`""
        "--sessions-root"
        "`"$sessionsRoot`""
        "--endpoint-file"
        "`"$endpointPath`""
        "--duration"
        "120"
        "--capture-content"
        "false"
        "--warm"
        "8"
        "--cold-delay"
        "0"
    ) -join " "
    $commands.Add(
        "`"$dotnetPath`" `"$cliDll`" --data-dir `"$runtimeDirectory`" --sessions-root `"$sessionsRoot`" --endpoint-file `"$endpointPath`" --duration 120 --capture-content false --warm 8 --cold-delay 0")
    $cliProcess = Start-Process `
        -FilePath $dotnetPath `
        -ArgumentList $cliArgumentString `
        -RedirectStandardOutput $cliStdoutPath `
        -RedirectStandardError $cliStderrPath `
        -WindowStyle Hidden `
        -PassThru

    $startupDeadline = [DateTime]::UtcNow.AddSeconds($CliStartupTimeoutSeconds)
    while ([DateTime]::UtcNow -lt $startupDeadline) {
        if ($cliProcess.HasExited) {
            throw "TokenScope.Cli exited during startup with code $($cliProcess.ExitCode)."
        }
        if (Test-Path -LiteralPath $endpointPath) {
            $endpointValue = (Get-Content -Raw -Encoding utf8 -LiteralPath $endpointPath).Trim()
            if (-not [string]::IsNullOrWhiteSpace($endpointValue)) {
                $dashboardUri = [uri]$endpointValue
                break
            }
        }
        Start-Sleep -Milliseconds 200
    }
    if ($null -eq $dashboardUri) {
        throw "TokenScope.Cli did not publish its endpoint within ${CliStartupTimeoutSeconds}s."
    }

    $tokenMatch = [regex]::Match($dashboardUri.Fragment.TrimStart("#"), "(?:^|&)token=([^&]+)")
    if (-not $tokenMatch.Success) {
        throw "The dashboard endpoint omitted its fragment token."
    }
    $token = [uri]::UnescapeDataString($tokenMatch.Groups[1].Value)
    Add-Check -Name "fragment-token-present" -Passed $true -Evidence "endpoint-file (token omitted)"

    $baseBuilder = [UriBuilder]$dashboardUri
    $baseBuilder.Query = ""
    $baseBuilder.Fragment = ""
    if ($FixtureMode -eq "semantic-conflict") {
        @'
import { DatabaseSync } from "node:sqlite";

const database = new DatabaseSync(process.argv[2]);
try {
  database.exec("PRAGMA busy_timeout = 5000;");
  const qualityEpoch = Number(database.prepare(
    "SELECT MAX(epoch) AS epoch FROM accounting_quality_epochs"
  ).get().epoch);
  const insert = database.prepare(`
    INSERT INTO token_samples (
      event_key, raw_event_key, logical_event_key, token_ordinal,
      semantic_fingerprint, provider, session_id, observed_at,
      input_tokens, cached_input_tokens, cache_write_input_tokens,
      output_tokens, reasoning_output_tokens, total_tokens,
      delta_input_tokens, delta_cached_input_tokens,
      delta_cache_write_input_tokens, delta_output_tokens,
      delta_reasoning_output_tokens, delta_total_tokens,
      is_baseline, provenance, quality_epoch
    ) VALUES (
      ?, ?, 'fixture-logical-token-ordinal-0', 0, ?,
      'codex', 'fixture-semantic-conflict', '2026-07-28T05:00:00.0000000Z',
      100, 10, 0, 20, 5, 125,
      NULL, NULL, NULL, NULL, NULL, NULL,
      1, 'local_exact', ?
    );
  `);
  const accepted = insert.run(
    "fixture-existing-event", "fixture-existing-event",
    "fixture-fingerprint-a", qualityEpoch);
  const quarantined = insert.run(
    "fixture-conflicting-event", "fixture-conflicting-event",
    "fixture-fingerprint-b", qualityEpoch);
  const conflicts = database.prepare(`
    SELECT COUNT(*) AS rows, COALESCE(SUM(occurrences), 0) AS occurrences
    FROM logical_token_conflicts
    WHERE quality_epoch = ? AND provider = 'codex'
      AND logical_event_key = 'fixture-logical-token-ordinal-0';
  `).get(qualityEpoch);
  const audit = {
    qualityEpoch,
    acceptedChanges: accepted.changes,
    quarantinedChanges: quarantined.changes,
    conflictRows: Number(conflicts.rows),
    conflictOccurrences: Number(conflicts.occurrences)
  };
  if (audit.acceptedChanges !== 1 || audit.quarantinedChanges !== 0
      || audit.conflictRows !== 1 || audit.conflictOccurrences !== 1) {
    throw new Error(`Semantic-conflict fixture failed: ${JSON.stringify(audit)}`);
  }
  console.log(JSON.stringify(audit));
} finally {
  database.close();
}
'@ | Set-Content -LiteralPath $fixtureSeedPath -Encoding utf8
        $commands.Add(
            "node --no-warnings `"$fixtureSeedPath`" `"$databasePath`"")
        $fixtureSeedOutput = & node --no-warnings $fixtureSeedPath $databasePath 2>&1
        $fixtureSeedExitCode = $LASTEXITCODE
        $fixtureSeedOutput |
            Set-Content -LiteralPath $fixtureSeedLogPath -Encoding utf8
        Add-Check `
            -Name "semantic-conflict-fixture-seed" `
            -Passed ($fixtureSeedExitCode -eq 0) `
            -Evidence $fixtureSeedLogPath
        if ($fixtureSeedExitCode -ne 0) {
            throw "The semantic-conflict fixture failed with exit code $fixtureSeedExitCode."
        }
    }

    $diagnosticsUri = [uri]::new($baseBuilder.Uri, "/api/v1/diagnostics")
    $diagnosticsResponse = Invoke-WebRequest `
        -UseBasicParsing `
        -Uri $diagnosticsUri `
        -Headers @{ "X-TokenScope-Token" = $token } `
        -TimeoutSec 5
    $diagnosticsResponse.Content |
        Set-Content -LiteralPath $diagnosticsApiPath -Encoding utf8
    $diagnostics = $diagnosticsResponse.Content | ConvertFrom-Json
    $accountingQualityRows = @($diagnostics | Where-Object {
        $_.sourceId -eq "codex-accounting-quality"
    })
    $expectedAccountingQualityState = if ($FixtureMode -eq "semantic-conflict") {
        "partial"
    }
    else {
        "healthy"
    }
    $semanticConflictApiGate = [pscustomobject]@{
        expectedState = $expectedAccountingQualityState
        actualState = if ($accountingQualityRows.Count -eq 1) {
            [string]($accountingQualityRows[0].state)
        }
        else {
            $null
        }
        rowCount = $accountingQualityRows.Count
        parseErrors = if ($accountingQualityRows.Count -eq 1) {
            [int]($accountingQualityRows[0].parseErrors)
        }
        else {
            $null
        }
        passed = $accountingQualityRows.Count -eq 1 -and
            $accountingQualityRows[0].state -eq $expectedAccountingQualityState -and
            ($FixtureMode -ne "semantic-conflict" -or
                [int]($accountingQualityRows[0].parseErrors) -ge 1)
    }
    Add-Check `
        -Name "fixture-accounting-quality-api" `
        -Passed ([bool]$semanticConflictApiGate.passed) `
        -Evidence $diagnosticsApiPath
    if (-not $semanticConflictApiGate.passed) {
        throw "The accounting-quality API did not match fixture mode '$FixtureMode'."
    }

    $overviewUri = [uri]::new($baseBuilder.Uri, "/api/v1/live")
    $minimumIndexedRootSessions = if ($FixtureMode -eq "dense-public") {
        [int]$publicDemoManifest.rootSessions
    }
    else {
        1
    }
    $indexDeadline = [DateTime]::UtcNow.AddSeconds($CliStartupTimeoutSeconds)
    $overviewReady = $false
    $overviewIndexCoveragePercent = 0.0
    while ([DateTime]::UtcNow -lt $indexDeadline) {
        try {
            $response = Invoke-WebRequest `
                -UseBasicParsing `
                -Uri $overviewUri `
                -Headers @{ "X-TokenScope-Token" = $token } `
                -TimeoutSec 3
            if ($response.StatusCode -eq 200) {
                $overview = $response.Content | ConvertFrom-Json
                $overviewIndexedSessions = [int]$overview.codex.indexedSessions
                $overviewChildSessions = [int]$overview.codex.childSessionCount
                $overviewIndexCoveragePercent =
                    [double]$overview.codex.indexCoveragePercent
                $densePublicIndexComplete =
                    $FixtureMode -ne "dense-public" -or
                    ($overviewIndexCoveragePercent -ge 100.0 -and
                        $overviewChildSessions -ge
                            [int]$publicDemoManifest.technicalSessions)
                if ($overviewIndexedSessions -ge $minimumIndexedRootSessions -and
                    $densePublicIndexComplete) {
                    $overviewReady = $true
                    break
                }
            }
        }
        catch {
        }
        Start-Sleep -Milliseconds 250
    }
    Add-Check `
        -Name "fixture-indexed-before-capture" `
        -Passed $overviewReady `
        -Evidence (
            "rootSessions=$overviewIndexedSessions; required=$minimumIndexedRootSessions; " +
            "technicalSessions=$overviewChildSessions; " +
            "indexCoverage=$overviewIndexCoveragePercent%")
    if (-not $overviewReady) {
        throw (
            "The fixture did not index at least $minimumIndexedRootSessions Root sessions " +
            "before the startup timeout.")
    }
    if ($FixtureMode -eq "dense-public") {
        $sessionsRootFullPath = [IO.Path]::GetFullPath(
            $publicDemoSessionsRoot).TrimEnd(
                [IO.Path]::DirectorySeparatorChar,
                [IO.Path]::AltDirectorySeparatorChar)
        $sessionsRootPrefix =
            $sessionsRootFullPath + [IO.Path]::DirectorySeparatorChar
        $appliedLiveTailWrites = 0
        $liveOrdinal = 0
        foreach ($entry in @($publicDemoManifest.liveTailMap)) {
            $targetPath = [IO.Path]::GetFullPath(
                (Join-Path $publicDemoSessionsRoot ([string]$entry.relativePath)))
            if (-not $targetPath.StartsWith(
                    $sessionsRootPrefix,
                    [StringComparison]::OrdinalIgnoreCase) -or
                -not (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
                throw "Dense-public live-tail target escaped or was missing: $targetPath"
            }

            $event = $entry.event
            if ([bool]$entry.live) {
                $observedAt = [DateTime]::UtcNow.AddSeconds(-15 * $liveOrdinal)
                $event.timestamp = $observedAt.ToString("o")
                $event.payload.rate_limits.primary.resets_at =
                    [DateTimeOffset]::new($observedAt.AddHours(3)).ToUnixTimeSeconds()
                $event.payload.rate_limits.secondary.resets_at =
                    [DateTimeOffset]::new($observedAt.AddDays(5)).ToUnixTimeSeconds()
                $liveOrdinal += 1
            }
            $line = ($event | ConvertTo-Json -Depth 10 -Compress) +
                [Environment]::NewLine
            [IO.File]::AppendAllText(
                $targetPath,
                $line,
                [Text.UTF8Encoding]::new($false))
            $appliedLiveTailWrites += 1
        }

        $expectedExactTokens = [long]$publicDemoManifest.expectedExactTokenTotal
        $exactUri = [uri]::new($baseBuilder.Uri, "/api/v1/overview/bootstrap?tz=UTC")
        $actualExactTokens = [long]0
        $exactReady = $false
        $exactDeadline = [DateTime]::UtcNow.AddSeconds($CliStartupTimeoutSeconds)
        while ([DateTime]::UtcNow -lt $exactDeadline) {
            try {
                $response = Invoke-WebRequest `
                    -UseBasicParsing `
                    -Uri $exactUri `
                    -Headers @{ "X-TokenScope-Token" = $token } `
                    -TimeoutSec 10
                if ($response.StatusCode -eq 200) {
                    $packet = $response.Content | ConvertFrom-Json
                    $actualExactTokens = [long]($packet.views.openai.usage |
                        Where-Object { $_.period -eq "all" }).exact
                    if ($actualExactTokens -eq $expectedExactTokens) {
                        $exactReady = $true
                        break
                    }
                    if ($actualExactTokens -gt $expectedExactTokens) {
                        break
                    }
                }
            }
            catch {
            }
            Start-Sleep -Milliseconds 250
        }
        $publicDemoLiveTailGate = [pscustomobject]@{
            expectedWrites = @($publicDemoManifest.liveTailMap).Count
            appliedWrites = $appliedLiveTailWrites
            expectedExactTokens = $expectedExactTokens
            actualExactTokens = $actualExactTokens
            passed = $exactReady -and
                $appliedLiveTailWrites -eq
                    @($publicDemoManifest.liveTailMap).Count
        }
        Add-Check `
            -Name "dense-public-live-exact-tail" `
            -Passed ([bool]$publicDemoLiveTailGate.passed) `
            -Evidence (
                "writes=$appliedLiveTailWrites; " +
                "exactTokens=$actualExactTokens/$expectedExactTokens")
        if (-not $publicDemoLiveTailGate.passed) {
            throw (
                "Dense-public live tail did not become exact before capture: " +
                "$actualExactTokens/$expectedExactTokens tokens.")
        }
    }
    $overview |
        ConvertTo-Json -Depth 10 |
        Set-Content -LiteralPath $overviewApiPath -Encoding utf8

    if ($FixtureMode -eq "dense-public") {
        $expectedTitleWrites = @($publicDemoManifest.titleMap).Count
        $expectedTagWrites = 0
        foreach ($entry in @($publicDemoManifest.tagMap)) {
            $expectedTagWrites += @($entry.tags).Count
        }

        $appliedTitleWrites = 0
        $appliedTagWrites = 0
        $persistedTitleMatches = 0
        $persistedTagMatches = 0
        $apiFailure = $null
        try {
            foreach ($entry in @($publicDemoManifest.titleMap)) {
                $providerSegment = [uri]::EscapeDataString([string]$entry.provider)
                $sessionSegment = [uri]::EscapeDataString([string]$entry.sessionId)
                $titleUri = [uri]::new(
                    $baseBuilder.Uri,
                    "/api/v1/sessions/$providerSegment/$sessionSegment/title")
                $titleJson = @{
                    displayAlias = [string]$entry.title
                } | ConvertTo-Json -Compress
                $titleResponse = Invoke-WebRequest `
                    -UseBasicParsing `
                    -Uri $titleUri `
                    -Method Put `
                    -Headers @{ "X-TokenScope-Token" = $token } `
                    -ContentType "application/json; charset=utf-8" `
                    -Body ([Text.Encoding]::UTF8.GetBytes($titleJson)) `
                    -TimeoutSec 5
                if ($titleResponse.StatusCode -ne 204) {
                    throw "Title API returned HTTP $($titleResponse.StatusCode)."
                }
                $appliedTitleWrites += 1
            }

            foreach ($entry in @($publicDemoManifest.tagMap)) {
                $providerSegment = [uri]::EscapeDataString([string]$entry.provider)
                $sessionSegment = [uri]::EscapeDataString([string]$entry.sessionId)
                $tagsUri = [uri]::new(
                    $baseBuilder.Uri,
                    "/api/v1/sessions/$providerSegment/$sessionSegment/tags")
                foreach ($tag in @($entry.tags)) {
                    $tagJson = @{
                        tag = [string]$tag
                    } | ConvertTo-Json -Compress
                    $tagResponse = Invoke-WebRequest `
                        -UseBasicParsing `
                        -Uri $tagsUri `
                        -Method Put `
                        -Headers @{ "X-TokenScope-Token" = $token } `
                        -ContentType "application/json; charset=utf-8" `
                        -Body ([Text.Encoding]::UTF8.GetBytes($tagJson)) `
                        -TimeoutSec 5
                    if ($tagResponse.StatusCode -ne 204) {
                        throw "Tag API returned HTTP $($tagResponse.StatusCode)."
                    }
                    $appliedTagWrites += 1
                }
            }

            $catalogUri = [uri]::new(
                $baseBuilder.Uri,
                "/api/v1/sessions/page?offset=0&limit=100&sessionKind=root&scope=all&titleMode=smart")
            $catalogResponse = Invoke-WebRequest `
                -UseBasicParsing `
                -Uri $catalogUri `
                -Headers @{ "X-TokenScope-Token" = $token } `
                -TimeoutSec 10
            $catalogPage = $catalogResponse.Content | ConvertFrom-Json
            $catalogBySession = @{}
            foreach ($item in @($catalogPage.items)) {
                $catalogBySession[[string]$item.sessionId] = $item
            }
            foreach ($entry in @($publicDemoManifest.titleMap)) {
                $sessionId = [string]$entry.sessionId
                if ($catalogBySession.ContainsKey($sessionId) -and
                    [string]$catalogBySession[$sessionId].displayTitle -eq
                        [string]$entry.title) {
                    $persistedTitleMatches += 1
                }
            }
            foreach ($entry in @($publicDemoManifest.tagMap)) {
                $sessionId = [string]$entry.sessionId
                if (-not $catalogBySession.ContainsKey($sessionId)) {
                    continue
                }
                $actualTags = @($catalogBySession[$sessionId].tags)
                foreach ($tag in @($entry.tags)) {
                    if ($actualTags -contains [string]$tag) {
                        $persistedTagMatches += 1
                    }
                }
            }
        }
        catch {
            $apiFailure = $_.Exception.Message
        }

        $publicDemoApiGate = [pscustomobject]@{
            expectedTitleWrites = $expectedTitleWrites
            appliedTitleWrites = $appliedTitleWrites
            persistedTitleMatches = $persistedTitleMatches
            expectedTagWrites = $expectedTagWrites
            appliedTagWrites = $appliedTagWrites
            persistedTagMatches = $persistedTagMatches
            failure = $apiFailure
            passed =
                $null -eq $apiFailure -and
                $appliedTitleWrites -eq $expectedTitleWrites -and
                $persistedTitleMatches -eq $expectedTitleWrites -and
                $appliedTagWrites -eq $expectedTagWrites -and
                $persistedTagMatches -eq $expectedTagWrites
        }
        $publicDemoApiGate |
            ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath $publicDemoApiPath -Encoding utf8
        Add-Check `
            -Name "dense-public-authenticated-title-tag-seed" `
            -Passed ([bool]$publicDemoApiGate.passed) `
            -Evidence $publicDemoApiPath
        if (-not $publicDemoApiGate.passed) {
            throw "Dense-public manual titles or tags were not fully persisted through the authenticated API."
        }
    }

    $viewportCases = @(
        [pscustomobject]@{
            name = "full-1150x900"
            view = "full"
            width = 1150
            height = 900
            scale = 1.0
            expectedPixelWidth = 1150
            expectedPixelHeight = 900
        },
        [pscustomobject]@{
            name = "full-1151x900"
            view = "full"
            width = 1151
            height = 900
            scale = 1.0
            expectedPixelWidth = 1151
            expectedPixelHeight = 900
        },
        [pscustomobject]@{
            name = "full-1366x768"
            view = "full"
            width = 1366
            height = 768
            scale = 1.0
            expectedPixelWidth = 1366
            expectedPixelHeight = 768
        },
        [pscustomobject]@{
            name = "full-1093x614-css"
            view = "full"
            width = 1093
            height = 614
            scale = 1.0
            expectedPixelWidth = 1093
            expectedPixelHeight = 614
        },
        [pscustomobject]@{
            name = "full-683x384-css"
            view = "full"
            width = 683
            height = 384
            scale = 1.0
            expectedPixelWidth = 683
            expectedPixelHeight = 384
        },
        [pscustomobject]@{
            name = "full-481x800-css"
            view = "full"
            width = 481
            height = 800
            scale = 1.0
            expectedPixelWidth = 481
            expectedPixelHeight = 800
        },
        [pscustomobject]@{
            name = "full-480x800-css"
            view = "full"
            width = 480
            height = 800
            scale = 1.0
            expectedPixelWidth = 480
            expectedPixelHeight = 800
        },
        [pscustomobject]@{
            name = "full-1366x768-dpi80"
            view = "full"
            width = 1366
            height = 768
            scale = 0.8
            expectedPixelWidth = 1093
            expectedPixelHeight = 614
        },
        [pscustomobject]@{
            name = "full-1536x864-dpi125"
            view = "full"
            width = 1536
            height = 864
            scale = 1.25
            expectedPixelWidth = 1920
            expectedPixelHeight = 1080
        },
        [pscustomobject]@{
            name = "full-2560x1440-dpi150"
            view = "full"
            width = 2560
            height = 1440
            scale = 1.5
            expectedPixelWidth = 3840
            expectedPixelHeight = 2160
        },
        [pscustomobject]@{
            name = "full-1366x768-dpi200"
            view = "full"
            width = 1366
            height = 768
            scale = 2.0
            expectedPixelWidth = 2732
            expectedPixelHeight = 1536
        },
        [pscustomobject]@{
            name = "full-3840x2160"
            view = "full"
            width = 3840
            height = 2160
            scale = 1.0
            expectedPixelWidth = 3840
            expectedPixelHeight = 2160
        },
        [pscustomobject]@{
            name = "compact-390x590"
            view = "compact"
            width = 390
            height = 590
            scale = 1.0
            expectedPixelWidth = 390
            expectedPixelHeight = 590
        },
        [pscustomobject]@{
            name = "overlay-760x160"
            view = "overlay"
            width = 760
            height = 160
            scale = 1.0
            expectedPixelWidth = 760
            expectedPixelHeight = 160
        },
        [pscustomobject]@{
            name = "compact-390x590-dpi150"
            view = "compact"
            width = 390
            height = 590
            scale = 1.5
            expectedPixelWidth = 585
            expectedPixelHeight = 885
        }
    )
    foreach ($case in $viewportCases) {
        Invoke-ViewportCapture -Case $case -BrowserExecutable $EdgePath -Endpoint $dashboardUri
    }
}
catch {
    $fatalError = $_.Exception.Message
    Add-Check -Name "runner-fatal-error" -Passed $false -Evidence $fatalError
}
finally {
    if ($null -ne $cliProcess) {
        try {
            Stop-VerifiedProcess `
                -Process $cliProcess `
                -ExpectedExecutable $dotnetPath `
                -Purpose "isolated TokenScope.Cli"
        }
        catch {
            $cleanupError = $_.Exception.Message
            if ($null -eq $fatalError) {
                $fatalError = $cleanupError
            }
            Add-Check -Name "cli-cleanup" -Passed $false -Evidence $cleanupError
        }
    }
    if (Test-Path -LiteralPath $endpointPath) {
        Remove-Item -LiteralPath $endpointPath -Force
    }

    $commands | Set-Content -LiteralPath $commandsPath -Encoding utf8
    $assetPaths = @(
        (Join-Path $repositoryRoot "src\TokenScope.App\wwwroot\index.html"),
        (Join-Path $repositoryRoot "src\TokenScope.App\wwwroot\app.js"),
        (Join-Path $repositoryRoot "src\TokenScope.App\wwwroot\styles.css")
    )
    $servedAssetsRoot = Join-Path $repositoryRoot "src\TokenScope.Cli\bin\Release\net8.0\wwwroot"
    $assetHashes = @(
        foreach ($assetPath in $assetPaths) {
            $servedPath = Join-Path $servedAssetsRoot (Split-Path -Leaf $assetPath)
            $sourceSha256 = if (Test-Path -LiteralPath $assetPath) {
                (Get-FileHash -Algorithm SHA256 -LiteralPath $assetPath).Hash.ToLowerInvariant()
            }
            else {
                $null
            }
            $servedSha256 = if (Test-Path -LiteralPath $servedPath) {
                (Get-FileHash -Algorithm SHA256 -LiteralPath $servedPath).Hash.ToLowerInvariant()
            }
            else {
                $null
            }
            [pscustomobject]@{
                path = $assetPath
                sha256 = $sourceSha256
                servedPath = $servedPath
                servedSha256 = $servedSha256
                matchesServedAsset = -not [string]::IsNullOrWhiteSpace($sourceSha256) -and
                    [string]::Equals(
                        $sourceSha256,
                        $servedSha256,
                        [StringComparison]::OrdinalIgnoreCase)
            }
        }
    )
    $assetsMatch = $assetHashes.Count -eq 3 -and
        ($assetHashes | Where-Object { -not $_.matchesServedAsset }).Count -eq 0
    Add-Check `
        -Name "served-assets-match-source" `
        -Passed $assetsMatch `
        -Evidence $servedAssetsRoot
    $allPassed = $null -eq $fatalError -and
        ($checks | Where-Object { -not $_.passed }).Count -eq 0 -and
        $results.Count -eq $viewportCases.Count
    $summary = [pscustomobject]@{
        schemaVersion = 1
        generatedAt = (Get-Date).ToUniversalTime().ToString("o")
        verificationType = "real-edge-headless-multi-viewport"
        fixtureMode = $FixtureMode
        passed = $allPassed
        fatalError = $fatalError
        repositoryRoot = $repositoryRoot
        outputDirectory = $outputFullPath
        fixtureSessionsRoot = $sessionsRoot
        fixtureIndexedSessions = $overviewIndexedSessions
        fixtureIndexedChildSessions = $overviewChildSessions
        fixtureSeed = if ($FixtureMode -eq "semantic-conflict") {
            [pscustomobject]@{
                script = $fixtureSeedPath
                log = $fixtureSeedLogPath
            }
        }
        else {
            $null
        }
        publicDemoFixture = if ($FixtureMode -eq "dense-public") {
            [pscustomobject]@{
                generator = $publicDemoGeneratorPath
                generatorLog = $publicDemoGeneratorLogPath
                manifest = $publicDemoManifestPath
                contract = $publicDemoFixtureGate
                liveExactTail = $publicDemoLiveTailGate
                authenticatedApiSeed = $publicDemoApiGate
            }
        }
        else {
            $null
        }
        accountingQualityApiGate = $semanticConflictApiGate
        apiEvidence = [pscustomobject]@{
            diagnostics = if (Test-Path -LiteralPath $diagnosticsApiPath) {
                $diagnosticsApiPath
            }
            else {
                $null
            }
            overview = if (Test-Path -LiteralPath $overviewApiPath) {
                $overviewApiPath
            }
            else {
                $null
            }
            publicDemoMutation = if (Test-Path -LiteralPath $publicDemoApiPath) {
                $publicDemoApiPath
            }
            else {
                $null
            }
        }
        otelEnabled = $false
        edge = if ([string]::IsNullOrWhiteSpace($EdgePath) -or
            -not (Test-Path -LiteralPath $EdgePath)) {
            $null
        }
        else {
            [pscustomobject]@{
                path = $EdgePath
                version = (Get-Item -LiteralPath $EdgePath).VersionInfo.ProductVersion
            }
        }
        cli = [pscustomobject]@{
            dll = $cliDll
            sha256 = if (Test-Path -LiteralPath $cliDll) {
                (Get-FileHash -Algorithm SHA256 -LiteralPath $cliDll).Hash.ToLowerInvariant()
            }
            else {
                $null
            }
            stdout = $cliStdoutPath
            stderr = $cliStderrPath
        }
        commands = $commandsPath
        assetHashes = $assetHashes
        checks = $checks
        captures = $results
    }
    $summary |
        ConvertTo-Json -Depth 10 |
        Set-Content -LiteralPath $summaryPath -Encoding utf8
}

Get-Content -Raw -Encoding utf8 -LiteralPath $summaryPath
if (-not $allPassed) {
    exit 1
}
