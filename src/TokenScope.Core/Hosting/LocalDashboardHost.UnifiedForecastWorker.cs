using System.Security.Cryptography;
using System.Text.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Forecast;

namespace TokenScope.Core.Hosting;

public sealed partial class LocalDashboardHost
{
    // One immutable publication per provider. Only the worker enters the evaluation
    // semaphore. HTTP reads never join a fit, including the first fit after restart.
    private sealed class ForecastFeed
    {
        public volatile ForecastPublication Latest = new([], []);
        public Task? Worker;
        public long LastViewed = -60_000;
        public int Generation;
        public string? LastSaved;
        public DateTimeOffset SaveAfter;
        public volatile string? LastReadings;
    }

    private sealed record ForecastPublication(
        Dictionary<string, UnifiedForecastWirePool> Rounds,
        Dictionary<string, DateTimeOffset> Conflicts);

    private sealed class ForecastBatch
    {
        public List<UnifiedForecastWirePool> Pools { get; set; } = [];
        public Dictionary<string, (string Key, DateTimeOffset At)> Owners { get; } = [];

        // Never persist raw account identifiers. The public slot alone cannot prove
        // ownership, especially after the Google instance order changes.
        public void Bind(string id, DateTimeOffset at, params string?[] identity) =>
            Owners[id] = (Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))).ToLowerInvariant(), at);

        public string ReadingSignature() => string.Join("|", Pools.Select(p =>
            $"{Owners.GetValueOrDefault(p.FigureId).Key}:{p.ObservedAt?.UtcTicks}:{p.ResetsAt?.UtcTicks}:{p.RemainingPercent}"));
    }

    private void StartUnifiedForecastWorkers()
    {
        var policy = ResolveUnifiedForecastRolloutPolicy();
        var token = _sharedReadLifetime;
        foreach (var (provider, feed) in _unifiedFeeds)
        {
            if (!policy.IsEnabled(provider))
            {
                Interlocked.Increment(ref feed.Generation);
                feed.Latest = new([], []);
                feed.LastReadings = null;
                continue;
            }
            if (feed.Worker is not null || UnifiedForecastManualRefresh) continue;
            RestoreUnifiedForecast(provider, feed);
            feed.Worker = Task.Run(() => RunUnifiedForecastAsync(provider, feed, token), token);
        }
    }

    private async Task<bool> DrainUnifiedForecastReadsAsync()
    {
        try
        {
            await Task.WhenAll(_unifiedFeeds.Values.Select(f => f.Worker ?? Task.CompletedTask))
                .WaitAsync(TimeSpan.FromSeconds(2));
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch (TimeoutException) { return false; }
        finally
        {
            foreach (var feed in _unifiedFeeds.Values) feed.Worker = null;
        }
    }

    private async Task RunUnifiedForecastAsync(string provider, ForecastFeed feed, CancellationToken token)
    {
        long finished = -60_000;
        var started = Environment.TickCount64;
        while (!token.IsCancellationRequested)
        {
            if (ResolveUnifiedForecastRolloutPolicy().IsEnabled(provider))
            {
                var now = Environment.TickCount64;
                bool viewed = now - Interlocked.Read(ref feed.LastViewed) < OverviewTurnsViewerWindow.TotalMilliseconds
                    || _overviewSnapshots?.ViewerSeenWithin(OverviewTurnsViewerWindow) == true;
                var interval = viewed ? UnifiedForecastInterval : UnifiedForecastIdleInterval;
                if (now - finished >= interval.TotalMilliseconds)
                {
                    if (await RefreshUnifiedForecastAsync(provider, viewed, token) || now - started >= 15_000)
                        finished = Environment.TickCount64;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
    }

    // False means the collector has yet to publish its first reading. Check again
    // without running the history adapters or taking the shared evaluation turn.
    internal async Task<bool> RefreshUnifiedForecastAsync(string provider, bool viewed, CancellationToken token)
    {
        var feed = _unifiedFeeds[provider];
        var generation = Volatile.Read(ref feed.Generation);
        using var metric = _runtimeMetrics.Measure("dashboard.refresh.unified_forecast");
        try
        {
            if (provider == "openai") await _repository.StartupReadAhead.WaitAsync(token);
            if (provider == "google") await _lastTurnsRead.WaitAsync(token);

            var readings = await ReadForecastBatchAsync(provider, fit: false, token);
            if (readings.Owners.Count == 0) return feed.LastReadings is not null;
            string signature = readings.ReadingSignature();
            if (!viewed && signature == feed.LastReadings)
            {
                SaveUnifiedForecast(provider, feed);
                return true;
            }

            await _unifiedForecastTurn.WaitAsync(token);
            try
            {
                if (UnifiedForecastBeforeEvaluateHook is { } before) await before(provider, token);
                var batch = await ReadForecastBatchAsync(provider, fit: true, token);
                if (UnifiedForecastAfterEvaluateHook is { } after) await after(provider, token);
                token.ThrowIfCancellationRequested();
                if (generation != Volatile.Read(ref feed.Generation)
                    || !ResolveUnifiedForecastRolloutPolicy().IsEnabled(provider)) return true;

                var at = UnifiedForecastUtcNow();
                var next = new ForecastPublication([], []);
                var prior = feed.Latest;
                foreach (var pool in batch.Pools)
                {
                    if (!batch.Owners.TryGetValue(pool.FigureId, out var owner)) continue;
                    if (pool.PoolConfidenceTier != "T4")
                        next.Rounds[owner.Key] = pool with { CalculatedAt = at };
                    else if (pool.UnavailableReason == UnifiedForecastWireContract.ReasonUnmatched)
                        next.Conflicts[owner.Key] = owner.At;
                    else if (prior.Rounds.TryGetValue(owner.Key, out var kept))
                        next.Rounds[owner.Key] = kept;
                }
                feed.Latest = next;
                feed.LastReadings = signature;
                SaveUnifiedForecast(provider, feed);
            }
            finally { _unifiedForecastTurn.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A failed fit is not a withdrawal. The next pass can retry, and
            // the request path still verifies every live owner and reading.
            metric.MarkFailed();
        }
        return true;
    }

    private Task<ForecastBatch> ReadForecastBatchAsync(string provider, bool fit, CancellationToken token) =>
        provider switch
        {
            "openai" => ReadOpenAiForecastBatchAsync(fit, token),
            "claude" => ReadClaudeForecastBatchAsync(fit, token),
            "google" => ReadGoogleForecastBatchAsync(fit, token),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };

    private async Task<UnifiedForecastWireResponse> ReadUnifiedForecastAsync(
        string provider, string? slot, CancellationToken token)
    {
        var feed = _unifiedFeeds[provider];
        Interlocked.Exchange(ref feed.LastViewed, Environment.TickCount64);
        var fence = _snapshotRevisions.Capture();
        var live = await ReadForecastBatchAsync(provider, fit: false, token);
        var current = _snapshotRevisions.Capture();
        if (current.ScopeEpoch != fence.ScopeEpoch)
        {
            live = await ReadForecastBatchAsync(provider, fit: false, token);
            if (!IsFenceUnchanged(current)) live = new();
        }
        var now = UnifiedForecastUtcNow();
        var latest = feed.Latest;
        var pools = new List<UnifiedForecastWirePool>();
        foreach (var reading in live.Pools)
        {
            if (slot is null ? reading.Slot == "selected" : reading.Slot != slot) continue;
            var pool = reading;
            if (live.Owners.TryGetValue(reading.FigureId, out var owner)
                && reading.RemainingPercent is { } left)
            {
                if (latest.Conflicts.TryGetValue(owner.Key, out var conflict) && conflict == owner.At)
                    pool = UnifiedForecastWireProjector.CreateOfficialOnlyPool(provider, reading.Slot,
                        reading.WindowMinutes, now, null, null, null, UnifiedForecastWireContract.ReasonUnmatched,
                        figureId: reading.FigureId);
                else if (latest.Rounds.TryGetValue(owner.Key, out var round) && round.CalculatedAt <= now)
                    pool = ApplyRound(reading, round, left);
            }
            pools.Add(pool);
        }
        return new(provider, now, current.BootId, current.ScopeEpoch, pools);
    }

    private static UnifiedForecastWirePool ApplyRound(
        UnifiedForecastWirePool live, UnifiedForecastWirePool round, double left)
    {
        var models = round.RemainingPercent == left ? round.Models : round.Models.Select(m =>
        {
            var (usd, tokens) = RemainingBalance(m.RoundUsd.Value, m.RoundTokens, left);
            return new UnifiedForecastWireModel(m.ModelId, m.ConfidenceTier, m.PriceTier, m.MultiplierBeta,
                m.RoundUsd, usd, m.UsdPerMillion, m.RoundTokens, tokens, m.RelativeHalfWidth90, m.BasisCode);
        }).ToArray();
        return new UnifiedForecastWirePool(live.FigureId, live.Slot, live.WindowMinutes, live.ObservedAt,
            live.ResetsAt, left, round.PoolConfidenceTier, round.PoolRoundUsd, null, models)
            { CalculatedAt = round.CalculatedAt };
    }

    private string ForecastFile(string provider) =>
        Path.Combine(_repository.DatabaseDirectory, $"unified-forecast-v4-{provider}.json");

    // Ignore the fit clock and live balance when deciding whether the calibration
    // changed. Each provider writes independently, including the initial warm-up.
    private static string CalibrationSignature(Dictionary<string, UnifiedForecastWirePool> rounds) =>
        JsonSerializer.Serialize(rounds.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => new
        {
            kv.Key, kv.Value.PoolConfidenceTier, kv.Value.PoolRoundUsd,
            Models = kv.Value.Models.Select(m => new { m.ModelId, m.ConfidenceTier, m.PriceTier,
                m.MultiplierBeta, m.RoundUsd, m.UsdPerMillion, m.RoundTokens, m.RelativeHalfWidth90, m.BasisCode })
        }));

    private void RestoreUnifiedForecast(string provider, ForecastFeed feed)
    {
        try
        {
            var path = ForecastFile(provider);
            if (!File.Exists(path)) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, UnifiedForecastWirePool>>(
                File.ReadAllBytes(path), UnifiedForecastWireJson.Options);
            if (saved is null || saved.Values.Any(p => p is null || p.CalculatedAt is null
                || !UnifiedForecastWireContract.IsValidSlotForProvider(p.Slot, provider))) return;
            feed.LastSaved = CalibrationSignature(saved);
            feed.SaveAfter = File.GetLastWriteTimeUtc(path) + UnifiedForecastSaveInterval;
            feed.Latest = new(saved, []);
        }
        catch (Exception) { /* A missing or unreadable cache is a cold start. */ }
    }

    private void SaveUnifiedForecast(string provider, ForecastFeed feed)
    {
        var rounds = feed.Latest.Rounds;
        var now = UnifiedForecastUtcNow();
        if (rounds.Count == 0 || now < feed.SaveAfter) return;
        var signature = CalibrationSignature(rounds);
        if (feed.LastSaved == signature) return;
        var path = ForecastFile(provider);
        feed.SaveAfter = now + UnifiedForecastSaveInterval;
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(rounds, UnifiedForecastWireJson.Options));
        File.Move(path + ".tmp", path, overwrite: true);
        feed.LastSaved = signature;
    }
}
