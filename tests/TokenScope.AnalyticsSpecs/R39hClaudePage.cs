using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

// The calculation of the Claude page as the daily version r39h (a7e8f89) has it, word for word: the reference for
// ClaudePageReviewSpecs. It reads all rows for every answer. Never changed together with the code it checks, except for
// what the page means: since 12-22 its periods are the days of the overview and name what all accounts and none used.
namespace R39h;

/// <summary>
/// Native usage, recorded notices and user-set local budgets. Plan capacity
/// comes only from the independently resolved quota signals.
/// </summary>
internal sealed partial class ClaudeCodeAnalyticsService
{
    public const string FiveHourBudgetKey = "five_hour_budget_usd";
    public const string WeeklyBudgetKey = "weekly_budget_usd";
    public const string FiveHourCalibrationsKey = "five_hour_calibrations";
    public const string DesktopAccountLabelsKey = "desktop_account_labels";
    private static readonly TimeSpan BlockLength = TimeSpan.FromHours(5);
    // Recorded resets fall on ten-minute marks: 12:36 opens 12:30-17:30.
    private static readonly TimeSpan WindowAlignment = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LoadHorizon = TimeSpan.FromDays(35);
    private static readonly TimeSpan MinimumBurnSpan = TimeSpan.FromMinutes(15);
    // A measured rate for the local ledger only.
    private static readonly TimeSpan RecentRateSpan = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinimumRecentSpan = TimeSpan.FromMinutes(5);
    // A reply is written when it finishes; the prompt that started it can be
    // minutes older and sit in the previous ten-minute slot.
    private static readonly TimeSpan MaximumReplyDelay = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions CalibrationJson = new(JsonSerializerDefaults.Web);
    private const int RecentBlockCount = 8;
    private const int MaximumCalibrations = 40;
    private readonly ClaudeCodeStore _store;
    internal ClaudeCodeStore Store => _store;
    private readonly Func<ClaudeCodeCollectorStatus> _status;
    private readonly string _desktopDataRoot;
    private readonly FixtureSources? _fixture;

    /// <summary>Optional background collector. Reading an overview never starts a pass.</summary>
    public Func<ClaudeQuotaSignalCollector?>? QuotaSource { get; init; }

    public ClaudeCodeAnalyticsService(
        ClaudeCodeStore store,
        Func<ClaudeCodeCollectorStatus> status,
        string? desktopDataRoot = null,
        Func<CancellationToken, Task<IReadOnlyList<ClaudeT3TurnRef>?>>? t3TurnProvider = null,
        FixtureSources? fixture = null)
    {
        _store = store;
        _status = status;
        _desktopDataRoot = desktopDataRoot ?? ClaudeDesktopAccounts.DefaultRoot;
        _t3TurnProvider = t3TurnProvider;
        _fixture = fixture;
    }

    public async Task<ClaudeCodeOverview> GetOverviewAsync(
        DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default,
        string? accountScope = null,
        string? tz = null,
        string? range = null,
        DateTimeOffset? overlapTo = null)
    {
        var now = generatedAt ?? DateTimeOffset.UtcNow;
        var overlapWindow = OverlapWindow.Resolve(now, tz, range, overlapTo);
        var desktop = await ClaudeDesktopAccounts.ReadAsync(_desktopDataRoot, cancellationToken, _fixture);
        var accountKeys = await AccountKeysAsync(desktop, cancellationToken);
        var account = Canonical(ResolveAccount(accountScope, desktop), accountKeys);
        var allMessages = await _store.GetMessagesAsync(
            now - LoadHorizon,
            now.AddMinutes(1),
            cancellationToken);
        var messages = account is null ? allMessages : allMessages.Where(row =>
            ApiAccountKey(row.AccountHash, accountKeys) == account).ToArray();
        var allTime = await _store.GetTotalsAsync(cancellationToken: cancellationToken, accountKey: account);
        var trustedSessions = await TrustedSessionsAsync(account, desktop, cancellationToken);
        var limitEvents = await AccountLimitsAsync(trustedSessions, cancellationToken);
        var useSettings = account is null || IsNamedAccount(account);
        var budgets = new ClaudeBudgets(
            useSettings ? ParseMoney(await _store.GetSettingAsync(AccountSetting(FiveHourBudgetKey, account), cancellationToken)) : null,
            useSettings ? ParseMoney(await _store.GetSettingAsync(AccountSetting(WeeklyBudgetKey, account), cancellationToken)) : null);

        var zone = tz is null ? TimeZoneInfo.Local : AnalyticsCalendar.Resolve(tz);
        var date = TimeZoneInfo.ConvertTime(now, zone).Date;
        var days = new[] { 0, -1, -6, -29 }.Select(day => AnalyticsCalendar.Midnight(date.AddDays(day), zone)).ToArray();
        var everybody = await _store.GetTotalsAsync(cancellationToken: cancellationToken);
        var nobody = await _store.GetTotalsAsync(cancellationToken: cancellationToken, accountKey: ClaudeDesktopAccounts.Unassigned);
        static long All(ClaudeTotalsRow row) => row.InputTokens + row.OutputTokens + row.CacheWriteTokens + row.CacheReadTokens;
        ClaudeUsagePeriod Shared(ClaudeUsagePeriod period)
        {
            var rows = allMessages.Where(row => row.ObservedAt >= period.Start && row.ObservedAt < period.End).ToArray();
            return period with
            {
                AllTokens = rows.Sum(row => row.TotalTokens),
                UnassignedTokens = rows.Where(row => ApiAccountKey(row.AccountHash, accountKeys) == ClaudeDesktopAccounts.Unassigned).Sum(row => row.TotalTokens)
            };
        }
        var periods = new List<ClaudeUsagePeriod>
        {
            Shared(Period("today", "今日", days[0], now, messages)),
            Shared(Period("yesterday", "昨日", days[1], days[0], messages)),
            Shared(Period("7d", "近 7 天", days[2], now, messages)),
            Shared(Period("30d", "近 30 天", days[3], now, messages)),
            new(
                "lifetime",
                "全部历史",
                allTime.FirstAt,
                now,
                new ClaudeUsageTotals(
                    allTime.Messages,
                    allTime.Sessions,
                    allTime.InputTokens,
                    allTime.OutputTokens,
                    allTime.CacheWriteTokens,
                    allTime.CacheReadTokens,
                    allTime.InputTokens + allTime.OutputTokens
                    + allTime.CacheWriteTokens + allTime.CacheReadTokens,
                    allTime.CostUsd)) { AllTokens = All(everybody), UnassignedTokens = All(nobody) }
        };

        var modelRows = messages.Where(row => row.ObservedAt >= days[3] && row.ObservedAt < now).ToArray();
        var models = ModelUsage(modelRows);
        var accountModels = await AccountModelsAsync(
            allMessages.Where(row => row.ObservedAt >= days[3] && row.ObservedAt < now).ToArray(), desktop, accountKeys, cancellationToken);
        var calibrations = useSettings ? ParseCalibrations(
            await _store.GetSettingAsync(AccountSetting(FiveHourCalibrationsKey, account), cancellationToken)) : [];
        var prompts = await _store.GetPromptTimesAsync(
            now - LoadHorizon,
            now.AddMinutes(1),
            cancellationToken, trustedSessions);
        var blocks = WithLimitHits(BuildBlocks(messages, now, OfficialFiveHourEnds(limitEvents), prompts), limitEvents);
        var active = blocks.LastOrDefault(static block => block.IsActive);
        var limits = RecordedLimits(limitEvents, blocks, messages, calibrations, now);
        var reading = active is null ? null : calibrations.LastOrDefault(point =>
            point.At >= active.Start && point.At < active.End && point.At <= now && point.Percent is >= 0 and <= 100);
        var fiveHour = BudgetUsage("five_hour", budgets.FiveHourUsd, active?.CostUsd ?? 0,
            active?.TotalTokens ?? 0, active is null ? null : RecentCostPerHour(active, messages, now), active?.End) with
        {
            Observed = active is not null,
            WindowCostPerHour = active?.CostPerHour,
            RecentMinutes = active is null ? null : RecentRateSpan.TotalMinutes,
            ReadingAt = reading?.At,
            ReadingPercent = reading?.Percent,
            LimitHitAt = active?.LimitHitAt
        };
        var week = periods.Single(p => p.Key == "7d").Totals;
        var lastDayCost = messages.Where(row => row.ObservedAt >= now.AddHours(-24) && row.ObservedAt < now)
            .Sum(static row => row.CostUsd ?? 0);
        var weekly = BudgetUsage("weekly", budgets.WeeklyUsd, week.CostUsd, week.TotalTokens,
            lastDayCost > 0 ? lastDayCost / 24m : null, null) with
        {
            Observed = budgets.WeeklyUsd is not null
                || limitEvents.Any(static limit => limit.Kind.EndsWith("weekly", StringComparison.Ordinal))
        };

        var status = _status();
        var recentFrom = now.AddHours(-48);
        var recent = allMessages.Where(row => row.ObservedAt >= recentFrom && row.ObservedAt < now).ToArray();
        var signals = QuotaSource?.Invoke();
        var (accounts, summary) = ClaudeQuotaSignalStore.AttachNativePools(
            accountModels, now, signals?.Store, signals?.GetStatus());
        if (signals is not null && accounts.Any(row => row.IdentityMap?.Status == "verified"))
            accounts = await signals.Store.AttachRecordedUsageAsync(accounts, now, cancellationToken);
        return new ClaudeCodeOverview(
            now,
            status,
            ClaudeModelPricing.SourceId,
            periods,
            models,
            active,
            blocks.AsEnumerable().Reverse().Take(RecentBlockCount).ToArray(),
            limits,
            budgets,
            fiveHour,
            weekly)
        {
            AccountModels = accounts,
            ObservedRates7d = messages.Where(row => row.ObservedAt >= days[2] && row.ObservedAt < now)
                .GroupBy(row => ClaudeModelPricing.NormalizeModel(row.Model))
                .Select(group =>
                {
                    var slots = group.Select(row => row.ObservedAt.UtcTicks / TimeSpan.FromMinutes(5).Ticks).Distinct().Count();
                    decimal? cost = group.All(row => row.CostUsd.HasValue) ? group.Sum(row => row.CostUsd) : null;
                    return new ClaudeObservedRate(group.Key, ModelLabel(group.Key),
                        group.Sum(row => row.TotalTokens), cost * 12m / slots);
                }).OrderBy(x => x.Model).ToArray(),
            QuotaSummary = summary,
            AccountScope = account ?? "all",
            Rolling48HoursExact = RollingUsage(now, 48, account, accountKeys, recent, status),
            Rolling24HoursExact = RollingUsage(now, 24, account, accountKeys, recent, status),
            Rolling1HoursExact = RollingUsage(now, 1, account, accountKeys, recent, status),
            CanCalibrateAccount = IsNamedAccount(account),
            DesktopQuota = account is not null ? desktop.QuotaByAccount.GetValueOrDefault(account) : null,
            Attribution = await AttributionSummaryAsync(accountKeys, cancellationToken),
            Coverage = Coverage(status),
            Overlap = await ReadOverlapAsync(
                overlapWindow, account, messages, status.TranscriptScanPending, cancellationToken)
        };
    }

    /// <summary>Every followed Claude root as a coverage source, and how many could not be read.</summary>
    internal static ClaudeCoverage Coverage(ClaudeCodeCollectorStatus status)
    {
        var sources = status.Roots.Select(root =>
        {
            var why = string.Join("、", root.Sources.Select(static source => source.Kind switch
            {
                ClaudeRootKinds.Default => "默认目录",
                ClaudeRootKinds.T3Instance => $"T3 实例 {source.InstanceId}"
                                              + (source.InstanceEnabled == false ? "（已停用，读取历史）" : string.Empty),
                ClaudeRootKinds.Setting => "设置中列出",
                ClaudeRootKinds.Environment => "继承的 CLAUDE_CONFIG_DIR（只追加）",
                _ => "指定目录"
            }).Distinct());
            var (state, detail) = root.State switch
            {
                "ok" when root.DeepDirectoriesSkipped > 0 =>
                    ("partial", $"{why}；已读 {root.FilesFound} 个转录，另有 {root.DeepDirectoriesSkipped} 个目录超过 12 层未读"),
                "ok" => ("ok",
                    $"{why}；已读 {root.FilesFound} 个转录，{root.Messages} 条响应（其中 {root.SharedMessages} 条也出现在别的根，只计一次）"),
                "missing" => ("unreadable", $"{why}；目录不存在，已入账的记录保留不变"),
                _ => ("unreadable", $"{why}；无法读取（{root.Issue ?? root.State}）")
            };
            return new ClaudeCoverageSource($"claude_root:{root.Key}", state, detail);
        }).ToArray();
        return new ClaudeCoverage(
            new ClaudeUnreadFiles(status.Roots.Count(static root => root.State != "ok")),
            sources);
    }

    private async Task<IReadOnlyList<ClaudeAccountModelUsage>> AccountModelsAsync(
        IReadOnlyList<ClaudeMessageRow> rows,
        ClaudeDesktopAccounts accounts,
        IReadOnlyDictionary<string, string> accountKeys,
        CancellationToken cancellationToken)
    {
        var groups = rows.ToLookup(row => ApiAccountKey(row.AccountHash, accountKeys), StringComparer.Ordinal);
        var knownAccounts = accounts.Accounts.Concat(groups.Select(group => group.Key))
            .Where(key => key != ClaudeDesktopAccounts.Unassigned)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var unassigned = groups[ClaudeDesktopAccounts.Unassigned].ToArray();
        if (knownAccounts.Length == 0 && unassigned.Length == 0) return [];
        var storedLabels = await _store.GetSettingAsync(DesktopAccountLabelsKey, cancellationToken);
        var labels = storedLabels is null ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(storedLabels);
        var result = new List<ClaudeAccountModelUsage>();
        foreach (var account in knownAccounts)
        {
            var usage = groups[account].ToArray();
            var label = labels?.GetValueOrDefault(account)
                        ?? (accounts.Accounts.Contains(account) ? $"桌面账户 {account[..6]}" : $"Claude 账户 {account[..6]}");
            result.Add(new(account, label, accounts.CurrentAccounts.Contains(account),
                Totals(usage), ModelUsage(usage))
            {
                Evidence = EvidenceTotals(usage)
            });
        }
        if (unassigned.Length > 0)
            result.Add(new(ClaudeDesktopAccounts.Unassigned, "账户未归属", false,
                Totals(unassigned), ModelUsage(unassigned))
            {
                Evidence = EvidenceTotals(unassigned)
            });
        return result;
    }

    /// <summary>What each part of a set of responses was attributed by.</summary>
    private static IReadOnlyList<ClaudeEvidenceTotals> EvidenceTotals(IReadOnlyList<ClaudeMessageRow> rows) =>
        rows.GroupBy(static row => row.AttributionEvidence ?? ClaudeCodeStore.EvidencePending, StringComparer.Ordinal)
            .Select(group => new ClaudeEvidenceTotals(group.Key, EvidenceLabel(group.Key), Totals(group.ToArray())))
            .OrderByDescending(static item => item.Totals.TotalTokens)
            .ToArray();

    internal static string EvidenceLabel(string evidence) => evidence switch
    {
        ClaudeCodeStore.EvidenceSessionOwner => "按 session-owner",
        ClaudeCodeStore.EvidenceSessionOwnerParent => "按 session-owner（子代理随所属会话）",
        ClaudeCodeStore.EvidenceInstanceDirectory => "按实例目录",
        ClaudeCodeStore.EvidenceDesktop => "按 Claude Desktop 运行证据",
        ClaudeCodeStore.EvidenceConflict => "证据冲突（未归属）",
        ClaudeCodeStore.EvidenceNone => "无证据（未归属）",
        ClaudeCodeStore.EvidencePending => "归属计算中",
        _ => evidence
    };

    /// <summary>
    /// Stored attribution keeps a 16-digit account hash. Accounts Claude
    /// Desktop also knows keep their full Desktop key in the API (labels,
    /// budgets and calibrations are saved under it); others use the hash.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> AccountKeysAsync(
        ClaudeDesktopAccounts? desktop,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in (desktop?.Accounts ?? []).Concat(await _store.GetDesktopAccountKeysAsync(cancellationToken)))
        {
            var lower = key.ToLowerInvariant();
            if (lower.Length == 64 && IsNamedAccount(lower))
            {
                var shortKey = lower[..ClaudeCodeTranscriptParser.OwnerHashLength];
                // Never resolve a colliding transcript prefix to the first Desktop identity seen.
                if (!map.TryAdd(shortKey, lower) && map[shortKey] != lower)
                    map[shortKey] = ClaudeDesktopAccounts.Unassigned;
            }
        }

        return map;
    }

    private static string ApiAccountKey(string? accountHash, IReadOnlyDictionary<string, string> accountKeys) =>
        accountHash is null ? ClaudeDesktopAccounts.Unassigned : accountKeys.GetValueOrDefault(accountHash, accountHash);

    private static string? Canonical(string? account, IReadOnlyDictionary<string, string> accountKeys)
    {
        if (!IsNamedAccount(account)
            || !accountKeys.TryGetValue(account![..ClaudeCodeTranscriptParser.OwnerHashLength], out var full))
            return account;
        return full == ClaudeDesktopAccounts.Unassigned || (account.Length == 64 && account != full)
            ? UnavailableAccount : full;
    }

    private async Task<ClaudeAttributionSummary> AttributionSummaryAsync(
        IReadOnlyDictionary<string, string> accountKeys,
        CancellationToken cancellationToken)
    {
        var status = _status();
        var rows = await _store.GetAttributionBreakdownAsync(byRoot: false, cancellationToken);
        return new ClaudeAttributionSummary(
            status.Attribution?.Rules ?? new ClaudeAttributionOptions(true).Signature,
            status.Attribution?.InstanceDirectory ?? true,
            await _store.GetAttributionPendingAsync(cancellationToken),
            rows.Select(row => new ClaudeAttributionTotal(
                    row.Evidence,
                    EvidenceLabel(row.Evidence),
                    row.Account == ClaudeDesktopAccounts.Unassigned
                        ? ClaudeDesktopAccounts.Unassigned
                        : ApiAccountKey(row.Account, accountKeys),
                    row.Messages,
                    row.TotalTokens,
                    row.CostUsd))
                .ToArray());
    }

    /// <summary>
    /// Evidence report for diagnostics and audits: totals by evidence and
    /// account, the same per root (a response seen in two roots counts in
    /// both root rows, once in the totals), each root's T3 instance mapping,
    /// and optionally the latest responses with every place they were seen.
    /// </summary>
    public async Task<ClaudeAttributionReport> GetAttributionReportAsync(
        int records = 0,
        string? evidence = null,
        string? accountScope = null,
        CancellationToken cancellationToken = default)
    {
        var desktop = await ClaudeDesktopAccounts.ReadAsync(_desktopDataRoot, cancellationToken, _fixture);
        var accountKeys = await AccountKeysAsync(desktop, cancellationToken);
        var summary = await AttributionSummaryAsync(accountKeys, cancellationToken);
        var status = _status();
        var byRoot = await _store.GetAttributionBreakdownAsync(byRoot: true, cancellationToken);
        var rootKeys = status.Roots.ToDictionary(static root => root.ProjectsPath, static root => root.Key,
            StringComparer.OrdinalIgnoreCase);
        var roots = byRoot
            .GroupBy(static row => row.RootPath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ClaudeAttributionRootReport(
                group.Key.Length == 0 ? null : group.Key,
                group.Key.Length == 0 ? "stored-before-provenance" : rootKeys.GetValueOrDefault(group.Key),
                group.Select(row => new ClaudeAttributionTotal(
                        row.Evidence,
                        EvidenceLabel(row.Evidence),
                        row.Account == ClaudeDesktopAccounts.Unassigned
                            ? ClaudeDesktopAccounts.Unassigned
                            : ApiAccountKey(row.Account, accountKeys),
                        row.Messages,
                        row.TotalTokens,
                        row.CostUsd))
                    .ToArray()))
            .ToArray();
        var samples = records <= 0
            ? []
            : (await _store.GetAttributionRecordsAsync(
                    evidence,
                    Canonical(accountScope, accountKeys),
                    records,
                    cancellationToken))
                .Select(row => row with
                {
                    Account = row.Account is null ? null : ApiAccountKey(row.Account, accountKeys)
                })
                .ToArray();
        return new ClaudeAttributionReport(
            DateTimeOffset.UtcNow,
            summary,
            status.Roots,
            roots,
            samples);
    }

    internal static bool IsNamedAccount(string? scope) =>
        scope is { Length: 64 or ClaudeCodeTranscriptParser.OwnerHashLength } && scope.All(char.IsAsciiHexDigit);

    private const string UnavailableAccount = "unavailable";

    private static string? ResolveAccount(string? scope, ClaudeDesktopAccounts? desktop) => scope switch
    {
        null or "" or "all" => null,
        "current" => desktop?.CurrentAccounts.Count == 1 ? desktop.CurrentAccounts.Single() : UnavailableAccount,
        ClaudeDesktopAccounts.Unassigned => ClaudeDesktopAccounts.Unassigned,
        _ => IsNamedAccount(scope) ? scope.ToLowerInvariant() : UnavailableAccount
    };

    /// <summary>
    /// Sessions whose limit notices and prompts belong to an account: those
    /// Claude Desktop registered for it, and those whose every
    /// session-owner record names it.
    /// </summary>
    private async Task<IReadOnlySet<string>?> TrustedSessionsAsync(
        string? account,
        ClaudeDesktopAccounts? desktop,
        CancellationToken cancellationToken)
    {
        if (account is null)
        {
            return null;
        }

        var trusted = (desktop?.RegisteredOwners ?? [])
            .Where(owner => owner.Account == account).Select(owner => owner.Session.ToString("D"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hash = ClaudeCodeStore.AccountFilter(account);
        foreach (var (session, owner) in await _store.GetSessionOwnersAsync(cancellationToken))
        {
            if (string.Equals(owner, hash, StringComparison.Ordinal))
            {
                trusted.Add(session);
            }
        }

        return trusted;
    }

    private async Task<IReadOnlyList<ClaudeLimitEventRow>> AccountLimitsAsync(
        IReadOnlySet<string>? trustedSessions, CancellationToken token)
    {
        if (trustedSessions is { Count: 0 }) return [];
        var events = await _store.GetLimitEventsAsync(token);
        return trustedSessions is null ? events
            : events.Where(limit => trustedSessions.Contains(limit.SessionId)).ToArray();
    }

    private static string AccountSetting(string key, string? account) =>
        account is null ? key : $"{key}.{account}";

    /// <summary>
    /// Usage per bucket over the last <paramref name="hours"/>, or over the
    /// current five-hour window (from its start to its reset, so the buckets
    /// line up with the window Claude counts), with the windows the range
    /// overlaps for boundary marks.
    /// </summary>
    public async Task<ClaudeTimeline> GetTimelineAsync(
        int hours,
        int bucketMinutes,
        bool currentWindow = false,
        DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default,
        string? accountScope = null)
    {
        var now = generatedAt ?? DateTimeOffset.UtcNow;
        accountScope = accountScope?.Trim().ToLowerInvariant();
        if (accountScope is not (null or "" or "all" or "current" or ClaudeDesktopAccounts.Unassigned))
        {
            var signals = QuotaSource?.Invoke()?.Store;
            var bindings = signals?.ForecastBindings;
            // The native ledger predates signal collection. Its 16/64 filters
            // remain valid during startup, but a short signal key never is.
            if (bindings is not null || !IsNamedAccount(accountScope))
            {
                if (bindings is null) throw new ClaudeAccountException("missing_account");
                var selected = new ClaudeAccountAliasResolver(bindings, await signals!.GetAccountLabelsAsync(cancellationToken))
                    .Resolve(accountScope);
                accountScope = selected.Account64 ?? throw new ClaudeAccountException(selected.Gap!);
            }
        }
        var desktop = accountScope is null or "all" ? null
            : await ClaudeDesktopAccounts.ReadAsync(_desktopDataRoot, cancellationToken, _fixture);
        var account = Canonical(ResolveAccount(accountScope, desktop), await AccountKeysAsync(desktop, cancellationToken));
        if (account == UnavailableAccount && accountScope != "current")
            throw new ClaudeAccountException("key_collision");
        var trustedSessions = await TrustedSessionsAsync(account, desktop, cancellationToken);
        hours = Math.Clamp(hours, 1, 24 * 90);
        bucketMinutes = Math.Clamp(bucketMinutes, 1, 24 * 60);
        var history = await _store.GetMessagesAsync(now - LoadHorizon, now.AddMinutes(1), cancellationToken, account);
        var limitEvents = await AccountLimitsAsync(trustedSessions, cancellationToken);
        var prompts = await _store.GetPromptTimesAsync(now - LoadHorizon, now.AddMinutes(1), cancellationToken, trustedSessions);
        var windows = WithLimitHits(
            BuildBlocks(history, now, OfficialFiveHourEnds(limitEvents), prompts),
            limitEvents);

        // The newest window, even when it has already ended: its reset is
        // still the most useful frame until the next request opens another.
        var frame = currentWindow ? windows.LastOrDefault() : null;
        DateTimeOffset alignedStart;
        DateTimeOffset rangeEnd;
        if (frame is not null)
        {
            // Window starts fall on ten-minute marks; five-minute buckets
            // keep their edges on the window's own edges.
            bucketMinutes = 5;
            alignedStart = frame.Start;
            rangeEnd = frame.End;
        }
        else
        {
            var rollingTicks = TimeSpan.FromMinutes(bucketMinutes).Ticks;
            alignedStart = new DateTimeOffset(
                now.AddHours(-hours).UtcTicks / rollingTicks * rollingTicks,
                TimeSpan.Zero);
            rangeEnd = now;
        }

        var bucketTicks = TimeSpan.FromMinutes(bucketMinutes).Ticks;
        var until = rangeEnd < now ? rangeEnd : now.AddMinutes(1);
        var messages = alignedStart >= now - LoadHorizon
            ? history.Where(row => row.ObservedAt >= alignedStart && row.ObservedAt < until).ToList()
            : await _store.GetMessagesAsync(alignedStart, until, cancellationToken, account);
        var series = messages
            .GroupBy(static row => ClaudeModelPricing.NormalizeModel(row.Model))
            .Select(group => new
            {
                Model = group.Key,
                Cost = group.Sum(static row => row.CostUsd ?? 0),
                Tokens = group.Sum(static row => row.TotalTokens),
                Points = group
                    .GroupBy(row => row.ObservedAt.UtcTicks / bucketTicks)
                    .OrderBy(static bucket => bucket.Key)
                    .Select(bucket => new ClaudeTimelinePoint(
                        new DateTimeOffset(bucket.Key * bucketTicks, TimeSpan.Zero),
                        bucket.Sum(static row => row.TotalTokens),
                        bucket.Sum(static row => row.CostUsd ?? 0),
                        bucket.LongCount()))
                    .ToArray()
            })
            .OrderByDescending(static item => item.Cost)
            .ThenByDescending(static item => item.Tokens)
            .Select(item => new ClaudeTimelineSeries(
                item.Model,
                ModelLabel(item.Model),
                item.Tokens,
                item.Cost,
                item.Points))
            .ToArray();
        return new ClaudeTimeline(alignedStart, rangeEnd, bucketMinutes, series)
        {
            Windows = windows
                .Where(window => window.End > alignedStart && window.Start < rangeEnd)
                .Select(static window => new ClaudeTimelineWindow(
                    window.Start,
                    window.End,
                    window.IsActive,
                    window.OfficialBounds,
                    window.LimitHitAt))
                .ToArray(),
            Mode = frame is null ? "rolling" : "window",
            GeneratedAt = now
        };
    }

    /// <summary>Marks each window with the first limit notice inside it.</summary>
    private static IReadOnlyList<ClaudeBlock> WithLimitHits(
        IReadOnlyList<ClaudeBlock> blocks,
        IReadOnlyList<ClaudeLimitEventRow> events) =>
        blocks
            .Select(block => block with
            {
                LimitHitAt = events
                    .Where(limit => limit.Kind == "five_hour"
                                    && limit.ObservedAt >= block.Start
                                    && limit.ObservedAt < block.End)
                    .Select(static limit => (DateTimeOffset?)limit.ObservedAt)
                    .FirstOrDefault()
            })
            .ToArray();

    public async Task<ClaudeSessionList> GetSessionsAsync(
        int limit,
        DateTimeOffset? generatedAt = null,
        CancellationToken cancellationToken = default,
        string? accountScope = null)
    {
        var now = generatedAt ?? DateTimeOffset.UtcNow;
        limit = Math.Clamp(limit, 1, 500);
        var desktop = accountScope is null or "all" ? null
            : await ClaudeDesktopAccounts.ReadAsync(_desktopDataRoot, cancellationToken, _fixture);
        var accountKeys = await AccountKeysAsync(desktop, cancellationToken);
        var account = Canonical(ResolveAccount(accountScope, desktop), accountKeys);
        var trustedSessions = await TrustedSessionsAsync(account, desktop, cancellationToken);
        var aggregates = await _store.GetSessionAggregatesAsync(cancellationToken, account);
        var sessions = await _store.GetSessionsAsync(cancellationToken);
        var prompts = await _store.GetPromptCountsAsync(cancellationToken);
        var rows = aggregates
            .OrderByDescending(static item => item.LastAt)
            .Take(limit)
            .Select(item =>
            {
                sessions.TryGetValue(item.SessionId, out var session);
                var cwd = session?.Cwd ?? item.Cwd;
                var project = ProjectLabel(cwd, session?.ProjectDir ?? item.ProjectDir);
                var title = session?.Title
                            ?? session?.AgentName
                            ?? $"未命名会话 · {project} · {TimeZoneInfo.ConvertTime(item.FirstAt, TimeZoneInfo.Local):MM-dd HH:mm}";
                return new ClaudeSessionSummary(
                    item.SessionId,
                    title,
                    project,
                    cwd,
                    session?.GitBranch,
                    session?.Entrypoint,
                    item.Models
                        .Select(ClaudeModelPricing.NormalizeModel)
                        .Distinct(StringComparer.Ordinal)
                        .Select(ModelLabel)
                        .ToArray(),
                    account is null ? session?.FirstAt ?? item.FirstAt : item.FirstAt,
                    account is null && session?.LastAt is { } last && last > item.LastAt ? last : item.LastAt,
                    trustedSessions is null || trustedSessions.Contains(item.SessionId)
                        ? prompts.GetValueOrDefault(item.SessionId) : null,
                    item.Messages,
                    item.SubagentMessages,
                    new ClaudeUsageTotals(
                        item.Messages,
                        1,
                        item.InputTokens,
                        item.OutputTokens,
                        item.CacheWriteTokens,
                        item.CacheReadTokens,
                        item.InputTokens + item.OutputTokens
                        + item.CacheWriteTokens + item.CacheReadTokens,
                        item.CostUsd),
                    account is null && !item.HasOtherProvider ? session?.ReportedCostUsd : null)
                {
                    AccountKeys = item.AccountHashes
                        .Select(hash => hash == ClaudeDesktopAccounts.Unassigned
                            ? ClaudeDesktopAccounts.Unassigned
                            : ApiAccountKey(hash, accountKeys))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray(),
                    AttributionEvidence = item.AttributionEvidence
                };
            })
            .ToArray();
        return new ClaudeSessionList(now, aggregates.Count, rows);
    }

    public async Task SetBudgetsAsync(
        decimal? fiveHourUsd,
        decimal? weeklyUsd,
        CancellationToken cancellationToken = default,
        string? accountKey = null)
    {
        await _store.SetSettingAsync(
            AccountSetting(FiveHourBudgetKey, accountKey),
            fiveHourUsd is > 0 ? fiveHourUsd.Value.ToString(CultureInfo.InvariantCulture) : null,
            cancellationToken);
        await _store.SetSettingAsync(
            AccountSetting(WeeklyBudgetKey, accountKey),
            weeklyUsd is > 0 ? weeklyUsd.Value.ToString(CultureInfo.InvariantCulture) : null,
            cancellationToken);
    }

    /// <summary>
    /// Keep what was entered and when, without turning earlier local usage into a plan allowance.
    /// A null percentage explicitly clears this account's manual readings.
    /// </summary>
    public async Task RecordFiveHourCalibrationAsync(
        double? percent,
        DateTimeOffset? observedAt = null,
        CancellationToken cancellationToken = default,
        string? accountKey = null)
    {
        var storageKey = AccountSetting(FiveHourCalibrationsKey, accountKey);
        if (percent is null)
        {
            await _store.SetSettingAsync(storageKey, null, cancellationToken);
            return;
        }

        var points = ParseCalibrations(
                await _store.GetSettingAsync(storageKey, cancellationToken))
            .Append(new ClaudeCalibrationPoint(
                observedAt ?? DateTimeOffset.UtcNow,
                Math.Round(percent.Value, 1)))
            .OrderBy(static point => point.At)
            .TakeLast(MaximumCalibrations)
            .ToArray();
        await _store.SetSettingAsync(
            storageKey,
            JsonSerializer.Serialize(points, CalibrationJson),
            cancellationToken);
    }

    /// <summary>
    /// Splits usage into five-hour windows. A window opens at the first
    /// request after the previous one closed, rounded down to ten minutes;
    /// a reset time Claude Code recorded with a limit notice is the official
    /// end of its window and replaces the inferred bounds. A reply is written
    /// when it finishes, so the prompt that started it (when one is known)
    /// dates the request.
    /// </summary>
    internal static IReadOnlyList<ClaudeBlock> BuildBlocks(
        IReadOnlyList<ClaudeMessageRow> messages,
        DateTimeOffset now,
        IReadOnlyList<DateTimeOffset>? officialEnds = null,
        IReadOnlyList<DateTimeOffset>? prompts = null)
    {
        officialEnds ??= [];
        prompts ??= [];
        var blocks = new List<ClaudeBlock>();
        var current = new List<ClaudeMessageRow>();
        DateTimeOffset start = default;
        DateTimeOffset end = default;
        var official = false;
        var open = false;
        foreach (var row in messages.OrderBy(static item => item.ObservedAt))
        {
            var at = row.ObservedAt;
            DateTimeOffset? anchor = null;
            foreach (var reset in officialEnds)
            {
                if (reset - BlockLength <= at && at < reset)
                {
                    anchor = reset;
                    break;
                }
            }

            // An official window that begins inside an inferred one means the
            // inferred window was wrong from that point on.
            var anchorStartsInside = open
                                     && anchor is { } known
                                     && known != end
                                     && known - BlockLength > start;
            if (!open || at >= end || anchorStartsInside)
            {
                DateTimeOffset nextStart;
                DateTimeOffset nextEnd;
                if (anchor is { } reset)
                {
                    nextStart = reset - BlockLength;
                    nextEnd = reset;
                }
                else
                {
                    var sent = RequestSentAt(at, open ? end : null, prompts);
                    nextStart = new DateTimeOffset(
                        sent.UtcTicks - (sent.UtcTicks % WindowAlignment.Ticks),
                        TimeSpan.Zero);
                    if (open && nextStart < end)
                    {
                        nextStart = end;
                    }

                    nextEnd = nextStart + BlockLength;
                }

                if (open)
                {
                    blocks.Add(
                        BuildBlock(start, nextStart < end ? nextStart : end, current, now)
                            with { OfficialBounds = official });
                }

                start = nextStart;
                end = nextEnd;
                official = anchor is not null;
                current = [];
                open = true;
            }

            current.Add(row);
        }

        if (open)
        {
            blocks.Add(BuildBlock(start, end, current, now) with { OfficialBounds = official });
        }

        return blocks;
    }

    /// <summary>
    /// The latest prompt typed shortly before a reply and after the previous
    /// window closed; the reply's own time when there is none.
    /// </summary>
    private static DateTimeOffset RequestSentAt(
        DateTimeOffset replyAt,
        DateTimeOffset? previousEnd,
        IReadOnlyList<DateTimeOffset> prompts)
    {
        var earliest = replyAt - MaximumReplyDelay;
        if (previousEnd is { } closed && closed > earliest)
        {
            earliest = closed;
        }

        // Index of the last prompt at or before the reply.
        int low = 0, high = prompts.Count - 1, found = -1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            if (prompts[middle] <= replyAt)
            {
                found = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found >= 0 && prompts[found] >= earliest ? prompts[found] : replyAt;
    }

    private static IReadOnlyList<DateTimeOffset> OfficialFiveHourEnds(
        IReadOnlyList<ClaudeLimitEventRow> events) =>
        events
            .Where(static limit => limit.Kind == "five_hour"
                                   && limit.ResetsAt is { } reset
                                   && limit.ObservedAt < reset
                                   && reset - BlockLength <= limit.ObservedAt)
            .Select(static limit => limit.ResetsAt!.Value)
            .Distinct()
            .OrderBy(static reset => reset)
            .ToArray();

    private static ClaudeBlock BuildBlock(
        DateTimeOffset start,
        DateTimeOffset end,
        IReadOnlyList<ClaudeMessageRow> rows,
        DateTimeOffset now)
    {
        var first = rows[0].ObservedAt;
        var last = rows[^1].ObservedAt;
        var active = now < end && now >= start;
        var cost = rows.Sum(static row => row.CostUsd ?? 0);
        var tokens = rows.Sum(static row => row.TotalTokens);
        var span = last - first < MinimumBurnSpan ? MinimumBurnSpan : last - first;
        var hours = (decimal)span.TotalHours;
        decimal? costPerHour = hours > 0 ? cost / hours : null;
        long? tokensPerHour = hours > 0 ? (long)(tokens / (double)hours) : null;
        var models = rows
            .GroupBy(static row => ClaudeModelPricing.NormalizeModel(row.Model))
            .Select(group =>
            {
                var modelCost = group.Sum(static row => row.CostUsd ?? 0);
                return new ClaudeBlockModel(
                    group.Key,
                    ModelLabel(group.Key),
                    group.Sum(static row => row.TotalTokens),
                    modelCost,
                    hours > 0 ? modelCost / hours : null);
            })
            .OrderByDescending(static item => item.CostUsd)
            .ToArray();
        return new ClaudeBlock(
            start,
            end,
            active,
            first,
            last,
            rows.Count,
            tokens,
            cost,
            costPerHour,
            tokensPerHour,
            null, null,
            models);
    }

    /// <summary>
    /// Keep one limit hit and the last manual reading per observed window alongside
    /// the actual spend at that instant. Neither is a unit price for a later request.
    /// </summary>
    private static ClaudeLimitCalibration RecordedLimits(
        IReadOnlyList<ClaudeLimitEventRow> events,
        IReadOnlyList<ClaudeBlock> blocks,
        IReadOnlyList<ClaudeMessageRow> messages,
        IReadOnlyList<ClaudeCalibrationPoint> calibrations,
        DateTimeOffset now)
    {
        var samples = new List<ClaudeCapacitySample>();
        foreach (var block in blocks)
        {
            if (block.LimitHitAt is { } hit && hit <= now) Record(hit, 100, "limit_hit");
            var reading = calibrations.LastOrDefault(point => point.At >= block.Start
                && point.At < block.End && point.At <= now && point.Percent is >= 0 and <= 100);
            if (reading is not null) Record(reading.At, reading.Percent, "official_percent");

            void Record(DateTimeOffset at, double percent, string source)
            {
                var rows = messages.Where(row => row.ObservedAt >= block.Start && row.ObservedAt <= at).ToArray();
                samples.Add(new(block.Start, at, source, percent, rows.Sum(row => row.CostUsd ?? 0),
                    rows.Sum(row => row.TotalTokens), null));
            }
        }
        var hits = samples.Count(sample => sample.Source == "limit_hit");
        var last = events.LastOrDefault(e => e.ObservedAt <= now);
        var weekly = events.Where(e => e.Kind == "weekly" && e.ObservedAt <= now)
            .DistinctBy(e => e.ResetsAt ?? e.ObservedAt).Count();
        return new ClaudeLimitCalibration(hits, weekly, last?.ObservedAt, last?.Kind, last?.ResetsAt,
            null, null, "recorded_only")
        {
            OfficialPercentSamples = samples.Count - hits,
            FiveHourSamples = samples.OrderByDescending(sample => sample.ObservedAt).ToArray(),
            ManualReadings = calibrations.Where(reading => reading.At <= now).OrderByDescending(reading => reading.At).ToArray()
        };
    }

    private static IReadOnlyList<ClaudeCalibrationPoint> ParseCalibrations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<ClaudeCalibrationPoint[]>(json, CalibrationJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static ClaudeWindowForecast BudgetUsage(string window, decimal? budget, decimal used, long usedTokens,
        decimal? rate, DateTimeOffset? end) =>
        new(window, budget, budget is null ? null : "budget", used,
            budget is { } limit && (window != "five_hour" || end is not null) ? Math.Max(0, limit - used) : null,
            budget is > 0 && (window != "five_hour" || end is not null) ? (double)(used / budget.Value) * 100 : null,
            rate, null, null, end, null, []) { UsedTokens = usedTokens };

    /// <summary>
    /// Spend per hour over the last <see cref="RecentRateSpan"/> of the window
    /// (or since it opened); zero when nothing was used in that time.
    /// </summary>
    private static decimal RecentCostPerHour(
        ClaudeBlock window,
        IReadOnlyList<ClaudeMessageRow> messages,
        DateTimeOffset now)
    {
        var from = now - RecentRateSpan > window.Start ? now - RecentRateSpan : window.Start;
        var span = now - from < MinimumRecentSpan ? MinimumRecentSpan : now - from;
        var cost = messages
            .Where(row => row.ObservedAt >= from && row.ObservedAt <= now)
            .Sum(static row => row.CostUsd ?? 0);
        return cost / (decimal)span.TotalHours;
    }

    private static ClaudeUsagePeriod Period(
        string key,
        string label,
        DateTimeOffset start,
        DateTimeOffset end,
        IReadOnlyList<ClaudeMessageRow> messages)
    {
        var rows = messages
            .Where(row => row.ObservedAt >= start && row.ObservedAt < end)
            .ToList();
        return new ClaudeUsagePeriod(key, label, start, end, Totals(rows));
    }

    private static IReadOnlyList<ClaudeModelUsage> ModelUsage(IEnumerable<ClaudeMessageRow> messages)
    {
        var groups = messages
            .GroupBy(static row => ClaudeModelPricing.NormalizeModel(row.Model))
            .Select(group => (Model: group.Key, Totals: Totals(group.ToList())))
            .ToList();
        var totalCost = groups.Sum(static item => item.Totals.CostUsd);
        var totalTokens = groups.Sum(static item => item.Totals.TotalTokens);
        return groups
            .OrderByDescending(static item => item.Totals.CostUsd)
            .ThenByDescending(static item => item.Totals.TotalTokens)
            .Select(item => new ClaudeModelUsage(
                item.Model,
                ModelLabel(item.Model),
                ClaudeModelPricing.FamilyOf(item.Model),
                ClaudeModelPricing.TryGetPrice(item.Model, out _),
                item.Totals,
                totalCost > 0 ? (double)(item.Totals.CostUsd / totalCost) : 0,
                totalTokens > 0 ? item.Totals.TotalTokens / (double)totalTokens : 0,
                item.Totals.TotalTokens > 0
                    ? item.Totals.CostUsd / item.Totals.TotalTokens * 1_000_000m
                    : null))
            .ToArray();
    }

    private static ClaudeUsageTotals Totals(IReadOnlyList<ClaudeMessageRow> rows)
    {
        long input = 0, output = 0, write = 0, read = 0;
        decimal cost = 0;
        foreach (var row in rows)
        {
            input += row.InputTokens;
            output += row.OutputTokens;
            write += row.CacheWriteTokens;
            read += row.CacheReadTokens;
            cost += row.CostUsd ?? 0;
        }

        return new ClaudeUsageTotals(
            rows.Count,
            rows.Select(static row => row.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).LongCount(),
            input,
            output,
            write,
            read,
            input + output + write + read,
            cost);
    }

    public static string ModelLabel(string model)
    {
        var normalized = ClaudeModelPricing.NormalizeModel(model);
        if (normalized.Length == 0)
        {
            return "未知模型";
        }

        var parts = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts[0] == "claude")
        {
            var family = parts.FirstOrDefault(static part =>
                part is "opus" or "sonnet" or "haiku" or "fable" or "mythos");
            var version = parts
                .Where(static part => part.All(char.IsDigit))
                .ToArray();
            if (family is not null)
            {
                var name = char.ToUpperInvariant(family[0]) + family[1..];
                return version.Length == 0 ? name : $"{name} {string.Join('.', version)}";
            }
        }

        return normalized;
    }

    public static string ProjectLabel(string? cwd, string? projectDir)
    {
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            var trimmed = cwd.TrimEnd('\\', '/');
            if (trimmed.Contains("scratch-workspaces", StringComparison.OrdinalIgnoreCase))
            {
                return "临时工作区 · " + Path.GetFileName(trimmed);
            }

            var name = Path.GetFileName(trimmed);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return string.IsNullOrWhiteSpace(projectDir) ? "未知项目" : projectDir;
    }


    private static decimal? ParseMoney(string? value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
        && parsed > 0
            ? parsed
            : null;
}

internal sealed partial class ClaudeCodeAnalyticsService
{
    // GetMessagesAsync joins one effective decision to each unique message_key.
    // Keep the stored model ID (including a pinned version), not its price-card alias.
    private static ClaudeRollingUsage RollingUsage(
        DateTimeOffset generatedAt,
        int hours,
        string? account,
        IReadOnlyDictionary<string, string> accountKeys,
        IEnumerable<ClaudeMessageRow> recentMessages,
        ClaudeCodeCollectorStatus status)
    {
        var to = generatedAt.ToUniversalTime();
        var from = to.AddHours(-hours);
        var window = recentMessages.Where(row => row.ObservedAt >= from && row.ObservedAt < to)
            .ToLookup(row => ApiAccountKey(row.AccountHash, accountKeys), StringComparer.Ordinal);
        var unassigned = ExactTotals(window[ClaudeDesktopAccounts.Unassigned]);
        var groups = window.Where(group => account is null || group.Key == account)
            .Select(group => new ClaudeExactAccount(group.Key, ExactTotals(group)!, ExactModels(group)))
            .OrderByDescending(group => group.Totals.TotalTokens)
            .ThenBy(group => group.AccountKey, StringComparer.Ordinal)
            .ToArray();
        var totals = groups.Length == 1 ? groups[0].Totals
            : account is null ? ExactTotals(window.SelectMany(group => group)) : null;
        var models = groups.Length == 1 ? groups[0].Models
            : account is null ? ExactModels(window.SelectMany(group => group)) : [];

        var (state, detail) = account == UnavailableAccount
            ? ("unavailable", "无法唯一确定所选账户，请选择一个已识别的账户。")
            : status.TranscriptScanPending || status.LastScanAt is null
                ? ("partial", "原生转录还在扫描，只统计已入账的响应。")
            : status.LastError is not null || status.DiscoveryIssues.Count > 0
              || status.Roots.Any(root => root.State != "ok" || root.DeepDirectoriesSkipped > 0)
                ? ("partial", "部分原生来源未读完，只统计已入账的响应。")
            : IsNamedAccount(account) && unassigned is not null
                ? ("partial", $"另有 {unassigned.Messages} 条响应未归属，不计入本账户。")
            : totals is null
                ? ("empty", "此范围内没有记录到原生响应。")
                : ("observed", "按原生响应计数，含子代理。");

        return new ClaudeRollingUsage(generatedAt, from, to, account ?? "all", state, detail,
            totals, models, groups, unassigned);
    }

    private static ClaudeExactModel[] ExactModels(IEnumerable<ClaudeMessageRow> rows) =>
        rows.GroupBy(row => row.Model, StringComparer.Ordinal)
            .Select(group => new ClaudeExactModel(group.Key, ModelLabel(group.Key), ExactTotals(group)!))
            .OrderByDescending(model => model.Totals.TotalTokens)
            .ThenBy(model => model.Model, StringComparer.Ordinal)
            .ToArray();

    private static ClaudeExactTotals? ExactTotals(IEnumerable<ClaudeMessageRow> rows)
    {
        long count = 0, input = 0, output = 0, write5m = 0, write1h = 0, read = 0;
        long subagentCount = 0, subagentTokens = 0;
        foreach (var row in rows)
        {
            count++;
            input += row.InputTokens;
            output += row.OutputTokens;
            write5m += row.CacheWrite5mTokens;
            write1h += row.CacheWrite1hTokens;
            read += row.CacheReadTokens;
            if (row.IsSidechain)
            {
                subagentCount++;
                subagentTokens += row.TotalTokens;
            }
        }

        return count == 0 ? null : new ClaudeExactTotals(
            count, input, output, write5m, write1h, read, subagentCount, subagentTokens);
    }
}

internal sealed partial class ClaudeCodeAnalyticsService
{
    private static readonly TimeSpan T3TurnCacheLifetime = TimeSpan.FromSeconds(60);
    private readonly Func<CancellationToken, Task<IReadOnlyList<ClaudeT3TurnRef>?>>? _t3TurnProvider;
    private readonly SemaphoreSlim _t3TurnsGate = new(1, 1);
    private long? _t3TurnsReadAt;
    private IReadOnlyList<ClaudeT3TurnRef>? _cachedT3Turns;

    private sealed record OverlapWindow(
        DateTimeOffset From, DateTimeOffset To, string TimeZone, string Kind, bool UseCache)
    {
        public static OverlapWindow Resolve(DateTimeOffset now, string? tz, string? range, DateTimeOffset? overlapTo)
        {
            var to = (overlapTo ?? now).ToUniversalTime();
            var zone = tz is null ? TimeZoneInfo.Local
                : string.IsNullOrWhiteSpace(tz) ? TimeZoneInfo.Utc : AnalyticsCalendar.Resolve(tz.Trim());
            var localDays = tz is not null && range is (null or "7d" or "30d");
            if (to > now || to < now - LoadHorizon)
                throw new ArgumentException("核对截止时间须在本次原生读取范围内。", nameof(overlapTo));
            var from = (range ?? "7d") switch
            {
                "24h" => to.AddHours(-24),
                "48h" => to.AddHours(-48),
                "7d" or "30d" when localDays => AnalyticsCalendar.Midnight(
                    TimeZoneInfo.ConvertTime(to, zone).Date.AddDays(range == "30d" ? -29 : -6), zone),
                "7d" => to.AddDays(-7),
                "30d" => to.AddDays(-30),
                _ => throw new ArgumentException("请选择 24h、48h、7d 或 30d 核对范围。", nameof(range))
            };
            if (from < now - LoadHorizon)
                throw new ArgumentException("核对区间早于本次原生读取范围，请刷新来源快照。", nameof(overlapTo));
            var id = tz is null && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var ianaId)
                ? ianaId : zone.Id;
            return new OverlapWindow(from, to, id, localDays ? "local_days" : "rolling",
                tz is null && range is null && overlapTo is null);
        }
    }

    private async Task<ClaudeOverlap> ReadOverlapAsync(
        OverlapWindow window, string? account, IReadOnlyList<ClaudeMessageRow> messages,
        bool replayPending, CancellationToken cancellationToken)
    {
        // T3 identifies the turn and provider instance, not the billing account at
        // the time of the turn. A native decision cannot prove both sides.
        var selected = account is null ? null : new ClaudeAccountOverlap(
            account, ExactTotals(messages.Where(row => row.ObservedAt >= window.From && row.ObservedAt < window.To)),
            new ClaudeUnavailable("observations_missing", account switch
            {
                UnavailableAccount => "无法唯一确定所选账户。",
                ClaudeDesktopAccounts.Unassigned => "原生响应未归属，不能按账户核对。",
                _ => "T3 未提供回合发生时的计费账户关联，只能核对全机交集。"
            }));
        var tokens = replayPending ? ClaudeT3Overlap.ReplayPending
            : _t3TurnProvider is null
                ? new ClaudeUnavailable("observations_missing", "未接入 T3 Claude 回合数据。")
                : await ClaudeT3Overlap.ReadAsync(
                    _store, window.UseCache ? await ReadCachedT3TurnsAsync(cancellationToken)
                        : await _t3TurnProvider(cancellationToken), window.From, window.To, cancellationToken);
        return new ClaudeOverlap(window.From, window.To, window.TimeZone, "main_and_subagents", tokens)
        {
            WindowKind = window.Kind,
            SelectedAccount = selected
        };
    }

    // Cache the observed turns, not the totals: the requested window and the
    // native ledger (e.g. a replay in progress) can change between requests.
    private async Task<IReadOnlyList<ClaudeT3TurnRef>?> ReadCachedT3TurnsAsync(
        CancellationToken cancellationToken)
    {
        await _t3TurnsGate.WaitAsync(cancellationToken);
        try
        {
            if (_t3TurnsReadAt is not { } readAt || Stopwatch.GetElapsedTime(readAt) >= T3TurnCacheLifetime)
            {
                _cachedT3Turns = await _t3TurnProvider!(cancellationToken);
                _t3TurnsReadAt = _cachedT3Turns is null ? null : Stopwatch.GetTimestamp();
            }
            return _cachedT3Turns;
        }
        finally
        {
            _t3TurnsGate.Release();
        }
    }
}

internal static class OldStoreOverlap
{
    /// <summary>
    /// Overlap of the T3 turns with the stored responses over [from, to), on
    /// message ids (see <see cref="ClaudeOverlapTokens"/>). Read-only.
    /// </summary>
    internal static async Task<ClaudeOverlapTokens?> ComputeT3OverlapAsync(
        ClaudeCodeStore store,
        IReadOnlyList<ClaudeT3TurnRef> turns,
        DateTimeOffset? from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        bool InWindow(DateTimeOffset at) => (from is null || at >= from) && at < to;

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
        await connection.OpenAsync(cancellationToken);
        // Use one read snapshot for the ids, spans and ledger total while
        // the collector is appending. The only writes target temp tables.
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using (var observed = connection.CreateCommand())
        {
            observed.Transaction = transaction;
            observed.CommandText = "SELECT 1 FROM cc_record_uuids LIMIT 1;";
            if (await observed.ExecuteScalarAsync(cancellationToken) is null)
            {
                return null;
            }
        }

        // 1. The lines T3 names, resolved to stored responses.
        var named = turns
            .Where(static turn => turn.RecordUuid is not null)
            .Select(static turn => turn.RecordUuid!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var excluded = new Dictionary<(string Session, string Uuid), DateTimeOffset>();
        var responseOf = new Dictionary<string, (string Session, DateTimeOffset At)>(StringComparer.Ordinal);
        await using (var table = connection.CreateCommand())
        {
            table.Transaction = transaction;
            table.CommandText =
                """
                CREATE TEMP TABLE IF NOT EXISTS overlap_uuids (uuid TEXT PRIMARY KEY);
                DELETE FROM temp.overlap_uuids;
                CREATE TEMP TABLE IF NOT EXISTS overlap_sessions (session_id TEXT PRIMARY KEY);
                DELETE FROM temp.overlap_sessions;
                """;
            await table.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO temp.overlap_uuids (uuid) VALUES ($uuid);";
            var parameter = insert.Parameters.Add(new SqliteParameter("$uuid", DBNull.Value));
            foreach (var uuid in named)
            {
                parameter.Value = uuid;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var resolve = connection.CreateCommand())
        {
            resolve.Transaction = transaction;
            resolve.CommandText =
                """
                SELECT links.uuid, messages.session_id, messages.observed_at, messages.model
                FROM temp.overlap_uuids AS wanted
                JOIN cc_record_uuids AS links ON links.uuid = wanted.uuid
                JOIN cc_messages AS messages ON messages.message_key = links.message_key
                WHERE messages.is_sidechain = 0;
                """;
            await using var reader = await resolve.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (DeepSeekUsage.IsModel(reader.GetString(3)))
                {
                    excluded[(reader.GetString(1), reader.GetString(0))] = ClaudeCodeStore.ParseTime(reader.GetString(2));
                    continue;
                }
                responseOf[reader.GetString(0)] = (reader.GetString(1), ClaudeCodeStore.ParseTime(reader.GetString(2)));
            }
        }

        // 2. Main-agent responses of every session a matched turn belongs to.
        var sessions = responseOf.Values.Select(static value => value.Session).Distinct(StringComparer.Ordinal).ToArray();
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO temp.overlap_sessions (session_id) VALUES ($session);";
            var parameter = insert.Parameters.Add(new SqliteParameter("$session", DBNull.Value));
            foreach (var session in sessions)
            {
                parameter.Value = session;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        var mainBySession = new Dictionary<string, List<(DateTimeOffset At, long Tokens)>>(StringComparer.Ordinal);
        await using (var load = connection.CreateCommand())
        {
            load.Transaction = transaction;
            load.CommandText =
                $"""
                SELECT messages.session_id, messages.observed_at,
                       messages.input_tokens + messages.output_tokens + messages.cache_write_5m_tokens
                           + messages.cache_write_1h_tokens + messages.cache_read_tokens
                FROM cc_messages AS messages
                JOIN temp.overlap_sessions USING(session_id)
                WHERE messages.is_sidechain = 0
                  AND {DeepSeekUsage.ClaudeOnly("messages.model")};
                """;
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var session = reader.GetString(0);
                if (!mainBySession.TryGetValue(session, out var list))
                {
                    list = [];
                    mainBySession[session] = list;
                }

                list.Add((ClaudeCodeStore.ParseTime(reader.GetString(1)), reader.GetInt64(2)));
            }
        }

        // 3. Walk each session's turns in order and give each matched turn
        //    the responses since the previous matched turn's response.
        long confirmed = 0;
        long confirmedMessages = 0, missingT3Messages = 0, mismatchMessages = 0;
        long missingT3NativeTokens = 0, mismatchNativeTokens = 0, mismatchT3Tokens = 0;
        long missingT3KnownTokens = 0;
        var missingT3Spans = 0;
        var missingT3WithoutUsage = 0;
        var mismatchedSpans = 0;
        var aboveThresholdSpans = 0;
        var matched = 0;
        var unmatched = 0;
        var unmatchedWithoutUsage = 0;
        var unmatchedWithPartialUsage = 0;
        long t3Only = 0;
        long t3Matched = 0;
        foreach (var group in turns.GroupBy(static turn => turn.NativeSessionId ?? string.Empty, StringComparer.Ordinal))
        {
            DateTimeOffset? previous = null;
            foreach (var turn in group.OrderBy(static turn => turn.At ?? DateTimeOffset.MinValue))
            {
                if (turn.RecordUuid is { } id && excluded.TryGetValue((group.Key, id), out var boundary))
                {
                    if (previous is null || boundary > previous) previous = boundary;
                    continue;
                }
                var inWindow = turn.At is { } at && InWindow(at);
                if (turn.RecordUuid is not null
                    && responseOf.TryGetValue(turn.RecordUuid, out var response)
                    && string.Equals(response.Session, turn.NativeSessionId, StringComparison.Ordinal)
                    && mainBySession.TryGetValue(response.Session, out var main))
                {
                    if (inWindow)
                    {
                        matched++;
                        t3Matched += turn.T3Tokens ?? 0;
                        long nativeTokens = 0;
                        long nativeMessages = 0;
                        foreach (var item in main)
                        {
                            if ((previous is null || item.At > previous) && item.At <= response.At && InWindow(item.At))
                            {
                                nativeTokens += item.Tokens;
                                nativeMessages++;
                            }
                        }

                        if (turn.T3Tokens is not { } observed || turn.UsageIsPartial)
                        {
                            missingT3Spans++;
                            missingT3NativeTokens += nativeTokens;
                            missingT3Messages += nativeMessages;
                            if (turn.T3Tokens is { } known) missingT3KnownTokens += known;
                            else missingT3WithoutUsage++;
                        }
                        else if (nativeMessages != 0 && observed == nativeTokens)
                        {
                            confirmed += nativeTokens;
                            confirmedMessages += nativeMessages;
                        }
                        else
                        {
                            mismatchedSpans++;
                            mismatchMessages += nativeMessages;
                            mismatchNativeTokens += nativeTokens;
                            mismatchT3Tokens += observed;
                            // Even a sub-1% difference is unverified. Count
                            // differences above 1% (native denominator) separately.
                            if (Math.Abs((decimal)observed - nativeTokens) * 100
                                > (decimal)nativeTokens * ClaudeOverlapMismatch.ThresholdPercent)
                                aboveThresholdSpans++;
                        }
                    }

                    // Out-of-order references must not move a span's anchor
                    // backwards and recount its native messages in a later span.
                    if (previous is null || response.At > previous) previous = response.At;
                    continue;
                }

                if (!inWindow)
                {
                    continue;
                }

                unmatched++;
                if (turn.T3Tokens is { } tokens)
                {
                    t3Only += tokens;
                    if (turn.UsageIsPartial) unmatchedWithPartialUsage++;
                }
                else
                {
                    unmatchedWithoutUsage++;
                }
            }
        }

        long windowTokens;
        long windowSubagentTokens;
        long mainMessages;
        await using (var window = connection.CreateCommand())
        {
            window.Transaction = transaction;
            window.CommandText =
                $"""
                SELECT COALESCE(SUM(input_tokens + output_tokens + cache_write_5m_tokens
                           + cache_write_1h_tokens + cache_read_tokens), 0),
                       COALESCE(SUM(CASE WHEN is_sidechain <> 0 THEN input_tokens + output_tokens
                           + cache_write_5m_tokens + cache_write_1h_tokens + cache_read_tokens ELSE 0 END), 0),
                       COUNT(*) FILTER (WHERE is_sidechain = 0)
                FROM cc_messages
                WHERE ($from IS NULL OR observed_at >= $from) AND observed_at < $to
                  AND {DeepSeekUsage.ClaudeOnly("cc_messages.model")};
                """;
            // Ledger timestamps are whole milliseconds. Both comparisons use
            // the first representable instant >= the actual (possibly sub-ms) bound.
            static string Bound(DateTimeOffset at) =>
                ClaudeCodeStore.Format(at.AddTicks(TimeSpan.TicksPerMillisecond - 1));
            AddParameter(window, "$from", from is { } start ? Bound(start) : null);
            AddParameter(window, "$to", Bound(to));
            await using var reader = await window.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            windowTokens = reader.GetInt64(0);
            windowSubagentTokens = reader.GetInt64(1);
            mainMessages = reader.GetInt64(2);
        }

        await transaction.CommitAsync(cancellationToken);
        var nativeOnly = windowTokens - confirmed - missingT3NativeTokens - mismatchNativeTokens;
        var allMissing = matched + unmatched > 0 && matched + unmatched == missingT3WithoutUsage + unmatchedWithoutUsage;
        return new ClaudeOverlapTokens(confirmed, t3Only, nativeOnly, "message_id", unmatched)
        {
            MainAgent = new ClaudeMainAgentOverlap(
                windowTokens - windowSubagentTokens, nativeOnly - windowSubagentTokens,
                allMissing ? null : t3Only + t3Matched, mainMessages,
                mainMessages - confirmedMessages - missingT3Messages - mismatchMessages, confirmedMessages),
            Unverified = new ClaudeOverlapUnverified(
                new ClaudeOverlapMissingT3Usage(missingT3Spans, missingT3NativeTokens)
                {
                    NativeMessages = missingT3Messages,
                    T3Tokens = missingT3KnownTokens,
                    SpansWithoutUsage = missingT3WithoutUsage
                },
                new ClaudeOverlapMismatch(mismatchedSpans, mismatchNativeTokens, mismatchT3Tokens, aboveThresholdSpans)
                {
                    NativeMessages = mismatchMessages
                }),
            MatchedTurns = matched,
            UnmatchedTurnsWithoutUsage = unmatchedWithoutUsage,
            UnmatchedTurnsWithPartialUsage = unmatchedWithPartialUsage,
            NativeOnlySubagentTokens = windowSubagentTokens,
            T3TokensOfMatchedTurns = t3Matched
        };
    }

    private static void AddParameter(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
}

internal static class ClaudeT3Overlap
{
    internal static readonly ClaudeUnavailable ReplayPending = new(
        "observations_missing", "Claude 转录尚在重放，部分回合的 message_id 映射未写入。");
    internal static async Task<object> ReadAsync(ClaudeCodeStore? store, IReadOnlyList<ClaudeT3TurnRef>? turns,
        DateTimeOffset? from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (store is null) return new ClaudeUnavailable("observations_missing", "未接入 Claude 原生账本。");
        if (turns is null) return new ClaudeUnavailable("observations_missing", "T3 Claude 回合数据缺失或无法完整读取。");
        try
        {
            var tokens = await OldStoreOverlap.ComputeT3OverlapAsync(store, turns, from, to, cancellationToken);
            return tokens is not null ? tokens : new ClaudeUnavailable(
                "observations_missing", "Claude 转录尚未提供 assistant 记录 uuid 到 message_id 的映射。");
        }
        catch (SqliteException)
        {
            return new ClaudeUnavailable("observations_missing", "本次无法读取 Claude 账本的重叠证据。");
        }
    }
}
