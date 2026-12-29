using TokenScope.Core.Configuration;
using System.Globalization;
using System.Text.Json;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// Native usage, recorded notices and user-set local budgets. Plan capacity
/// comes only from the independently resolved quota signals.
/// </summary>
public sealed partial class ClaudeCodeAnalyticsService
{
    public const string FiveHourBudgetKey = "five_hour_budget_usd";
    public const string WeeklyBudgetKey = "weekly_budget_usd";
    public const string FiveHourCalibrationsKey = "five_hour_calibrations";
    public const string DesktopAccountLabelsKey = "desktop_account_labels";
    private static readonly TimeSpan BlockLength = TimeSpan.FromHours(5);
    // Recorded resets fall on ten-minute marks: 12:36 opens 12:30-17:30.
    private static readonly TimeSpan WindowAlignment = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan LoadHorizon = TimeSpan.FromDays(35);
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

    /// <summary>The ledger in memory. Without it, and whenever it cannot be kept, an answer reads all rows.</summary>
    internal ClaudePageBook? Book { get; init; }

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
        // Refuses a wrong question before anything is read for it.
        var overlapWindow = OverlapWindow.Resolve(now, tz, range, overlapTo);
        var desktop = await ClaudeDesktopAccounts.ReadAsync(_desktopDataRoot, cancellationToken, _fixture);
        // What is said about the ledger, and what T3 names in it, must not be newer than the ledger itself.
        var status = _status();
        var turns = status.TranscriptScanPending ? null : await ReadT3TurnsAsync(overlapWindow, cancellationToken);
        using var kept = Book is null ? null : await Book.OpenAsync(now, turns, cancellationToken);
        var ledger = kept?.Ledger;
        if (generatedAt is null)
        {
            // Whatever was stored until here is in the ledger, so this is the moment the answer is for.
            now = DateTimeOffset.UtcNow;
            overlapWindow = OverlapWindow.Resolve(now, tz, range, overlapTo);
        }
        var usage = kept?.Usage?.At(now);
        var accountKeys = await AccountKeysAsync(desktop, ledger, cancellationToken);
        var account = Canonical(ResolveAccount(accountScope, desktop), accountKeys);
        var (allMessages, side) = await ReadRowsAsync(ledger, now - LoadHorizon, now.AddMinutes(1), accountKeys, cancellationToken);
        var messages = allMessages.Of(account);
        IEnumerable<ClaudeSideRow> SideOf(string? key) =>
            key is null ? side.All : side.All.Where(row => ApiAccountKey(row.Account, accountKeys) == key);
        var ownSide = SideOf(account).ToArray();
        ClaudeSideShare? SideShare(DateTimeOffset start, DateTimeOffset end) => side.Share(ClaudeSideRows.Between(ownSide, start, end), start);
        var allTime = ledger?.Totals(account)
            ?? await _store.GetTotalsAsync(cancellationToken: cancellationToken, accountKey: account);
        var trustedSessions = await TrustedSessionsAsync(account, desktop, ledger, cancellationToken);
        var limitEvents = await AccountLimitsAsync(trustedSessions, cancellationToken);
        var useSettings = account is null || IsNamedAccount(account);
        var budgets = new ClaudeBudgets(
            useSettings ? ParseMoney(await _store.GetSettingAsync(AccountSetting(FiveHourBudgetKey, account), cancellationToken)) : null,
            useSettings ? ParseMoney(await _store.GetSettingAsync(AccountSetting(WeeklyBudgetKey, account), cancellationToken)) : null);

        // The same days as in the overview: from a midnight of the reader, with 23 or 25 hours when the clocks change.
        var date = TimeZoneInfo.ConvertTime(now, overlapWindow.Zone).Date;
        DateTimeOffset Day(int offset) => AnalyticsCalendar.Midnight(date.AddDays(offset), overlapWindow.Zone);
        var (today, weekStart, monthStart) = (Day(0), Day(-6), Day(-29));
        ClaudeUsagePeriod Period(string key, string label, DateTimeOffset start, DateTimeOffset end)
        {
            var everybody = allMessages.Between(start, end);
            return new(key, label, start, end, messages.Between(start, end).Totals())
            {
                AllTokens = everybody.Totals().TotalTokens,
                UnassignedTokens = everybody.Of(ClaudeDesktopAccounts.Unassigned).Totals().TotalTokens,
                Side = SideShare(start, end)
            };
        }
        async Task<long> LifetimeAsync(string? key)
        {
            var row = ledger?.Totals(key) ?? await _store.GetTotalsAsync(cancellationToken: cancellationToken, accountKey: key);
            return row.InputTokens + row.OutputTokens + row.CacheWriteTokens + row.CacheReadTokens + SideOf(key).Sum(static used => used.Tokens.Total);
        }
        var periods = new List<ClaudeUsagePeriod>
        {
            Period("today", "今日", today, now),
            Period("yesterday", "昨日", Day(-1), today),
            Period("7d", "近 7 天", weekStart, now),
            Period("30d", "近 30 天", monthStart, now),
            new(
                "lifetime",
                "全部历史",
                allTime.FirstAt,
                now,
                ClaudeRowsWithSide.Add(new ClaudeUsageTotals(
                    allTime.Messages,
                    allTime.Sessions,
                    allTime.InputTokens,
                    allTime.OutputTokens,
                    allTime.CacheWriteTokens,
                    allTime.CacheReadTokens,
                    allTime.InputTokens + allTime.OutputTokens
                    + allTime.CacheWriteTokens + allTime.CacheReadTokens,
                    allTime.CostUsd), ownSide))
            {
                AllTokens = await LifetimeAsync(null),
                UnassignedTokens = await LifetimeAsync(ClaudeDesktopAccounts.Unassigned),
                Side = side.Share(ownSide, null)
            }
        };

        var models = ModelUsage(messages.Between(monthStart, now));
        var accountModels = await AccountModelsAsync(
            allMessages.Between(monthStart, now), desktop, cancellationToken);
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
        var lastDayCost = messages.Between(now.AddHours(-24), now).Spend().Cost;
        var weekly = BudgetUsage("weekly", budgets.WeeklyUsd, week.CostUsd, week.TotalTokens,
            lastDayCost > 0 ? lastDayCost / 24m : null, null) with
        {
            Observed = budgets.WeeklyUsd is not null
                || limitEvents.Any(static limit => limit.Kind.EndsWith("weekly", StringComparison.Ordinal))
        };

        var recent = allMessages.Between(now.AddHours(-48), now);
        var (rolling48, rolling24, rolling1) = (RollingUsage(now, 48, account, recent, status),
            RollingUsage(now, 24, account, recent, status), RollingUsage(now, 1, account, recent, status));
        var rates = messages.Between(weekStart, now).Pace(TimeSpan.FromMinutes(5))
            .Select(model => new ClaudeObservedRate(model.Model, ModelLabel(model.Model),
                model.Tokens, model.Cost * 12m / model.Slots)).OrderBy(x => x.Model).ToArray();
        var attribution = await AttributionSummaryAsync(accountKeys, ledger, cancellationToken);
        var overlap = await ReadOverlapAsync(
            // T3 names the main responses of a turn and what they used. It knows of no side call.
            overlapWindow, account, messages.Responses, status.TranscriptScanPending, turns, ledger, cancellationToken);
        // Nothing from here on is read from the ledger.
        kept?.Dispose();
        var signals = QuotaSource?.Invoke();
        var names = signals is null ? null : await signals.Store.GetAccountLabelsAsync(cancellationToken) as ClaudeAccountLabels;
        var (accounts, summary) = ClaudeQuotaSignalStore.AttachNativePools(
            accountModels, now, signals?.Store, signals?.GetStatus(), names?.Resolver);
        if (signals is not null && accounts.Any(row => row.IdentityMap?.Status == "verified"))
            accounts = usage is not null ? signals.Store.AttachRecordedUsage(accounts, now, usage)
                : await signals.Store.AttachRecordedUsageAsync(accounts, now, cancellationToken);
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
            ObservedRates7d = rates,
            QuotaSummary = summary,
            AccountScope = account ?? "all",
            Rolling48HoursExact = rolling48 with { Side = SideShare(rolling48.From, rolling48.To) },
            Rolling24HoursExact = rolling24 with { Side = SideShare(rolling24.From, rolling24.To) },
            Rolling1HoursExact = rolling1,
            CanCalibrateAccount = IsNamedAccount(account),
            DesktopQuota = account is not null ? desktop.QuotaByAccount.GetValueOrDefault(account) : null,
            Attribution = attribution,
            Coverage = Coverage(status),
            Overlap = overlap
        };
    }

    // The responses with the side calls on top, and all side calls there are.
    private async Task<(ClaudeUsageRows Rows, ClaudeSideRows Side)> ReadRowsAsync(ClaudePageLedger? ledger, DateTimeOffset since,
        DateTimeOffset until, IReadOnlyDictionary<string, string> accountKeys, CancellationToken cancellationToken, string? account = null)
    {
        var stored = ClaudeCodeStore.AccountFilter(account);
        ClaudeUsageRows rows = ledger?.Rows(since, until, accountKeys) is { } kept ? stored is not null ? kept.Stored(stored) : kept
            : new LoadedClaudeRows(await _store.GetMessagesAsync(since, until, cancellationToken, account), accountKeys);
        // After the responses, see ClaudeSideLedger.
        var side = await _store.Side.ReadAsync(cancellationToken);
        var used = side.Between(since, until);
        return (ClaudeRowsWithSide.Of(rows, stored is null ? used : used.Where(row => IsOf(row, stored)).ToArray(), accountKeys), side);
    }

    private static bool IsOf(ClaudeSideRow row, string stored) => (row.Account ?? ClaudeDesktopAccounts.Unassigned) == stored;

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
        ClaudeUsageRows rows,
        ClaudeDesktopAccounts accounts,
        CancellationToken cancellationToken)
    {
        var groups = rows.ByAccount().ToDictionary(static group => group.Key, static group => group.Rows, StringComparer.Ordinal);
        var knownAccounts = accounts.Accounts.Concat(groups.Keys)
            .Where(key => key != ClaudeDesktopAccounts.Unassigned)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var unassigned = groups.GetValueOrDefault(ClaudeDesktopAccounts.Unassigned);
        if (knownAccounts.Length == 0 && unassigned is null) return [];
        var storedLabels = await _store.GetSettingAsync(DesktopAccountLabelsKey, cancellationToken);
        var labels = storedLabels is null ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(storedLabels);
        var result = new List<ClaudeAccountModelUsage>();
        foreach (var account in knownAccounts)
        {
            var usage = groups.GetValueOrDefault(account) ?? rows.Of(account);
            var label = labels?.GetValueOrDefault(account)
                        ?? (accounts.Accounts.Contains(account) ? $"桌面账户 {account[..6]}" : $"Claude 账户 {account[..6]}");
            result.Add(new(account, label, accounts.CurrentAccounts.Contains(account),
                usage.Totals(), ModelUsage(usage))
            {
                Evidence = EvidenceTotals(usage)
            });
        }
        if (unassigned is not null)
            result.Add(new(ClaudeDesktopAccounts.Unassigned, "账户未归属", false,
                unassigned.Totals(), ModelUsage(unassigned))
            {
                Evidence = EvidenceTotals(unassigned)
            });
        return result;
    }

    /// <summary>What each part of a set of responses was attributed by.</summary>
    private static IReadOnlyList<ClaudeEvidenceTotals> EvidenceTotals(ClaudeUsageRows rows) =>
        rows.ByEvidence()
            .Select(group => new ClaudeEvidenceTotals(group.Evidence, EvidenceLabel(group.Evidence), group.Totals))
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
        ClaudePageLedger? ledger,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in (desktop?.Accounts ?? []).Concat(
                     ledger?.DesktopKeys ?? await _store.GetDesktopAccountKeysAsync(cancellationToken)))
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

    internal static string ApiAccountKey(string? accountHash, IReadOnlyDictionary<string, string> accountKeys) =>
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
        ClaudePageLedger? ledger,
        CancellationToken cancellationToken)
    {
        var status = _status();
        var rows = ledger?.Attribution() ?? await _store.GetAttributionBreakdownAsync(byRoot: false, cancellationToken);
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
        var accountKeys = await AccountKeysAsync(desktop, null, cancellationToken);
        var summary = await AttributionSummaryAsync(accountKeys, null, cancellationToken);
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
        ClaudePageLedger? ledger,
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
        foreach (var (session, owner) in ledger?.SessionOwners() ?? await _store.GetSessionOwnersAsync(cancellationToken))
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
        using var kept = Book is null ? null : await Book.OpenAsync(now, null, cancellationToken);
        var ledger = kept?.Ledger;
        var accountKeys = await AccountKeysAsync(desktop, ledger, cancellationToken);
        var account = Canonical(ResolveAccount(accountScope, desktop), accountKeys);
        if (account == UnavailableAccount && accountScope != "current")
            throw new ClaudeAccountException("key_collision");
        var trustedSessions = await TrustedSessionsAsync(account, desktop, ledger, cancellationToken);
        hours = Math.Clamp(hours, 1, 24 * 90);
        bucketMinutes = Math.Clamp(bucketMinutes, 1, 24 * 60);
        var (history, _) = await ReadRowsAsync(ledger, now - LoadHorizon, now.AddMinutes(1), accountKeys, cancellationToken, account);
        var limitEvents = await AccountLimitsAsync(trustedSessions, cancellationToken);
        var prompts = await _store.GetPromptTimesAsync(now - LoadHorizon, now.AddMinutes(1), cancellationToken, trustedSessions);
        var windows = WithLimitHits(
            BuildBlocks(history, now, OfficialFiveHourEnds(limitEvents), prompts),
            limitEvents);

        // The newest window, even when it has already ended: its reset is
        // still the most useful frame until the next request opens another.
        var frame = currentWindow ? windows.LastOrDefault() : null;
        DateTimeOffset rangeStart;
        DateTimeOffset rangeEnd;
        if (frame is not null)
        {
            // Window starts fall on ten-minute marks; five-minute buckets
            // keep their edges on the window's own edges.
            bucketMinutes = 5;
            rangeStart = frame.Start;
            rangeEnd = frame.End;
        }
        else
        {
            // Exactly the hours that are asked for. The buckets stay on the
            // clock, so the first one only holds what is left of it.
            rangeStart = now.AddHours(-hours).ToUniversalTime();
            rangeEnd = now;
        }

        var bucketTicks = TimeSpan.FromMinutes(bucketMinutes).Ticks;
        var until = rangeEnd < now ? rangeEnd : now.AddMinutes(1);
        var messages = rangeStart >= now - LoadHorizon
            ? history.Between(rangeStart, until)
            : (await ReadRowsAsync(ledger, rangeStart, until, accountKeys, cancellationToken, account)).Rows;
        var series = messages.Series(TimeSpan.FromTicks(bucketTicks))
            .OrderByDescending(static item => item.Cost)
            .ThenByDescending(static item => item.Tokens)
            .Select(item => new ClaudeTimelineSeries(
                item.Model,
                ModelLabel(item.Model),
                item.Tokens,
                item.Cost,
                item.Slots.Select(slot => new ClaudeTimelinePoint(
                    new DateTimeOffset(slot.Slot * bucketTicks, TimeSpan.Zero),
                    slot.Tokens,
                    slot.Cost,
                    slot.Messages)).ToArray()))
            .ToArray();
        return new ClaudeTimeline(rangeStart, rangeEnd, bucketMinutes, series)
        {
            Windows = windows
                .Where(window => window.End > rangeStart && window.Start < rangeEnd)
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
        using var kept = Book is null ? null : await Book.OpenAsync(now, null, cancellationToken);
        var ledger = kept?.Ledger;
        var accountKeys = await AccountKeysAsync(desktop, ledger, cancellationToken);
        var account = Canonical(ResolveAccount(accountScope, desktop), accountKeys);
        var trustedSessions = await TrustedSessionsAsync(account, desktop, ledger, cancellationToken);
        var aggregates = ledger?.Sessions(account) ?? await _store.GetSessionAggregatesAsync(cancellationToken, account);
        kept?.Dispose();
        var stored = ClaudeCodeStore.AccountFilter(account);
        var side = (await _store.Side.ReadAsync(cancellationToken)).All.Where(row => stored is null || IsOf(row, stored))
            .ToLookup(static row => row.SessionKey, StringComparer.Ordinal);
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
                    ClaudeRowsWithSide.Add(new ClaudeUsageTotals(
                        item.Messages,
                        1,
                        item.InputTokens,
                        item.OutputTokens,
                        item.CacheWriteTokens,
                        item.CacheReadTokens,
                        item.InputTokens + item.OutputTokens
                        + item.CacheWriteTokens + item.CacheReadTokens,
                        item.CostUsd), side[ClaudeQuotaSignalKeys.ShortHash(item.SessionId) ?? ""]),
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
        ClaudeUsageRows messages,
        DateTimeOffset now,
        IReadOnlyList<DateTimeOffset>? officialEnds = null,
        IReadOnlyList<DateTimeOffset>? prompts = null)
    {
        officialEnds ??= [];
        prompts ??= [];
        var blocks = new List<ClaudeBlock>();
        DateTimeOffset first = default;
        DateTimeOffset start = default;
        DateTimeOffset end = default;
        var official = false;
        var open = false;
        var passed = 0;
        foreach (var at in messages.Times())
        {
            // The resets are in order. The next one after this response ends its window, if that has begun.
            while (passed < officialEnds.Count && officialEnds[passed] <= at) passed++;
            DateTimeOffset? anchor = passed < officialEnds.Count && officialEnds[passed] - BlockLength <= at
                ? officialEnds[passed] : null;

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

                // A side call opens no window if only its turn is known. All belong to the one they fall into, also before its response.
                var from = nextStart;
                if (open)
                {
                    var until = at < end ? at : end;
                    blocks.Add(
                        BuildBlock(start, nextStart < end ? nextStart : end, messages.Between(first, until), now)
                            with { OfficialBounds = official });
                    if (from < until) from = until;
                }

                start = nextStart;
                end = nextEnd;
                official = anchor is not null;
                first = from;
                open = true;
            }
        }

        if (open)
        {
            blocks.Add(BuildBlock(start, end, messages.Between(first, end), now) with { OfficialBounds = official });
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
        ClaudeUsageRows rows,
        DateTimeOffset now)
    {
        var (count, first, last, tokens, cost, used) = rows.Spend();
        var active = now < end && now >= start;
        var span = last - first < MinimumBurnSpan ? MinimumBurnSpan : last - first;
        var hours = (decimal)span.TotalHours;
        decimal? costPerHour = hours > 0 ? cost / hours : null;
        long? tokensPerHour = hours > 0 ? (long)(tokens / (double)hours) : null;
        var models = used
            .Select(model => new ClaudeBlockModel(
                model.Model,
                ModelLabel(model.Model),
                model.Tokens,
                model.Cost,
                hours > 0 ? model.Cost / hours : null))
            .OrderByDescending(static item => item.CostUsd)
            .ToArray();
        return new ClaudeBlock(
            start,
            end,
            active,
            first,
            last,
            count,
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
        ClaudeUsageRows messages,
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
                var used = messages.Between(block.Start, at, through: true).Spend();
                samples.Add(new(block.Start, at, source, percent, used.Cost, used.Tokens, null));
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
        ClaudeUsageRows messages,
        DateTimeOffset now)
    {
        var from = now - RecentRateSpan > window.Start ? now - RecentRateSpan : window.Start;
        var span = now - from < MinimumRecentSpan ? MinimumRecentSpan : now - from;
        return messages.Between(from, now, through: true).Spend().Cost / (decimal)span.TotalHours;
    }

    private static IReadOnlyList<ClaudeModelUsage> ModelUsage(ClaudeUsageRows messages)
    {
        var groups = messages.ByModel();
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
