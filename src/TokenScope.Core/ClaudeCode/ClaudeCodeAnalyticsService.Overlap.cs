using System.Diagnostics;
using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode;

public sealed partial class ClaudeCodeAnalyticsService
{
    private static readonly TimeSpan T3TurnCacheLifetime = TimeSpan.FromSeconds(60);
    private readonly Func<CancellationToken, Task<IReadOnlyList<ClaudeT3TurnRef>?>>? _t3TurnProvider;
    private readonly SemaphoreSlim _t3TurnsGate = new(1, 1);
    private long? _t3TurnsReadAt;
    private IReadOnlyList<ClaudeT3TurnRef>? _cachedT3Turns;

    private sealed record OverlapWindow(
        DateTimeOffset From, DateTimeOffset To, TimeZoneInfo Zone, string TimeZone, string Kind, bool UseCache)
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
            return new OverlapWindow(from, to, zone, id, localDays ? "local_days" : "rolling",
                tz is null && range is null && overlapTo is null);
        }
    }

    private async Task<IReadOnlyList<ClaudeT3TurnRef>?> ReadT3TurnsAsync(OverlapWindow window, CancellationToken cancellationToken) =>
        _t3TurnProvider is null ? null
            : window.UseCache ? await ReadCachedT3TurnsAsync(cancellationToken) : await _t3TurnProvider(cancellationToken);

    private async Task<ClaudeOverlap> ReadOverlapAsync(
        OverlapWindow window, string? account, ClaudeUsageRows messages, bool replayPending,
        IReadOnlyList<ClaudeT3TurnRef>? turns, ClaudePageLedger? ledger, CancellationToken cancellationToken)
    {
        // T3 identifies the turn and provider instance, not the billing account at
        // the time of the turn. A native decision cannot prove both sides.
        var selected = account is null ? null : new ClaudeAccountOverlap(
            account, messages.Between(window.From, window.To).Exact(),
            new ClaudeUnavailable("observations_missing", account switch
            {
                UnavailableAccount => "无法唯一确定所选账户。",
                ClaudeDesktopAccounts.Unassigned => "原生响应未归属，不能按账户核对。",
                _ => "T3 未提供回合发生时的计费账户关联，只能核对全机交集。"
            }));
        var tokens = replayPending ? ClaudeT3Overlap.ReplayPending
            : _t3TurnProvider is null
                ? new ClaudeUnavailable("observations_missing", "未接入 T3 Claude 回合数据。")
                : await ClaudeT3Overlap.ReadAsync(_store, turns, window.From, window.To, cancellationToken, ledger);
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
