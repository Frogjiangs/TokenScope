using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.OpenTelemetry;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    private const int DefaultOtelReceiverPort = 4319;
    private const string OtelSnippetsReadOnlyNotice =
        "Read-only redacted preview. Copy explicitly and paste manually; TokenScope never modifies third-party configurations.";

    // Controlled machine-readable error code allowlist for /api/v1/harnesses/sources and /rescan.
    // Any unknown or free-text error value is collapsed to "unavailable" so usernames, paths, or
    // raw exception messages can never leak across local API responses.
    private static readonly HashSet<string> AllowedHarnessErrorCodes = new(StringComparer.Ordinal)
    {
        "access_denied",
        "collect_failed",
        "corrupt_db",
        "disabled",
        "io_error",
        "json_parse_failed",
        "not_found",
        "not_installed",
        "permission_denied",
        "probe_failed",
        "registry_unavailable",
        "sqlite_read_failed",
        "timeout",
        "unavailable",
        "unsupported_protocol",
        "unsupported_schema",
        "wsl_home_unresolved",
        "wsl_stopped"
    };

    private HarnessRescanLifecycle? _harnessRescanLifecycle;

    internal Func<DateTimeOffset> HarnessClock { get; set; } = static () => DateTimeOffset.UtcNow;
    internal TimeSpan HarnessRescanMinInterval { get; set; } = TimeSpan.FromSeconds(2);

    private HarnessRescanLifecycle BeginHarnessRescanGeneration(CancellationToken lifetimeToken)
    {
        var lifecycle = new HarnessRescanLifecycle(lifetimeToken);
        Volatile.Write(ref _harnessRescanLifecycle, lifecycle);
        return lifecycle;
    }

    private HarnessRescanLifecycle? DetachHarnessRescanLifecycleForShutdown()
    {
        var lifecycle = Interlocked.Exchange(ref _harnessRescanLifecycle, null);
        lifecycle?.BeginShutdown();
        return lifecycle;
    }

    private void AbortHarnessRescanGeneration(HarnessRescanLifecycle lifecycle)
    {
        lifecycle.BeginShutdown();
        Interlocked.CompareExchange(ref _harnessRescanLifecycle, null, lifecycle);
    }

    private static async Task DrainHarnessRescanLifecycleAsync(
        HarnessRescanLifecycle? lifecycle,
        CancellationToken cancellationToken)
    {
        if (lifecycle is null)
        {
            return;
        }

        await lifecycle.DrainAsync(SharedReadDrainLimit, cancellationToken).ConfigureAwait(false);
    }

    private void MapHarnessEndpoints(WebApplication app, HarnessRescanLifecycle rescanLifecycle)
    {
        app.MapGet("/api/v1/harnesses/overview", async Task<IResult> (HttpContext context) =>
            await HandleGetHarnessOverviewAsync(context));
        app.MapGet("/api/v1/harnesses/sources", async Task<IResult> (HttpContext context) =>
            await HandleGetHarnessSourcesAsync(context));
        app.MapPost("/api/v1/harnesses/rescan", async Task<IResult> (HttpContext context) =>
            await HandlePostHarnessRescanAsync(context, rescanLifecycle));
        app.MapGet("/api/v1/otel/snippets", IResult (HttpContext context) =>
            HandleGetOtelSnippets(context));
    }

    private Task<HarnessUsageOverviewSnapshot> ReadHarnessUsageOverviewAsync(
        AttachedHarnessServices attached,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        CancellationToken cancellationToken)
    {
        if (attached.UsageStore is null)
        {
            return HarnessUsageStore.TryGetUsageOverviewReadOnlyAsync(
                _repository.DatabasePath,
                fromUtc,
                toUtc,
                cancellationToken);
        }

        if (attached.UsageStore is HarnessUsageStore concreteStore)
        {
            return concreteStore.GetUsageOverviewReadOnlyOrEmptyAsync(fromUtc, toUtc, cancellationToken);
        }

        return attached.UsageStore.GetUsageOverviewAsync(fromUtc, toUtc, cancellationToken);
    }

    private Task<IReadOnlyList<HarnessRegistryEntry>> ReadHarnessRegistryEntriesAsync(
        AttachedHarnessServices attached,
        bool includeNotInstalled,
        CancellationToken cancellationToken)
    {
        if (attached.UsageStore is null)
        {
            return HarnessUsageStore.TryGetRegistryEntriesReadOnlyAsync(
                _repository.DatabasePath,
                includeNotInstalled,
                cancellationToken);
        }

        if (attached.UsageStore is HarnessUsageStore concreteStore)
        {
            return concreteStore.GetRegistryEntriesReadOnlyOrEmptyAsync(includeNotInstalled, cancellationToken);
        }

        return attached.UsageStore.GetRegistryEntriesAsync(includeNotInstalled, cancellationToken);
    }

    private static bool IsExactHeaderFlagEnabled(IHeaderDictionary headers, string headerName)
    {
        return headers.TryGetValue(headerName, out var values)
            && values.Count == 1
            && string.Equals(values[0], "1", StringComparison.Ordinal);
    }

    private async Task<IResult> HandleGetHarnessOverviewAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        if (!TryParseHarnessOverviewQuery(
                context.Request.Query,
                out var range,
                out var zone,
                out var errorCode,
                out var errorMessage))
        {
            return Results.BadRequest(new { error = errorMessage, errorCode });
        }

        var token = context.RequestAborted;
        var nowUtc = HarnessClock().ToUniversalTime();
        var window = ResolveHarnessRangeWindow(range, nowUtc, zone);
        var todayWindow = ResolveHarnessRangeWindow("today", nowUtc, zone);
        var last7dWindow = ResolveHarnessRangeWindow("7d", nowUtc, zone);
        var allWindow = ResolveHarnessRangeWindow("all", nowUtc, zone);

        var attached = Volatile.Read(ref _attachedHarnessServices);

        return await _runtimeMetrics.MeasureAsync(
            "harnesses.overview.read",
            async () =>
            {
                var rangeSnapshot = await ReadHarnessUsageOverviewAsync(
                    attached,
                    window.FromUtc,
                    window.QueryToUtc,
                    token).ConfigureAwait(false);
                var todaySnapshot = string.Equals(range, "today", StringComparison.Ordinal)
                    ? rangeSnapshot
                    : await ReadHarnessUsageOverviewAsync(
                        attached,
                        todayWindow.FromUtc,
                        todayWindow.QueryToUtc,
                        token).ConfigureAwait(false);
                var last7dSnapshot = string.Equals(range, "7d", StringComparison.Ordinal)
                    ? rangeSnapshot
                    : await ReadHarnessUsageOverviewAsync(
                        attached,
                        last7dWindow.FromUtc,
                        last7dWindow.QueryToUtc,
                        token).ConfigureAwait(false);
                var allSnapshot = string.Equals(range, "all", StringComparison.Ordinal)
                    ? rangeSnapshot
                    : await ReadHarnessUsageOverviewAsync(
                        attached,
                        fromUtc: allWindow.FromUtc,
                        toUtc: allWindow.QueryToUtc,
                        token).ConfigureAwait(false);
                var registryEntries = await ReadHarnessRegistryEntriesAsync(
                    attached,
                    includeNotInstalled: true,
                    token).ConfigureAwait(false);

                var mergedSlots = MergeHarnessSlots(
                    registryEntries,
                    attached.DiscoveryService?.CurrentStatuses,
                    attached.DiscoveryService?.CurrentProbes);
                var hiddenHarnesses = BuildHiddenHarnessSet(mergedSlots);
                var activeHarnessCount = CountVisibleActiveHarnesses(allSnapshot, hiddenHarnesses);

                var visibleRangeExact = default(ExactComponentTotals);
                var visibleRangeReasoning = Int128.Zero;
                var visibleByHarness = new List<HarnessOverviewRowDto>(rangeSnapshot.ByHarness.Count);
                foreach (var row in rangeSnapshot.ByHarness)
                {
                    var normalizedId = HarnessIds.Normalize(row.HarnessId);
                    if (hiddenHarnesses.Contains(normalizedId))
                    {
                        continue;
                    }

                    visibleRangeExact = visibleRangeExact.Add(SumComponents(row.ExactTokens));
                    visibleRangeReasoning += Math.Clamp(
                        Math.Max(0L, row.ExactTokens.ReasoningOutputTokens),
                        0L,
                        Math.Max(0L, row.ExactTokens.OutputTokens));
                    var publicId = ProjectPublicHarnessId(normalizedId, row.HarnessId);
                    var descriptor = HarnessRegistryDefaults.GetDescriptor(normalizedId);
                    var effectiveTier = ResolveEffectiveSourceTier(row, descriptor.DefaultSourceTier);
                    visibleByHarness.Add(new HarnessOverviewRowDto(
                        HarnessId: publicId,
                        DisplayName: SanitizeHarnessDisplayName(null, normalizedId, row.HarnessId),
                        SourceTier: (int)effectiveTier,
                        CatalogSourceTier: (int)descriptor.DefaultSourceTier,
                        InnerHarnessIds: ProjectPublicInnerHarnessIds(row.InnerHarnessIds),
                        EventCount: LosslessCount(row.EventCount),
                        SessionCount: LosslessCount(row.SessionCount),
                        ExactTokens: ToBreakdownDto(row.ExactTokens),
                        PartialTokens: ToBreakdownDto(row.PartialTokens),
                        EstimatedTokens: ToBreakdownDto(row.EstimatedTokens),
                        ExactCostUsd: row.ExactCostUsd,
                        EstimatedCostUsd: row.EstimatedCostUsd,
                        FirstObservedAt: row.FirstObservedAt,
                        LastObservedAt: row.LastObservedAt));
                }

                var rawRangeGlobalExact = SumComponents(rangeSnapshot.GlobalExactTokens);
                var rangeConserved = IsSnapshotExactConserved(rangeSnapshot)
                    && visibleRangeExact == rawRangeGlobalExact;

                var byBillingProvider = rangeSnapshot.ByBillingProvider
                    .Select(static row => new BillingProviderOverviewRowDto(
                        BillingProviderId: BillingProviderIds.Normalize(row.BillingProviderId),
                        EventCount: LosslessCount(row.EventCount),
                        SessionCount: LosslessCount(row.SessionCount),
                        ExactTokens: ToBreakdownDto(row.ExactTokens),
                        PartialTokens: ToBreakdownDto(row.PartialTokens),
                        EstimatedTokens: ToBreakdownDto(row.EstimatedTokens),
                        ExactCostUsd: row.ExactCostUsd,
                        EstimatedCostUsd: row.EstimatedCostUsd,
                        FirstObservedAt: row.FirstObservedAt,
                        LastObservedAt: row.LastObservedAt))
                    .ToArray();

                var visibleTodayExact = default(ExactComponentTotals);
                var visibleTodayReasoning = Int128.Zero;
                var visibleTodayByHarness = new List<HarnessTodayRowDto>(todaySnapshot.ByHarness.Count);
                foreach (var row in todaySnapshot.ByHarness)
                {
                    var normalizedId = HarnessIds.Normalize(row.HarnessId);
                    if (hiddenHarnesses.Contains(normalizedId))
                    {
                        continue;
                    }

                    visibleTodayExact = visibleTodayExact.Add(SumComponents(row.ExactTokens));
                    visibleTodayReasoning += Math.Clamp(
                        Math.Max(0L, row.ExactTokens.ReasoningOutputTokens),
                        0L,
                        Math.Max(0L, row.ExactTokens.OutputTokens));
                    var publicId = ProjectPublicHarnessId(normalizedId, row.HarnessId);
                    var descriptor = HarnessRegistryDefaults.GetDescriptor(normalizedId);
                    var effectiveTier = ResolveEffectiveSourceTier(row, descriptor.DefaultSourceTier);
                    visibleTodayByHarness.Add(new HarnessTodayRowDto(
                        HarnessId: publicId,
                        DisplayName: SanitizeHarnessDisplayName(null, normalizedId, row.HarnessId),
                        SourceTier: (int)effectiveTier,
                        CatalogSourceTier: (int)descriptor.DefaultSourceTier,
                        EventCount: LosslessCount(row.EventCount),
                        ExactTokens: ToBreakdownDto(row.ExactTokens),
                        EstimatedTokens: ToBreakdownDto(row.EstimatedTokens)));
                }

                var rawTodayGlobalExact = SumComponents(todaySnapshot.GlobalExactTokens);
                var todayConserved = IsSnapshotExactConserved(todaySnapshot)
                    && visibleTodayExact == rawTodayGlobalExact;

                var todayDto = new HarnessTodaySnapshotDto(
                    FromUtc: todayWindow.FromUtc!.Value,
                    ToUtc: todayWindow.ToUtc,
                    GlobalExactTokens: ToBreakdownDto(todaySnapshot.GlobalExactTokens),
                    GlobalEstimatedTokens: ToBreakdownDto(todaySnapshot.GlobalEstimatedTokens),
                    IsExactConserved: todayConserved,
                    ByHarness: visibleTodayByHarness.ToArray(),
                    VisibleExactTokens: ToBreakdownDto(visibleTodayExact, visibleTodayReasoning));

                var last7dByHarness = BuildExactTotalsByHarnessMap(
                    last7dSnapshot,
                    excludedHarnesses: hiddenHarnesses,
                    out _,
                    out _);

                var response = new HarnessOverviewResponseDto(
                    Range: range,
                    Tz: zone.Id,
                    GeneratedAt: nowUtc,
                    FromUtc: window.FromUtc,
                    ToUtc: window.ToUtc,
                    ActiveEventCount: LosslessCount(rangeSnapshot.ActiveEventCount),
                    ActiveSessionCount: LosslessCount(rangeSnapshot.ActiveSessionCount),
                    GlobalExactTokens: ToBreakdownDto(rangeSnapshot.GlobalExactTokens),
                    GlobalPartialTokens: ToBreakdownDto(rangeSnapshot.GlobalPartialTokens),
                    GlobalEstimatedTokens: ToBreakdownDto(rangeSnapshot.GlobalEstimatedTokens),
                    GlobalExactCostUsd: rangeSnapshot.GlobalExactCostUsd,
                    GlobalEstimatedCostUsd: rangeSnapshot.GlobalEstimatedCostUsd,
                    IsExactConserved: rangeConserved,
                    ByHarness: visibleByHarness.ToArray(),
                    ByBillingProvider: byBillingProvider,
                    Today: todayDto,
                    Last7dByHarness: last7dByHarness,
                    ActiveHarnessCount: activeHarnessCount,
                    VisibleExactTokens: ToBreakdownDto(visibleRangeExact, visibleRangeReasoning));

                return Results.Ok(response);
            }).ConfigureAwait(false);
    }

    private async Task<IResult> HandleGetHarnessSourcesAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        if (!TryParseHarnessSourcesQuery(context.Request.Query, out var includeNotInstalled))
        {
            return Results.BadRequest(new { error = "invalid_query", errorCode = "invalid_query" });
        }

        var attached = Volatile.Read(ref _attachedHarnessServices);
        var discovery = attached.DiscoveryService;
        // Snapshot discovery completion BEFORE reading sources: RefreshAsync persists registry entries
        // and publishes CurrentProbes/CurrentStatuses before updating _lastCycleCompletedUtcTicks, so
        // reading LastProbeAtUtc (same atomic source as HasCompletedInitialDiscovery) first guarantees
        // DiscoveryPending=false can never pair with pre-discovery stale sources.
        var lastProbeAtUtc = discovery?.LastProbeAtUtc;
        var discoveryPending = discovery is not null && lastProbeAtUtc is null;
        var sources = await _runtimeMetrics.MeasureAsync(
            "harnesses.sources.read",
            () => ReadHarnessSourcesAsync(attached, includeNotInstalled, context.RequestAborted)).ConfigureAwait(false);

        return Results.Ok(new HarnessSourcesResponseDto(
            GeneratedAt: HarnessClock().ToUniversalTime(),
            Sources: sources,
            Attached: discovery is not null,
            DiscoveryPending: discoveryPending,
            LastProbeAtUtc: lastProbeAtUtc));
    }

    private async Task<IResult> HandlePostHarnessRescanAsync(
        HttpContext context,
        HarnessRescanLifecycle lifecycle)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        if (context.Request.QueryString.HasValue)
        {
            return Results.BadRequest(new { error = "invalid_query", errorCode = "invalid_query" });
        }

        if (lifecycle.IsStopping)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var attached = Volatile.Read(ref _attachedHarnessServices);
        var discovery = attached.DiscoveryService;
        if (discovery is null)
        {
            IReadOnlyList<HarnessSourceDto> existingSources = Array.Empty<HarnessSourceDto>();
            if (attached.UsageStore is not null)
            {
                existingSources = await ReadHarnessSourcesAsync(
                    attached,
                    includeNotInstalled: false,
                    context.RequestAborted).ConfigureAwait(false);
            }

            return Results.Ok(new HarnessRescanResponseDto(
                GeneratedAt: HarnessClock().ToUniversalTime(),
                Attached: false,
                Throttled: false,
                InProgress: false,
                ProbedCount: 0,
                CollectedCount: 0,
                InstalledSlotCount: 0,
                ActiveSlotCount: 0,
                EventsRead: 0,
                EventsInserted: 0,
                CheckpointsFlushed: 0,
                RegistryWrites: 0,
                Sources: existingSources));
        }

        if (!await lifecycle.TryEnterAsync(context.RequestAborted).ConfigureAwait(false))
        {
            if (lifecycle.IsStopping)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var retrySeconds = Math.Max(1, (int)Math.Ceiling(HarnessRescanMinInterval.TotalSeconds));
            context.Response.Headers["Retry-After"] = retrySeconds.ToString(CultureInfo.InvariantCulture);
            return Results.Json(
                new
                {
                    error = "A harness rescan is already in progress.",
                    errorCode = "rescan_in_progress",
                    throttled = true,
                    inProgress = true,
                    retryAfterSeconds = retrySeconds
                },
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        try
        {
            if (lifecycle.IsStopping)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var minInterval = HarnessRescanMinInterval;
            var lastTimestamp = lifecycle.LastRescanTimestamp;
            if (minInterval > TimeSpan.Zero && lastTimestamp != 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(lastTimestamp);
                if (elapsed < minInterval)
                {
                    var retrySeconds = Math.Max(1, (int)Math.Ceiling((minInterval - elapsed).TotalSeconds));
                    context.Response.Headers["Retry-After"] = retrySeconds.ToString(CultureInfo.InvariantCulture);
                    return Results.Json(
                        new
                        {
                            error = "Harness rescan is rate-limited. Wait briefly before retrying.",
                            errorCode = "rescan_rate_limited",
                            throttled = true,
                            inProgress = false,
                            retryAfterSeconds = retrySeconds
                        },
                        statusCode: StatusCodes.Status429TooManyRequests);
                }
            }

            // Triggers one single-flight, rate-limited discovery and incremental sync refresh via
            // HarnessDiscoveryService.RefreshAsync(forceProbe: true). External harness sources and
            // configurations are strictly read-only; any writes are confined to TokenScope's local
            // harness sidecar tables and reported in the response counters below.
            if (!lifecycle.TryCreateLinkedCancellation(context.RequestAborted, out var linked) || linked is null)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            using (linked)
            {
                var cycle = await _runtimeMetrics.MeasureAsync(
                    "harnesses.rescan",
                    () => discovery.RefreshAsync(forceProbe: true, linked.Token)).ConfigureAwait(false);
                if (lifecycle.IsStopping)
                {
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }

                lifecycle.MarkRescanCompleted(Stopwatch.GetTimestamp());
                var sources = await ReadHarnessSourcesAsync(attached, includeNotInstalled: false, linked.Token)
                    .ConfigureAwait(false);

                return Results.Ok(new HarnessRescanResponseDto(
                    GeneratedAt: HarnessClock().ToUniversalTime(),
                    Attached: true,
                    Throttled: false,
                    InProgress: false,
                    ProbedCount: cycle.ProbedCount,
                    CollectedCount: cycle.CollectedCount,
                    InstalledSlotCount: cycle.InstalledSlotCount,
                    ActiveSlotCount: cycle.ActiveSlotCount,
                    EventsRead: cycle.EventsRead,
                    EventsInserted: cycle.EventsInserted,
                    CheckpointsFlushed: cycle.CheckpointsFlushed,
                    RegistryWrites: cycle.RegistryWrites,
                    Sources: sources));
            }
        }
        catch (OperationCanceledException) when (
            lifecycle.IsStopping
            && !context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            lifecycle.Exit();
        }
    }

    private IResult HandleGetOtelSnippets(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, private";
        if (context.Request.QueryString.HasValue)
        {
            return Results.BadRequest(new { error = "invalid_query", errorCode = "invalid_query" });
        }

        var port = ResolveOtelReceiverPort();
        var endpoint = $"http://127.0.0.1:{port}";
        var otlpEnabled = _otelRuntime?.Enabled ?? _settings.Current.CodexOtelEnabled;

        // Always pass secret: null on GET previews so real local Bearer secrets can never be disclosed here.
        OtelConfigSnippetItemDto[] snippets =
        [
            new(
                Id: "genai",
                HarnessId: "otlp",
                Title: "Generic GenAI (OTLP)",
                Format: "bash",
                Redacted: true,
                RedactedPreview: OtelConfigSnippetGallery.CreateGenAi(port, secret: null)),
            new(
                Id: "claude_code",
                HarnessId: HarnessIds.ClaudeCode,
                Title: "Claude Code",
                Format: "bash",
                Redacted: true,
                RedactedPreview: OtelConfigSnippetGallery.CreateClaudeCode(port, secret: null)),
            new(
                Id: "gemini_cli",
                HarnessId: HarnessIds.GeminiCli,
                Title: "Gemini CLI",
                Format: "json",
                Redacted: true,
                RedactedPreview: OtelConfigSnippetGallery.CreateGeminiCli(port)),
            new(
                Id: "gemini_env",
                HarnessId: HarnessIds.GeminiCli,
                Title: "Gemini CLI Environment",
                Format: "bash",
                Redacted: true,
                RedactedPreview: OtelConfigSnippetGallery.CreateGeminiEnvironment(secret: null))
        ];

        return Results.Ok(new OtelConfigSnippetsResponseDto(
            GeneratedAt: HarnessClock().ToUniversalTime(),
            Port: port,
            Endpoint: endpoint,
            OtlpEnabled: otlpEnabled,
            Redacted: true,
            ReadOnly: true,
            Notice: OtelSnippetsReadOnlyNotice,
            Snippets: snippets));
    }

    private async Task<HarnessBootstrapSummaryDto> ReadHarnessBootstrapSummaryAsync(
        TimeZoneInfo zone,
        DateTimeOffset snapshotAsOf,
        CancellationToken cancellationToken)
    {
        try
        {
            // Align both today and all-history sidecar queries to the bootstrap snapshot's AsOf
            // instant (with half-open [from, asOf) bounds) so a cached bootstrap never tears across midnight.
            var asOfUtc = snapshotAsOf.ToUniversalTime();
            var todayWindow = ResolveHarnessRangeWindow("today", asOfUtc, zone);
            var allWindow = ResolveHarnessRangeWindow("all", asOfUtc, zone);
            var attached = Volatile.Read(ref _attachedHarnessServices);

            var todayOverview = await ReadHarnessUsageOverviewAsync(
                attached,
                todayWindow.FromUtc,
                todayWindow.QueryToUtc,
                cancellationToken).ConfigureAwait(false);
            var allOverview = await ReadHarnessUsageOverviewAsync(
                attached,
                allWindow.FromUtc,
                allWindow.QueryToUtc,
                cancellationToken).ConfigureAwait(false);
            var registryEntries = await ReadHarnessRegistryEntriesAsync(
                attached,
                includeNotInstalled: true,
                cancellationToken).ConfigureAwait(false);

            var mergedSlots = MergeHarnessSlots(
                registryEntries,
                attached.DiscoveryService?.CurrentStatuses,
                attached.DiscoveryService?.CurrentProbes);
            var hiddenHarnesses = BuildHiddenHarnessSet(mergedSlots);
            var activeHarnessCount = CountVisibleActiveHarnesses(allOverview, hiddenHarnesses);

            // Compute todayByHarness and todayExactTokens over the exact same visible harness set,
            // and verify conservation against both the raw snapshots and the actual emitted map sum.
            var todayByHarness = BuildExactTotalsByHarnessMap(
                todayOverview,
                hiddenHarnesses,
                out var visibleTodayExactTotal,
                out var hiddenTodayExactTotal);
            var emittedTodayMapSum = SumEmittedTokenMap(todayByHarness);
            var rawTodayGlobalExact = SumComponents(todayOverview.GlobalExactTokens).Total;

            var isConserved = IsSnapshotExactConserved(todayOverview)
                && IsSnapshotExactConserved(allOverview)
                && visibleTodayExactTotal + hiddenTodayExactTotal == rawTodayGlobalExact
                && emittedTodayMapSum == visibleTodayExactTotal;

            return new HarnessBootstrapSummaryDto(
                ActiveHarnessCount: activeHarnessCount,
                TodayByHarness: todayByHarness,
                TodayExactTokens: LosslessCount(visibleTodayExactTotal),
                IsExactConserved: isConserved);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new HarnessBootstrapSummaryDto(
                ActiveHarnessCount: 0,
                TodayByHarness: new Dictionary<string, object>(StringComparer.Ordinal),
                TodayExactTokens: 0L,
                IsExactConserved: false);
        }
    }

    private async Task<IReadOnlyList<HarnessSourceDto>> ReadHarnessSourcesAsync(
        AttachedHarnessServices attached,
        bool includeNotInstalled,
        CancellationToken cancellationToken)
    {
        // Load all slots before merging so live CurrentProbes (including NotInstalled/Disabled)
        // can supersede stale persisted Active rows for the same slot before visibility filtering.
        var persisted = await ReadHarnessRegistryEntriesAsync(
            attached,
            includeNotInstalled: true,
            cancellationToken).ConfigureAwait(false);

        var mergedSlots = MergeHarnessSlots(
            persisted,
            attached.DiscoveryService?.CurrentStatuses,
            attached.DiscoveryService?.CurrentProbes);

        var activeTier1 = new HashSet<(string HarnessId, string PlatformEnv)>();
        foreach (var candidate in mergedSlots)
        {
            if (candidate.SourceTier == HarnessSourceTier.NativeResponseLedger
                && candidate.InstallState == HarnessInstallState.Active)
            {
                activeTier1.Add((candidate.HarnessId, candidate.PlatformEnv));
            }
        }

        var results = new List<HarnessSourceDto>(mergedSlots.Count);
        foreach (var candidate in mergedSlots)
        {
            if (!includeNotInstalled && candidate.InstallState == HarnessInstallState.NotInstalled)
            {
                continue;
            }

            var descriptor = HarnessRegistryDefaults.GetDescriptor(candidate.HarnessId);
            var isCorroboratingActiveTier1 =
                candidate.SourceTier == HarnessSourceTier.VerifiedOtlpGenAi
                && IsTier1ActiveOnPlatform(activeTier1, candidate.HarnessId, candidate.PlatformEnv);
            var dedupRole = HarnessRegistryDefaults.DeriveDedupRole(
                candidate.SourceTier,
                descriptor.IsWrapperShell,
                isCorroboratingActiveTier1);

            var publicId = ProjectPublicHarnessId(
                candidate.HarnessId,
                forceRedacted: candidate.HasRawPathSeparator);
            results.Add(new HarnessSourceDto(
                HarnessId: publicId,
                DisplayName: SanitizeHarnessDisplayName(
                    candidate.DisplayName,
                    candidate.HarnessId,
                    forceRedacted: candidate.HasRawPathSeparator),
                PlatformEnv: candidate.PlatformEnv,
                WslDistro: SanitizeWslDistro(candidate.PlatformEnv, candidate.WslDistro),
                SourceTier: (int)candidate.SourceTier,
                InstallState: HarnessStorageCodec.ToStorageValue(candidate.InstallState),
                DedupRole: dedupRole,
                LastActivityAt: candidate.LastActivityAt,
                ErrorCode: SanitizeErrorCode(candidate.LastErrorCode)));
        }

        results.Sort(static (left, right) =>
        {
            var tierComparison = left.SourceTier.CompareTo(right.SourceTier);
            if (tierComparison != 0)
            {
                return tierComparison;
            }

            var idComparison = string.CompareOrdinal(left.HarnessId, right.HarnessId);
            if (idComparison != 0)
            {
                return idComparison;
            }

            var envComparison = string.CompareOrdinal(left.PlatformEnv, right.PlatformEnv);
            if (envComparison != 0)
            {
                return envComparison;
            }

            var distroComparison = string.CompareOrdinal(left.WslDistro, right.WslDistro);
            if (distroComparison != 0)
            {
                return distroComparison;
            }

            return string.CompareOrdinal(left.InstallState, right.InstallState);
        });

        return results;
    }

    private int ResolveOtelReceiverPort()
    {
        if (_otelRuntime is not null && _otelRuntime.Port is >= 1 and <= 65_535)
        {
            return _otelRuntime.Port;
        }

        var configuredPort = _settings.Current.CodexOtelPort;
        return configuredPort is >= 1 and <= 65_535 ? configuredPort : DefaultOtelReceiverPort;
    }

    private static bool TryParseHarnessOverviewQuery(
        IQueryCollection query,
        out string range,
        out TimeZoneInfo zone,
        out string errorCode,
        out string errorMessage)
    {
        range = "today";
        zone = TimeZoneInfo.Utc;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        foreach (var pair in query)
        {
            if (pair.Key is not ("range" or "tz"))
            {
                errorCode = "invalid_query";
                errorMessage = "Unsupported query parameter.";
                return false;
            }

            if (pair.Value.Count != 1 || string.IsNullOrWhiteSpace(pair.Value[0]))
            {
                errorCode = "invalid_query";
                errorMessage = "Query parameters must be single non-empty values.";
                return false;
            }
        }

        var rawRange = query["range"].FirstOrDefault()?.Trim();
        if (rawRange is not null)
        {
            if (rawRange is not ("today" or "yesterday" or "7d" or "30d" or "90d" or "all"))
            {
                errorCode = "invalid_range";
                errorMessage = "Supported ranges: today, yesterday, 7d, 30d, 90d, all.";
                return false;
            }

            range = rawRange;
        }

        var rawTz = query["tz"].FirstOrDefault()?.Trim();
        if (rawTz is null)
        {
            zone = ResolveDefaultHarnessTimeZone();
            return true;
        }

        if (rawTz.Contains(' ', StringComparison.Ordinal))
        {
            errorCode = "invalid_tz";
            errorMessage = "Unknown time zone. Specify an IANA tz such as UTC or America/New_York.";
            return false;
        }

        try
        {
            var resolved = AnalyticsCalendar.Resolve(rawTz);
            if (!string.Equals(resolved.Id, "UTC", StringComparison.Ordinal) && !resolved.HasIanaId)
            {
                errorCode = "invalid_tz";
                errorMessage = "Unknown time zone. Specify an IANA tz such as UTC or America/New_York.";
                return false;
            }

            zone = resolved;
            return true;
        }
        catch (ArgumentException)
        {
            errorCode = "invalid_tz";
            errorMessage = "Unknown time zone. Specify an IANA tz such as UTC or America/New_York.";
            return false;
        }
    }

    private static bool TryParseHarnessSourcesQuery(
        IQueryCollection query,
        out bool includeNotInstalled)
    {
        includeNotInstalled = false;
        foreach (var pair in query)
        {
            if (!string.Equals(pair.Key, "includeNotInstalled", StringComparison.Ordinal))
            {
                return false;
            }

            if (pair.Value.Count != 1 || string.IsNullOrWhiteSpace(pair.Value[0]))
            {
                return false;
            }

            if (!bool.TryParse(pair.Value[0]!.Trim(), out includeNotInstalled))
            {
                return false;
            }
        }

        return true;
    }

    private static TimeZoneInfo ResolveDefaultHarnessTimeZone()
    {
        try
        {
            return OverviewQuery.LocalZone();
        }
        catch (ArgumentException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    private static DateTimeOffset ExclusiveToInclusiveQueryBound(DateTimeOffset exclusiveToUtc) =>
        exclusiveToUtc > DateTimeOffset.MinValue
            ? exclusiveToUtc.AddTicks(-1)
            : DateTimeOffset.MinValue;

    private static HarnessRangeWindow ResolveHarnessRangeWindow(
        string range,
        DateTimeOffset nowUtc,
        TimeZoneInfo zone)
    {
        var localDate = TimeZoneInfo.ConvertTime(nowUtc, zone).Date;
        DateTimeOffset DayStart(int offsetDays) =>
            AnalyticsCalendar.Midnight(localDate.AddDays(offsetDays), zone);

        // HarnessUsageStore SQL filters with inclusive `observed_at <= $to_utc` at 100ns ("O") precision.
        // Convert exclusive API upper bounds to inclusive query bounds (`toUtc - 1 tick`) while keeping
        // the original exclusive `ToUtc` in JSON DTOs.
        if (string.Equals(range, "yesterday", StringComparison.Ordinal))
        {
            var yesterdayEnd = DayStart(0);
            return new HarnessRangeWindow(
                DayStart(-1),
                yesterdayEnd,
                ExclusiveToInclusiveQueryBound(yesterdayEnd));
        }

        var queryToUtc = ExclusiveToInclusiveQueryBound(nowUtc);
        return range switch
        {
            "today" => new HarnessRangeWindow(DayStart(0), nowUtc, queryToUtc),
            "7d" => new HarnessRangeWindow(DayStart(-6), nowUtc, queryToUtc),
            "30d" => new HarnessRangeWindow(DayStart(-29), nowUtc, queryToUtc),
            "90d" => new HarnessRangeWindow(DayStart(-89), nowUtc, queryToUtc),
            _ => new HarnessRangeWindow(null, nowUtc, queryToUtc)
        };
    }

    private static string NormalizeInstanceSlot(string? rawSlot) =>
        string.IsNullOrWhiteSpace(rawSlot) ? "default" : rawSlot.Trim();

    private static List<SourceCandidate> MergeHarnessSlots(
        IReadOnlyList<HarnessRegistryEntry> persisted,
        IReadOnlyList<DiscoveredHarnessStatus>? inMemoryStatuses,
        IReadOnlyList<HarnessProbeResult>? inMemoryProbes)
    {
        var merged = new Dictionary<(string HarnessId, string InstanceSlot), SourceCandidate>();

        foreach (var entry in persisted)
        {
            var harnessId = HarnessIds.Normalize(entry.HarnessId);
            var slot = NormalizeInstanceSlot(entry.InstanceSlot);
            var probeAt = entry.LastProbeAt.ToUniversalTime();
            var key = (harnessId, slot);
            if (!merged.TryGetValue(key, out var existing) || probeAt >= existing.LastProbeAt)
            {
                merged[key] = new SourceCandidate(
                    HarnessId: harnessId,
                    InstanceSlot: slot,
                    DisplayName: entry.DisplayName,
                    SourceTier: entry.SourceTier,
                    InstallState: entry.InstallState,
                    PlatformEnv: HarnessPlatformEnvs.Normalize(entry.PlatformEnv),
                    WslDistro: entry.WslDistro,
                    LastProbeAt: probeAt,
                    LastActivityAt: entry.LastActivityAt?.ToUniversalTime(),
                    LastErrorCode: entry.LastErrorCode,
                    HasRawPathSeparator: ContainsRawPathSeparator(entry.HarnessId)
                        || (existing?.HasRawPathSeparator ?? false));
            }
        }

        var inMemoryStatusKeys = new HashSet<(string HarnessId, string InstanceSlot)>();
        if (inMemoryStatuses is not null)
        {
            foreach (var status in inMemoryStatuses)
            {
                var harnessId = HarnessIds.Normalize(status.HarnessId);
                var slot = NormalizeInstanceSlot(status.InstanceSlot);
                var probeAt = status.LastProbeAt.ToUniversalTime();
                var key = (harnessId, slot);
                if (!merged.TryGetValue(key, out var existing) || probeAt >= existing.LastProbeAt)
                {
                    merged[key] = new SourceCandidate(
                        HarnessId: harnessId,
                        InstanceSlot: slot,
                        DisplayName: status.DisplayName,
                        SourceTier: status.SourceTier,
                        InstallState: status.InstallState,
                        PlatformEnv: HarnessPlatformEnvs.Normalize(status.PlatformEnv),
                        WslDistro: status.WslDistro,
                        LastProbeAt: probeAt,
                        LastActivityAt: status.LastActivityAt?.ToUniversalTime(),
                        LastErrorCode: status.LastErrorCode,
                        HasRawPathSeparator: ContainsRawPathSeparator(status.HarnessId)
                            || (existing?.HasRawPathSeparator ?? false));
                    inMemoryStatusKeys.Add(key);
                }
            }
        }

        if (inMemoryProbes is not null)
        {
            foreach (var probe in inMemoryProbes)
            {
                var harnessId = HarnessIds.Normalize(probe.HarnessId);
                var slot = NormalizeInstanceSlot(probe.InstanceSlot);
                var probeAt = probe.ProbedAtUtc.ToUniversalTime();
                var key = (harnessId, slot);
                var probeHasRawPath = ContainsRawPathSeparator(probe.HarnessId);

                // CurrentStatuses carries post-collect effective state (such as Unavailable + collect
                // ErrorCode) for the same probe round; prefer it when already published at >= probeAt.
                if (inMemoryStatusKeys.Contains(key)
                    && merged.TryGetValue(key, out var statusEntry)
                    && statusEntry.LastProbeAt >= probeAt)
                {
                    if (probeHasRawPath && !statusEntry.HasRawPathSeparator)
                    {
                        merged[key] = statusEntry with { HasRawPathSeparator = true };
                    }

                    continue;
                }

                if (!merged.TryGetValue(key, out var existing) || probeAt >= existing.LastProbeAt)
                {
                    var descriptor = HarnessRegistryDefaults.GetDescriptor(harnessId);
                    merged[key] = new SourceCandidate(
                        HarnessId: harnessId,
                        InstanceSlot: slot,
                        DisplayName: existing?.DisplayName ?? descriptor.DisplayName,
                        SourceTier: existing?.SourceTier ?? descriptor.DefaultSourceTier,
                        InstallState: probe.InstallState,
                        PlatformEnv: HarnessPlatformEnvs.Normalize(probe.PlatformEnv),
                        WslDistro: probe.WslDistro,
                        LastProbeAt: probeAt,
                        LastActivityAt: probe.LastActivityAtUtc?.ToUniversalTime(),
                        LastErrorCode: probe.ErrorCode,
                        HasRawPathSeparator: probeHasRawPath
                            || (existing?.HasRawPathSeparator ?? false));
                }
            }
        }

        // A harness-level Disabled slot ("default") supersedes stale local slots of the same harness
        // on the same platform (e.g., an old persisted "windows" Active row), while preserving active
        // slots on other platforms such as WSL or OTLP loopback.
        var harnessLevelDisabled = merged.Values
            .Where(static candidate =>
                candidate.InstallState == HarnessInstallState.Disabled
                && string.Equals(candidate.InstanceSlot, "default", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (harnessLevelDisabled.Length > 0)
        {
            var keysToRemove = new List<(string HarnessId, string InstanceSlot)>();
            foreach (var disabled in harnessLevelDisabled)
            {
                foreach (var pair in merged)
                {
                    var candidate = pair.Value;
                    if (!string.Equals(candidate.HarnessId, disabled.HarnessId, StringComparison.Ordinal)
                        || string.Equals(candidate.InstanceSlot, disabled.InstanceSlot, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(candidate.PlatformEnv, disabled.PlatformEnv, StringComparison.Ordinal)
                        && candidate.LastProbeAt <= disabled.LastProbeAt)
                    {
                        keysToRemove.Add(pair.Key);
                    }
                }
            }

            foreach (var key in keysToRemove)
            {
                merged.Remove(key);
            }
        }

        return merged.Values.ToList();
    }

    private static HarnessSourceTier ResolveEffectiveSourceTier(
        HarnessUsageBreakdownRow row,
        HarnessSourceTier catalogTier)
    {
        // The store attributes each active event to its outer harness before aggregating the window.
        if (row.StrongestSourceTier is { } tier)
        {
            return tier;
        }

        // Older snapshots lack event tiers. Current registry slots cannot establish past contributions.
        if (SumComponents(row.ExactTokens).Total > Int128.Zero || SumComponents(row.PartialTokens).Total > Int128.Zero)
        {
            // T4 can only emit estimates.
            return catalogTier == HarnessSourceTier.FallbackEstimate ? HarnessSourceTier.VerifiedOtlpGenAi : catalogTier;
        }

        return SumComponents(row.EstimatedTokens).Total > Int128.Zero ? HarnessSourceTier.FallbackEstimate : catalogTier;
    }

    private static int CountVisibleActiveHarnesses(
        HarnessUsageOverviewSnapshot allOverview,
        IReadOnlySet<string> hiddenHarnesses)
    {
        var activeHarnesses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in allOverview.ByHarness)
        {
            var normalizedId = HarnessIds.Normalize(row.HarnessId);
            if (hiddenHarnesses.Contains(normalizedId))
            {
                continue;
            }

            if (SumComponents(row.ExactTokens).Total > Int128.Zero
                || SumComponents(row.PartialTokens).Total > Int128.Zero
                || SumComponents(row.EstimatedTokens).Total > Int128.Zero
                || row.EventCount > 0)
            {
                activeHarnesses.Add(normalizedId);
            }
        }

        return activeHarnesses.Count;
    }

    private static HashSet<string> BuildHiddenHarnessSet(IReadOnlyList<SourceCandidate> mergedSlots)
    {
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var hiddenCandidates = new HashSet<string>(StringComparer.Ordinal);

        foreach (var slot in mergedSlots)
        {
            if (slot.InstallState is HarnessInstallState.NotInstalled or HarnessInstallState.Disabled)
            {
                hiddenCandidates.Add(slot.HarnessId);
            }
            else
            {
                visible.Add(slot.HarnessId);
            }
        }

        hiddenCandidates.ExceptWith(visible);
        return hiddenCandidates;
    }

    private static bool IsTier1ActiveOnPlatform(
        HashSet<(string HarnessId, string PlatformEnv)> activeTier1,
        string normalizedHarnessId,
        string normalizedPlatformEnv)
    {
        if (activeTier1.Contains((normalizedHarnessId, normalizedPlatformEnv)))
        {
            return true;
        }

        return string.Equals(normalizedPlatformEnv, HarnessPlatformEnvs.OtlpLoopback, StringComparison.Ordinal)
            && (activeTier1.Contains((normalizedHarnessId, HarnessPlatformEnvs.Windows))
                || activeTier1.Contains((normalizedHarnessId, HarnessPlatformEnvs.Wsl)));
    }

    private static Dictionary<string, object> BuildExactTotalsByHarnessMap(
        HarnessUsageOverviewSnapshot snapshot,
        IReadOnlySet<string>? excludedHarnesses,
        out Int128 visibleExactTotal,
        out Int128 excludedExactTotal)
    {
        visibleExactTotal = Int128.Zero;
        excludedExactTotal = Int128.Zero;

        var sums = new Dictionary<string, Int128>(StringComparer.Ordinal);
        foreach (var row in snapshot.ByHarness)
        {
            var exactTotal = SumComponents(row.ExactTokens).Total;
            if (exactTotal <= Int128.Zero)
            {
                continue;
            }

            var normalizedId = HarnessIds.Normalize(row.HarnessId);
            if (excludedHarnesses is not null && excludedHarnesses.Contains(normalizedId))
            {
                excludedExactTotal += exactTotal;
                continue;
            }

            visibleExactTotal += exactTotal;
            var publicId = ProjectPublicHarnessId(normalizedId, row.HarnessId);
            sums[publicId] = sums.TryGetValue(publicId, out var existing)
                ? existing + exactTotal
                : exactTotal;
        }

        var result = new Dictionary<string, object>(sums.Count, StringComparer.Ordinal);
        foreach (var pair in sums
            .OrderByDescending(static entry => entry.Value)
            .ThenBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            result[pair.Key] = LosslessCount(pair.Value);
        }

        return result;
    }

    private static Int128 SumEmittedTokenMap(IReadOnlyDictionary<string, object> tokenMap)
    {
        Int128 sum = Int128.Zero;
        foreach (var value in tokenMap.Values)
        {
            switch (value)
            {
                case long count when count >= 0:
                    sum += count;
                    break;
                case string decimalText when Int128.TryParse(
                    decimalText,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var parsed):
                    sum += parsed;
                    break;
                default:
                    return (Int128)(-1);
            }
        }

        return sum;
    }

    private static bool IsSnapshotExactConserved(HarnessUsageOverviewSnapshot snapshot)
    {
        if (!snapshot.IsExactConserved)
        {
            return false;
        }

        var global = SumComponents(snapshot.GlobalExactTokens);
        var byHarness = default(ExactComponentTotals);
        foreach (var row in snapshot.ByHarness)
        {
            byHarness = byHarness.Add(SumComponents(row.ExactTokens));
        }

        var byProvider = default(ExactComponentTotals);
        foreach (var row in snapshot.ByBillingProvider)
        {
            byProvider = byProvider.Add(SumComponents(row.ExactTokens));
        }

        return byHarness == global && byProvider == global;
    }

    private static ExactComponentTotals SumComponents(HarnessTokenBreakdown breakdown)
    {
        return new ExactComponentTotals(
            Fresh: Math.Max(0L, breakdown.FreshInputTokens),
            Cached: Math.Max(0L, breakdown.CachedInputTokens),
            Write5m: Math.Max(0L, breakdown.CacheWrite5mTokens),
            Write1h: Math.Max(0L, breakdown.CacheWrite1hTokens),
            Output: Math.Max(0L, breakdown.OutputTokens));
    }

    private static HarnessTokenBreakdownDto ToBreakdownDto(HarnessTokenBreakdown breakdown)
    {
        var components = SumComponents(breakdown);
        Int128 reasoning = Math.Clamp(
            Math.Max(0L, breakdown.ReasoningOutputTokens),
            0L,
            Math.Max(0L, breakdown.OutputTokens));
        return ToBreakdownDto(components, reasoning);
    }

    private static HarnessTokenBreakdownDto ToBreakdownDto(
        ExactComponentTotals components,
        Int128 reasoningOutputTokens)
    {
        var clampedReasoning = reasoningOutputTokens < Int128.Zero
            ? Int128.Zero
            : reasoningOutputTokens > components.Output
                ? components.Output
                : reasoningOutputTokens;
        return new HarnessTokenBreakdownDto(
            FreshInputTokens: LosslessCount(components.Fresh),
            CachedInputTokens: LosslessCount(components.Cached),
            CacheWrite5mTokens: LosslessCount(components.Write5m),
            CacheWrite1hTokens: LosslessCount(components.Write1h),
            OutputTokens: LosslessCount(components.Output),
            ReasoningOutputTokens: LosslessCount(clampedReasoning),
            TotalTokens: LosslessCount(components.Total));
    }

    private static object LosslessCount(Int128 value)
    {
        var clamped = value < Int128.Zero ? Int128.Zero : value;
        return clamped <= OverviewUsageProjector.MaxSafe
            ? (long)clamped
            : clamped.ToString(CultureInfo.InvariantCulture);
    }

    private static bool ContainsRawPathSeparator(string? rawHarnessId)
    {
        if (string.IsNullOrWhiteSpace(rawHarnessId))
        {
            return false;
        }

        var trimmed = rawHarnessId.Trim();
        if (trimmed.StartsWith(HarnessIds.OtlpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[HarnessIds.OtlpPrefix.Length..];
        }

        return trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains(':', StringComparison.Ordinal);
    }

    private static bool IsPathPollutedHarnessId(
        string normalizedHarnessId,
        string? rawHarnessId = null,
        bool forceRedacted = false)
    {
        if (HarnessRegistryDefaults.BuiltinCatalog.ContainsKey(normalizedHarnessId)
            || string.Equals(normalizedHarnessId, HarnessIds.Unknown, StringComparison.Ordinal))
        {
            return false;
        }

        if (forceRedacted || ContainsRawPathSeparator(rawHarnessId))
        {
            return true;
        }

        var slug = HarnessIds.IsOtlpDynamic(normalizedHarnessId)
            ? normalizedHarnessId[HarnessIds.OtlpPrefix.Length..]
            : normalizedHarnessId;

        return IsSuspiciousPathOrUserSlug(slug);
    }

    private static string ComputeShortRedactionHash(string normalizedHarnessId)
    {
        var hash = SHA256.HashData(
            Encoding.UTF8.GetBytes("tokenscope:public-harness-id:v1|" + normalizedHarnessId));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static string ProjectPublicHarnessId(
        string normalizedHarnessId,
        string? rawHarnessId = null,
        bool forceRedacted = false)
    {
        if (!IsPathPollutedHarnessId(normalizedHarnessId, rawHarnessId, forceRedacted))
        {
            return normalizedHarnessId;
        }

        var shortHash = ComputeShortRedactionHash(normalizedHarnessId);
        return HarnessIds.IsOtlpDynamic(normalizedHarnessId)
            ? $"{HarnessIds.OtlpPrefix}redacted-{shortHash}"
            : $"redacted-{shortHash}";
    }

    private static IReadOnlyList<string> ProjectPublicInnerHarnessIds(IReadOnlyList<string> innerHarnessIds)
    {
        if (innerHarnessIds.Count == 0)
        {
            return Array.Empty<string>();
        }

        var projected = new List<string>(innerHarnessIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawInner in innerHarnessIds)
        {
            var normalizedInner = HarnessIds.Normalize(rawInner);
            var publicInner = ProjectPublicHarnessId(normalizedInner, rawInner);
            if (seen.Add(publicInner))
            {
                projected.Add(publicInner);
            }
        }

        return projected;
    }

    private static string SanitizeHarnessDisplayName(
        string? rawDisplayName,
        string normalizedHarnessId,
        string? rawHarnessId = null,
        bool forceRedacted = false)
    {
        // Built-in harnesses always return the canonical catalog display name so dirty/untrusted
        // registry data can never overwrite them or leak local usernames/paths.
        if (HarnessRegistryDefaults.BuiltinCatalog.TryGetValue(normalizedHarnessId, out var builtin))
        {
            return builtin.DisplayName;
        }

        if (string.Equals(normalizedHarnessId, HarnessIds.Unknown, StringComparison.Ordinal))
        {
            return HarnessRegistryDefaults.ResolveDisplayName(HarnessIds.Unknown);
        }

        if (HarnessIds.IsOtlpDynamic(normalizedHarnessId))
        {
            var suffix = normalizedHarnessId[HarnessIds.OtlpPrefix.Length..];
            return IsPathPollutedHarnessId(normalizedHarnessId, rawHarnessId, forceRedacted)
                ? "OTLP (custom)"
                : $"OTLP ({suffix})";
        }

        if (IsPathPollutedHarnessId(normalizedHarnessId, rawHarnessId, forceRedacted))
        {
            return "Custom Harness";
        }

        if (!string.IsNullOrWhiteSpace(rawDisplayName))
        {
            var trimmed = rawDisplayName.Trim();
            if (trimmed.Length <= 48
                && !trimmed.Contains("..", StringComparison.Ordinal)
                && trimmed.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is ' ' or '-' or '_' or '.')
                && string.Equals(HarnessIds.SanitizeSlug(trimmed), normalizedHarnessId, StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        return normalizedHarnessId;
    }

    private static bool IsSuspiciousPathOrUserSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug) || slug.Length > 48)
        {
            return true;
        }

        // Path indicators that survive HarnessIds.SanitizeSlug even when '/', '\', and ':' are stripped.
        if (slug.Contains("appdata", StringComparison.Ordinal)
            || slug.Contains("localappdata", StringComparison.Ordinal)
            || slug.Contains("userprofile", StringComparison.Ordinal)
            || slug.Contains("programdata", StringComparison.Ordinal)
            || slug.Contains("program_files", StringComparison.Ordinal)
            || slug.Contains("documents_and_settings", StringComparison.Ordinal)
            || slug.Contains("wsl_localhost", StringComparison.Ordinal))
        {
            return true;
        }

        var parts = slug.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return true;
        }

        var first = parts[0];

        // Leading Unix/macOS/WSL roots (both underscore-separated and slash-dropped, e.g.
        // "/home/path_bob_user/agent" -> "homepath_bob_useragent", "/Users/bob/agent" -> "usersbobagent").
        if (first is "users" or "home" or "mnt" or "var" or "opt" or "etc" or "tmp" or "private" or "root" or "usr")
        {
            return true;
        }

        if (first.StartsWith("home", StringComparison.Ordinal)
            || first.StartsWith("users", StringComparison.Ordinal)
            || first.StartsWith("filehome", StringComparison.Ordinal)
            || first.StartsWith("fileusers", StringComparison.Ordinal)
            || first.StartsWith("privatevar", StringComparison.Ordinal)
            || first.StartsWith("privatetmp", StringComparison.Ordinal)
            || first.StartsWith("privateetc", StringComparison.Ordinal)
            || first.StartsWith("varfolders", StringComparison.Ordinal)
            || first.StartsWith("varlib", StringComparison.Ordinal)
            || first.StartsWith("vartmp", StringComparison.Ordinal)
            || first.StartsWith("varlog", StringComparison.Ordinal)
            || first.StartsWith("varrun", StringComparison.Ordinal)
            || first.StartsWith("varhome", StringComparison.Ordinal)
            || first.StartsWith("usrlocal", StringComparison.Ordinal)
            || first.StartsWith("usrbin", StringComparison.Ordinal)
            || first.StartsWith("usrshare", StringComparison.Ordinal)
            || first.StartsWith("opthome", StringComparison.Ordinal)
            || first.StartsWith("optlocal", StringComparison.Ordinal)
            || first.StartsWith("optvar", StringComparison.Ordinal)
            || (first.StartsWith("tmp", StringComparison.Ordinal) && !first.StartsWith("tmpl", StringComparison.Ordinal))
            || (first.StartsWith("etc", StringComparison.Ordinal) && !first.StartsWith("etch", StringComparison.Ordinal))
            || (first.Length >= 5 && first.StartsWith("mnt", StringComparison.Ordinal) && char.IsAsciiLetter(first[3]))
            || (first.Length >= 10
                && first.StartsWith("file", StringComparison.Ordinal)
                && char.IsAsciiLetter(first[4])
                && StartsWithWindowsRootSegment(first.AsSpan(5))))
        {
            return true;
        }

        // Windows drive-letter roots: both underscore-separated ("c_users_...") and slash-dropped ("cusers...").
        if (parts.Length >= 2
            && first.Length == 1
            && char.IsAsciiLetter(first[0])
            && StartsWithWindowsRootSegment(parts[1]))
        {
            return true;
        }

        if (first.Length >= 5
            && char.IsAsciiLetter(first[0])
            && StartsWithWindowsRootSegment(first.AsSpan(1)))
        {
            return true;
        }

        // WSL UNC roots ("\\wsl.localhost\Distro\home\user" or "\\wsl$\Distro\home\user").
        if ((string.Equals(first, "wsl", StringComparison.Ordinal)
             && parts.Length >= 2
             && parts[1].StartsWith("localhost", StringComparison.Ordinal))
            || (first.StartsWith("wsl", StringComparison.Ordinal)
                && slug.Contains("home", StringComparison.Ordinal)))
        {
            return true;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part is "appdata" or "localappdata" or "roaming" or "userprofile" or "programdata")
            {
                return true;
            }

            if (i + 2 < parts.Length
                && string.Equals(part, "documents", StringComparison.Ordinal)
                && string.Equals(parts[i + 1], "and", StringComparison.Ordinal)
                && string.Equals(parts[i + 2], "settings", StringComparison.Ordinal))
            {
                return true;
            }

            if (i > 0
                && parts[i - 1].Length == 1
                && char.IsAsciiLetter(parts[i - 1][0])
                && (part.StartsWith("users", StringComparison.Ordinal)
                    || part.StartsWith("home", StringComparison.Ordinal)))
            {
                return true;
            }

            if (part.Length >= 6
                && char.IsAsciiLetter(part[0])
                && part.AsSpan(1).StartsWith("users", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StartsWithWindowsRootSegment(ReadOnlySpan<char> value) =>
        value.StartsWith("users", StringComparison.Ordinal)
        || value.StartsWith("home", StringComparison.Ordinal)
        || value.StartsWith("program", StringComparison.Ordinal)
        || value.StartsWith("windows", StringComparison.Ordinal)
        || value.StartsWith("documents", StringComparison.Ordinal)
        || value.StartsWith("winnt", StringComparison.Ordinal)
        || value.StartsWith("temp", StringComparison.Ordinal);

    private static string? SanitizeWslDistro(string normalizedPlatformEnv, string? rawDistro)
    {
        if (!string.Equals(normalizedPlatformEnv, HarnessPlatformEnvs.Wsl, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(rawDistro))
        {
            return null;
        }

        var trimmed = rawDistro.Trim();
        if (trimmed.Length > 64
            || trimmed.Contains("..", StringComparison.Ordinal)
            || !trimmed.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
        {
            return null;
        }

        return trimmed;
    }

    private static string? SanitizeErrorCode(string? rawErrorCode)
    {
        if (string.IsNullOrWhiteSpace(rawErrorCode))
        {
            return null;
        }

        var normalized = rawErrorCode.Trim().ToLowerInvariant();
        return AllowedHarnessErrorCodes.Contains(normalized)
            ? normalized
            : "unavailable";
    }

    private sealed class HarnessRescanLifecycle(CancellationToken lifetimeToken)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly CancellationToken _lifetimeToken = lifetimeToken;
        private long _lastRescanTimestamp;
        private int _stopping;
        private int _shutdownCtsDisposed;

        public bool IsStopping =>
            Volatile.Read(ref _stopping) != 0 || _lifetimeToken.IsCancellationRequested;

        public long LastRescanTimestamp => Interlocked.Read(ref _lastRescanTimestamp);

        public void MarkRescanCompleted(long timestamp) =>
            Interlocked.Exchange(ref _lastRescanTimestamp, timestamp);

        public void BeginShutdown()
        {
            if (Interlocked.Exchange(ref _stopping, 1) == 0)
            {
                try
                {
                    _shutdownCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public Task<bool> TryEnterAsync(CancellationToken cancellationToken) =>
            _gate.WaitAsync(0, cancellationToken);

        public void Exit() => _gate.Release();

        public bool TryCreateLinkedCancellation(
            CancellationToken requestAborted,
            out CancellationTokenSource? linked)
        {
            linked = null;
            if (IsStopping)
            {
                return false;
            }

            try
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(
                    requestAborted,
                    _shutdownCts.Token,
                    _lifetimeToken);
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public async Task<bool> DrainAsync(TimeSpan limit, CancellationToken cancellationToken)
        {
            BeginShutdown();
            var acquired = false;
            try
            {
                acquired = await _gate.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
                return acquired;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                if (acquired)
                {
                    if (Interlocked.Exchange(ref _shutdownCtsDisposed, 1) == 0)
                    {
                        try
                        {
                            _shutdownCts.Dispose();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }

                    _gate.Release();
                }
            }
        }
    }

    private readonly record struct HarnessRangeWindow(
        DateTimeOffset? FromUtc,
        DateTimeOffset ToUtc,
        DateTimeOffset QueryToUtc);

    private readonly record struct ExactComponentTotals(
        Int128 Fresh,
        Int128 Cached,
        Int128 Write5m,
        Int128 Write1h,
        Int128 Output)
    {
        public Int128 Total => Fresh + Cached + Write5m + Write1h + Output;

        public ExactComponentTotals Add(ExactComponentTotals other) => new(
            Fresh + other.Fresh,
            Cached + other.Cached,
            Write5m + other.Write5m,
            Write1h + other.Write1h,
            Output + other.Output);
    }

    private sealed record SourceCandidate(
        string HarnessId,
        string InstanceSlot,
        string DisplayName,
        HarnessSourceTier SourceTier,
        HarnessInstallState InstallState,
        string PlatformEnv,
        string? WslDistro,
        DateTimeOffset LastProbeAt,
        DateTimeOffset? LastActivityAt,
        string? LastErrorCode,
        bool HasRawPathSeparator);

    internal sealed record HarnessTokenBreakdownDto(
        object FreshInputTokens,
        object CachedInputTokens,
        object CacheWrite5mTokens,
        object CacheWrite1hTokens,
        object OutputTokens,
        object ReasoningOutputTokens,
        object TotalTokens);

    internal sealed record HarnessOverviewRowDto(
        string HarnessId,
        string DisplayName,
        int SourceTier,
        int CatalogSourceTier,
        IReadOnlyList<string> InnerHarnessIds,
        object EventCount,
        object SessionCount,
        HarnessTokenBreakdownDto ExactTokens,
        HarnessTokenBreakdownDto PartialTokens,
        HarnessTokenBreakdownDto EstimatedTokens,
        decimal ExactCostUsd,
        decimal EstimatedCostUsd,
        DateTimeOffset? FirstObservedAt,
        DateTimeOffset? LastObservedAt);

    internal sealed record BillingProviderOverviewRowDto(
        string BillingProviderId,
        object EventCount,
        object SessionCount,
        HarnessTokenBreakdownDto ExactTokens,
        HarnessTokenBreakdownDto PartialTokens,
        HarnessTokenBreakdownDto EstimatedTokens,
        decimal ExactCostUsd,
        decimal EstimatedCostUsd,
        DateTimeOffset? FirstObservedAt,
        DateTimeOffset? LastObservedAt);

    internal sealed record HarnessTodayRowDto(
        string HarnessId,
        string DisplayName,
        int SourceTier,
        int CatalogSourceTier,
        object EventCount,
        HarnessTokenBreakdownDto ExactTokens,
        HarnessTokenBreakdownDto EstimatedTokens);

    internal sealed record HarnessTodaySnapshotDto(
        DateTimeOffset FromUtc,
        DateTimeOffset ToUtc,
        HarnessTokenBreakdownDto GlobalExactTokens,
        HarnessTokenBreakdownDto GlobalEstimatedTokens,
        bool IsExactConserved,
        IReadOnlyList<HarnessTodayRowDto> ByHarness,
        HarnessTokenBreakdownDto? VisibleExactTokens = null);

    internal sealed record HarnessOverviewResponseDto(
        string Range,
        string Tz,
        DateTimeOffset GeneratedAt,
        DateTimeOffset? FromUtc,
        DateTimeOffset ToUtc,
        object ActiveEventCount,
        object ActiveSessionCount,
        HarnessTokenBreakdownDto GlobalExactTokens,
        HarnessTokenBreakdownDto GlobalPartialTokens,
        HarnessTokenBreakdownDto GlobalEstimatedTokens,
        decimal GlobalExactCostUsd,
        decimal GlobalEstimatedCostUsd,
        bool IsExactConserved,
        IReadOnlyList<HarnessOverviewRowDto> ByHarness,
        IReadOnlyList<BillingProviderOverviewRowDto> ByBillingProvider,
        HarnessTodaySnapshotDto Today,
        IReadOnlyDictionary<string, object> Last7dByHarness,
        int ActiveHarnessCount = 0,
        HarnessTokenBreakdownDto? VisibleExactTokens = null);

    internal sealed record HarnessSourceDto(
        string HarnessId,
        string DisplayName,
        string PlatformEnv,
        string? WslDistro,
        int SourceTier,
        string InstallState,
        string DedupRole,
        DateTimeOffset? LastActivityAt,
        string? ErrorCode);

    internal sealed record HarnessSourcesResponseDto(
        DateTimeOffset GeneratedAt,
        IReadOnlyList<HarnessSourceDto> Sources,
        bool Attached = false,
        bool DiscoveryPending = false,
        DateTimeOffset? LastProbeAtUtc = null);

    internal sealed record HarnessRescanResponseDto(
        DateTimeOffset GeneratedAt,
        bool Attached,
        bool Throttled,
        bool InProgress,
        int ProbedCount,
        int CollectedCount,
        int InstalledSlotCount,
        int ActiveSlotCount,
        int EventsRead,
        int EventsInserted,
        int CheckpointsFlushed,
        int RegistryWrites,
        IReadOnlyList<HarnessSourceDto> Sources);

    internal sealed record OtelConfigSnippetItemDto(
        string Id,
        string HarnessId,
        string Title,
        string Format,
        bool Redacted,
        string RedactedPreview);

    internal sealed record OtelConfigSnippetsResponseDto(
        DateTimeOffset GeneratedAt,
        int Port,
        string Endpoint,
        bool OtlpEnabled,
        bool Redacted,
        bool ReadOnly,
        string Notice,
        IReadOnlyList<OtelConfigSnippetItemDto> Snippets);

    internal sealed record HarnessBootstrapSummaryDto(
        int ActiveHarnessCount,
        IReadOnlyDictionary<string, object> TodayByHarness,
        object TodayExactTokens,
        bool IsExactConserved);
}
