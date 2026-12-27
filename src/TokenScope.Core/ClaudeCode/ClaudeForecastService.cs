using TokenScope.Core.ClaudeCode.Calibration;
using TokenScope.Core.ClaudeCode.Forecast;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// One instance per native ledger. The collector owns acquisition; this service
/// freezes the same evidence for the hourly worker and the dashboard.
/// </summary>
internal sealed class ClaudeForecastService
{
    private readonly ClaudeQuotaSignalCollector _signals;
    private readonly Func<ClaudeCodeCollectorStatus> _nativeStatus;
    private readonly IClaudeForecastEngine _engine;
    private readonly ClaudeCalibrationService _calibration;
    private readonly TimeProvider _clock;
    private readonly bool _live;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private long _generation;
    private Snapshot? _cached;
    private long? _lastHour;
    private long _lastSignal;
    private long _pendingSignal;

    internal ClaudeForecastService(ClaudeQuotaSignalCollector signals, Func<ClaudeCodeCollectorStatus> nativeStatus,
        IClaudeForecastEngine engine, bool live, TimeProvider? clock = null)
    {
        _signals = signals;
        _nativeStatus = nativeStatus;
        _engine = engine;
        _clock = clock ?? TimeProvider.System;
        _live = live;
        _calibration = new ClaudeCalibrationService(signals.Store.DatabasePath, _clock);
    }

    // An all-accounts cut contains independent account partitions. Only the
    // verified native handle can select a partition; there is no "last account".
    private sealed record Partition(
        string Provider, string Account, string Org, string? Plan, string? Regime,
        string WindowKeys, string Method, long Generation);
    private sealed record Snapshot(
        ClaudeForecastEnvelope Envelope, ClaudeIdentityBridge[] Bridges,
        IReadOnlyDictionary<Partition, ClaudeForecastAccount> Cards,
        ClaudeQuotaSignalStore.ForecastMarker Marker, long Generation, DateTimeOffset ExpiresAt)
    {
        public bool Fresh(DateTimeOffset now, long generation, ClaudeQuotaSignalStore.ForecastMarker marker) =>
            generation == Generation && Marker == marker && now >= Envelope.GeneratedAt && now < ExpiresAt
            && Envelope.GeneratedAt.UtcTicks / TimeSpan.TicksPerHour == now.UtcTicks / TimeSpan.TicksPerHour;

        public object Select(string scope, ClaudeQuotaSignalStore.NativeBindings current)
        {
            if (scope == "all")
                return Bridges.All(b => current.ForScope(b.NativeKey) is { Status: "verified" } map
                    && map.AccountKey == b.AccountKey && map.OrgKey == b.OrgKey) ? Envelope : Refreshing;
            var account = Match(Bridges, scope);
            if (account is null || current.ForScope(account.NativeKey) is not { Status: "verified" } verified
                || verified.AccountKey != account.AccountKey || verified.OrgKey != account.OrgKey)
                return Unlinked;
            var key = Cards.Keys.SingleOrDefault(p => p.Provider == "claude" && p.Account == account.AccountKey
                && p.Org == account.OrgKey && p.Method == ClaudeForecastRun.Method && p.Generation == Generation);
            return key is null ? Unlinked : Cards[key];
        }
    }

    private static readonly ClaudeUnavailable Unlinked = new("observations_missing",
        "未找到唯一的账户与组织关联。请选择原生账户，或检查已配置的账户别名。");
    private static readonly ClaudeUnavailable Refreshing = new("observations_missing",
        "原生用量与额度证据正在同步，下一次读取将重新核对。");

    private static ClaudeIdentityBridge? Match(IEnumerable<ClaudeIdentityBridge> bridges, string scope)
    {
        var matches = bridges.Where(b => b.Verified && (scope is "school" or "personal"
                ? b.Scope == scope : b.NativeKey == scope))
            .DistinctBy(b => (b.AccountKey, b.OrgKey, b.NativeKey)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private bool Ready()
    {
        var native = _nativeStatus();
        var status = _signals.GetStatus();
        return native.LastScanAt is not null && !native.TranscriptScanPending && native.LastError is null
            && status is { State: "watching", LastPassAt: not null, LastError: null }
            && status.Logs.All(log => log.CaughtUp);
    }

    internal void Changed(bool signal)
    {
        Interlocked.Increment(ref _generation);
        if (signal) Interlocked.Increment(ref _pendingSignal);
        lock (_wake)
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    internal async Task<object> GetAsync(string? account, CancellationToken token)
    {
        var scope = (account ?? "all").Trim().ToLowerInvariant();
        if (scope is not ("all" or "school" or "personal")
            && (scope.Length != 64 || !scope.All(char.IsAsciiHexDigit))) return Unlinked;
        await _gate.WaitAsync(token);
        try
        {
            if (!Ready() || _signals.Store.ForecastBindings is not { } bindings) return Refreshing;
            var generation = Interlocked.Read(ref _generation);
            var marker = await _signals.Store.ForecastMarkerAsync(token);
            var now = _clock.GetUtcNow();
            if (_cached is { } cached && cached.Fresh(now, generation, marker))
                return cached.Select(scope, bindings);
            var input = await _signals.Store.ReadForecastInputAsync(now, now, _live, token, requireCurrent: true);
            if (scope != "all" && Match(input.Bridges, scope) is null) return Unlinked;
            var run = _engine.Evaluate(input, token);
            if (!SameCut(input, run) || generation != Interlocked.Read(ref _generation) || !Ready())
                return Refreshing;
            var updates = await _calibration.ProcessAsync(run, token);
            var envelope = run.WithQuality(updates).Envelope;
            var expires = input.Readings.Where(r => !r.Quarantined && r.Reset > now)
                .Select(r => r.Reset!.Value).Concat(run.Pools.Select(p => p.Id.Reset).Where(time => time > now))
                .Append(now.AddSeconds(60)).Min();
            var cards = envelope.Accounts.ToDictionary(a => new Partition(a.Provider, a.Account.AccountKey,
                a.Account.OrgKey, a.Account.Plan, a.Account.Regime,
                string.Join('|', run.Pools.Where(p => p.Id.AccountKey == a.Account.AccountKey
                    && p.Id.OrgKey == a.Account.OrgKey).Select(p => p.WindowKey).Order(StringComparer.Ordinal)),
                a.MethodVersion, generation));
            if (generation != Interlocked.Read(ref _generation) || _clock.GetUtcNow() >= expires
                || marker != await _signals.Store.ForecastMarkerAsync(token)) return Refreshing;
            var snapshot = new Snapshot(envelope, input.Bridges.ToArray(), cards, marker, generation, expires);
            _cached = snapshot;
            return snapshot.Select(scope, bindings);
        }
        finally { _gate.Release(); }
    }

    private static bool SameCut(ClaudeForecastInput input, ClaudeForecastRun run)
    {
        var result = run.Envelope;
        return result.GeneratedAt == input.GeneratedAt && result.RecordedThrough == input.RecordedThrough
            && result.Mode == (input.RecordedThrough > input.GeneratedAt ? "retrospective" : "as_of")
            && result.Accounts.DistinctBy(x => x.Account.AccountKey).Count() == result.Accounts.Count
            && result.Accounts.All(x => x.GeneratedAt == input.GeneratedAt && x.RecordedThrough == input.RecordedThrough
                && x.Mode == result.Mode && input.Bridges.Any(b => b.Verified
                    && b.AccountKey == x.Account.AccountKey && b.OrgKey == x.Account.OrgKey))
            && run.Pools.All(p => p.Live == input.Live && p.T == input.GeneratedAt && p.K == input.RecordedThrough);
    }

    // The source change notification is a wake-up, not a prediction timestamp.
    // J determines eligible jumps and the first freeze in each UTC hour from
    // the exact same run. Never manufacture an earlier issue for a replay.
    internal async Task CaptureDueAsync(CancellationToken token)
    {
        var hour = _clock.GetUtcNow().UtcTicks / TimeSpan.TicksPerHour;
        var signal = Interlocked.Read(ref _pendingSignal);
        if (!_live || _lastHour == hour && _lastSignal == signal || !Ready()) return;
        if (await GetAsync("all", token) is ClaudeForecastEnvelope)
        {
            _lastHour = hour;
            _lastSignal = signal;
        }
    }

    internal async Task RunAsync(Action failed, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try { await CaptureDueAsync(token); }
                catch (Exception ex) when (ex is not OperationCanceledException) { failed(); }
                var ticks = _clock.GetUtcNow().UtcTicks % TimeSpan.TicksPerHour;
                var wait = TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerMinute, TimeSpan.TicksPerHour - ticks));
                await _wake.WaitAsync(wait, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}

public sealed partial class ClaudeQuotaSignalStore
{
    // Append-only inputs and the explicit alias mapping are the cache's source
    // generation. Calibration writes in this same file are deliberately absent.
    internal sealed record ForecastMarker(long Signals, long Links, long Decisions,
        long Meters, long Owners, long Assignments, long SideCalls, string? Labels);

    internal async Task<ForecastMarker> ForecastMarkerAsync(CancellationToken token)
    {
        await using var connection = await OpenAsync(token, readOnly: true);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT IFNULL(MAX(rowid),0) FROM cc_quota_readings),
                   (SELECT IFNULL(MAX(rowid),0) FROM claude_instance_account_links),
                   (SELECT IFNULL(MAX(id),0) FROM claude_signal_decisions),
                   (SELECT IFNULL(MAX(rowid),0) FROM cc_message_observations),
                   (SELECT IFNULL(MAX(rowid),0) FROM cc_owner_segments),
                   (SELECT IFNULL(MAX(decision_id),0) FROM cc_attribution_decisions),
                   (SELECT IFNULL(MAX(rowid),0) FROM cc_side_calls),
                   (SELECT value FROM cc_meta WHERE key='setting.desktop_account_labels');
            """;
        await using var row = await command.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        return new ForecastMarker(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2),
            row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), row.GetInt64(6), NullableString(row, 7));
    }
}
