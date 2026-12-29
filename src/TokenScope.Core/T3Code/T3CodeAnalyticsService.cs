using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Configuration;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Storage;

namespace TokenScope.Core.T3Code;

/// <summary>
/// A client-specific view of the usage T3 recorded for each provider turn.
/// It never ingests these counters into the native Codex or Claude ledgers:
/// those clients can share the very same provider requests and subscriptions.
/// </summary>
public sealed partial class T3CodeAnalyticsService
{
    private const long SnapshotLifetimeMilliseconds = 5 * 60 * 1000;

    private readonly IReadOnlyList<string>? _sourceRoots;
    private readonly FixtureSources? _fixture;
    private readonly Func<DateTimeOffset> _clock;
    private readonly T3NativeEvidenceReader _nativeEvidenceReader;
    private readonly object _snapshotGate = new();
    private readonly Dictionary<string, SourceSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private int _databaseReads;
    private int _skippedReads;

    /// <summary>Monotonic millisecond clock for snapshot reuse; injectable for specs.</summary>
    internal Func<long> MonotonicMilliseconds { get; set; } = static () => Environment.TickCount64;

    /// <summary>Number of calls that attempted to read the projection database.</summary>
    internal int DatabaseReads => Volatile.Read(ref _databaseReads);

    /// <summary>Number of calls served from a matching file signature instead of the database.</summary>
    internal int SkippedReads => Volatile.Read(ref _skippedReads);

    public T3CodeAnalyticsService(
        IReadOnlyList<string>? sourceRoots = null,
        Func<DateTimeOffset>? clock = null,
        FixtureSources? fixture = null)
    {
        _sourceRoots = sourceRoots;
        _fixture = fixture;
        _nativeEvidenceReader = new T3NativeEvidenceReader(fixture);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static bool IsSupportedRange(string? range) =>
        range is null or "24h" or "48h" or "7d" or "30d" or "all";

    public static bool IsSupportedSupplier(string? supplier) =>
        supplier is null or "all" or "openai" or "anthropic" or "google" or "deepseek" or "other";

    private static string SupplierOf(Turn turn)
    {
        if (turn.Provider is "claudeAgent" or "opencode")
        {
            if (turn.ObservedModels.Any(DeepSeekUsage.IsModel))
                return turn.ObservedModels.All(DeepSeekUsage.IsModel) ? "deepseek" : "other";
            if (turn.ObservedModels.Count == 0 && DeepSeekUsage.Channel(turn.InstanceId) != "unknown"
                && turn.RequestedModels.Count > 0 && turn.RequestedModels.All(DeepSeekUsage.IsModel))
                return "deepseek";
        }
        return SupplierOf(turn.Provider);
    }

    // An Antigravity session can serve a Claude model using Google's quota.
    // The recorded provider channel, never a model prefix, owns the usage.
    private static string SupplierOf(string provider) => provider switch
    {
        "codex" => "openai",
        "claudeAgent" => "anthropic",
        "antigravity" or "gemini" => "google",
        _ => "other"
    };

    public async Task<T3CodeOverview> GetOverviewAsync(
        string? range = null, CancellationToken cancellationToken = default, string? tz = null,
        string? supplier = null)
    {
        if (!IsSupportedRange(range))
            throw new ArgumentException("Supported T3 ranges: 24h, 48h, 7d, 30d, all.", nameof(range));
        if (!IsSupportedSupplier(supplier))
            throw new ArgumentException("Unsupported usage supplier.", nameof(supplier));
        supplier ??= "all";
        bool InScope(string provider) => supplier == "all" || SupplierOf(provider) == supplier;

        range ??= "7d";
        var now = _clock().ToUniversalTime();
        var zone = string.IsNullOrWhiteSpace(tz) ? TimeZoneInfo.Utc : AnalyticsCalendar.Resolve(tz.Trim());
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        DateTimeOffset? since = range switch
        {
            "24h" => now.AddHours(-24),
            "48h" => now.AddHours(-48),
            "7d" when tz is not null => AnalyticsCalendar.Midnight(today.AddDays(-6), zone),
            "30d" when tz is not null => AnalyticsCalendar.Midnight(today.AddDays(-29), zone),
            "7d" => now.AddDays(-7),
            "30d" => now.AddDays(-30),
            _ => null
        };
        var reads = new List<SourceRead>();
        foreach (var location in ResolveLocations())
        {
            cancellationToken.ThrowIfCancellationRequested();
            reads.Add(await ReadSourceAsync(location, cancellationToken));
        }

        bool InRange(Turn turn) => turn.At is { } at && (since is null || at >= since)
            && (tz is null && range != "48h" ? at <= now : at < now);
        var rawTurns = reads.SelectMany(read => read.Turns)
            .Where(t => InScope(t.Provider) || (supplier is "deepseek" or "other" &&
                t.Provider is "claudeAgent" or "opencode")).ToArray();
        // Merge restored/partial copies before selecting the range: the final
        // turn's timestamp, not an older copy's timestamp, owns the activity.
        var uniqueTurns = rawTurns.GroupBy(turn => turn.Identity, StringComparer.Ordinal)
            .Select(MergeNativeTurn)
            .ToArray();
        bool Selected(Turn turn) => supplier == "all" || SupplierOf(turn) == supplier;
        var undated = uniqueTurns.Count(turn => Selected(turn) && turn.At is null);
        var turns = uniqueTurns.Where(t => InRange(t) && (Selected(t) ||
            (t.Provider == "claudeAgent" && t.ObservedModels.Count == 0))).ToArray();
        // Recovered native usage is useful on the T3 page but cannot prove
        // that the T3 projection independently recorded the same amount.
        var projectedTurns = turns;
        var native = await _nativeEvidenceReader.ReadAsync(turns
            .Where(turn => turn.NativeSessionId is not null && turn.NativeTurnId is not null
                           && turn.NativeRoots.Count > 0
                           && ((turn.Provider == "claudeAgent" && turn.ObservedModels.Count == 0)
                               || (turn.Provider is "claudeAgent" or "codex"
                                   && (turn.Usage.Input is null || turn.Usage.Output is null))))
            .Select(turn => new T3NativeEvidenceTarget(turn.Identity, turn.Provider,
                turn.NativeSessionId!, turn.NativeTurnId!, turn.NativeRoots)).ToArray(), cancellationToken);
        turns = turns.Select(turn => native.Evidence.TryGetValue(turn.Identity, out var evidence)
            ? ApplyNativeEvidence(turn, evidence) : turn).ToArray();
        turns = turns.Where(Selected).ToArray();
        var selectedIdentities = turns.Select(turn => turn.Identity).ToHashSet(StringComparer.Ordinal);
        projectedTurns = projectedTurns.Where(t => selectedIdentities.Contains(t.Identity)).ToArray();
        var duplicateCount = rawTurns.Count(turn => selectedIdentities.Contains(turn.Identity)) - turns.Length;
        CodexLedgerMapping? codexLedger = null;
        if (InScope("codex"))
            (turns, codexLedger) = await ApplyCodexLedgerAsync(turns, since, now, cancellationToken);
        var readableSources = reads.Count(read => read.Readable);
        var unavailableSources = reads.Count - readableSources;
        var readable = readableSources > 0;
        var sourcesComplete = readable && unavailableSources == 0;
        var state = !readable
            ? reads.All(read => read.State == "missing") ? "not_found" : "unavailable"
            : reads.Any(read => !read.Readable || read.Error is not null) ? "partial" : "ready";
        var totals = Aggregate(turns, sourcesComplete);
        var bucketMinutes = range is "24h" or "48h" ? 60 : 1440;
        var models = turns.GroupBy(turn => (turn.Provider, turn.InstanceId,
                Models: JsonSerializer.Serialize(turn.ObservedModels)))
            .Select(group =>
            {
                var values = group.ToArray();
                var total = Aggregate(values, sourcesComplete);
                var observed = values[0].ObservedModels;
                return new T3CodeModelUsage(
                    group.Key.Provider, group.Key.InstanceId,
                    observed.Count == 1 ? observed[0] : null,
                    ModelStatus(observed), observed,
                    values.SelectMany(turn => turn.RequestedModels).Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal).ToArray(),
                    total.Turns, total.InputTokens, total.CachedInputTokens,
                    total.CacheCreationTokens, total.OutputTokens, total.ReasoningTokens,
                    total.TotalTokens, total.TokenStatus,
                    values.Min(turn => turn.At), total.LastActivityAt)
                {
                    PartialTurns = values.Count(turn => turn.Usage.Status == "partial"),
                    UnavailableTurns = values.Count(turn => turn.Usage.Status == "unavailable"),
                    Timeline = BuildTimeline(values, bucketMinutes, sourcesComplete, zone),
                    Provenance = Provenance(values),
                    EvidenceSources = EvidenceSources(values),
                    ModelEvidenceSources = values.SelectMany(turn => turn.ModelEvidenceSources)
                        .Distinct(StringComparer.Ordinal).ToArray(),
                    NativeModelRecoveredTurns = values.Count(turn => turn.NativeModelRecovered),
                    NativeUsageRecoveredTurns = values.Count(turn => turn.NativeUsageRecovered),
                    NativeKnownTokensAdded = values.Sum(turn => turn.NativeKnownTokensAdded)
                };
            })
            .OrderByDescending(row => row.TotalTokens)
            .ThenBy(row => row.Provider, StringComparer.Ordinal)
            .ThenBy(row => row.Model, StringComparer.Ordinal)
            .ToArray();
        var timeline = BuildTimeline(turns, bucketMinutes, sourcesComplete, zone);
        var sources = reads.Select(read =>
        {
            var selected = read.Turns.Where(t => selectedIdentities.Contains(t.Identity) && InRange(t)).ToArray();
            return new T3CodeSourceStatus(read.Location.Name, read.State, read.Version,
                selected.Length, selected.Select(turn => turn.At).Max(), read.Error,
                read.Instances.Where(i => selected.Any(t => t.InstanceId == i.InstanceId) ||
                    (InScope(i.Provider) && (supplier == "all" || DeepSeekUsage.Channel(i.InstanceId) == "unknown"))).ToArray());
        }).ToArray();
        var overview = new T3CodeOverview(now, range, since, now, state, sources, totals,
            new T3CodeCoverage(
                turns.Count(turn => turn.Usage.Status == "complete"),
                turns.Count(turn => turn.Usage.Status == "partial"),
                turns.Count(turn => turn.Usage.Status == "unavailable"),
                turns.Count(turn => turn.ObservedModels.Count == 1),
                turns.Count(turn => turn.ObservedModels.Count > 1),
                turns.Count(turn => turn.ObservedModels.Count == 0),
                undated, duplicateCount)
            {
                ReadableSources = readableSources,
                UnavailableSources = unavailableSources,
                SourceStatus = !readable ? "unavailable" : sourcesComplete ? "complete" : "partial",
                NativeModelRecoveredTurns = turns.Count(turn => turn.NativeModelRecovered),
                NativeUsageRecoveredTurns = turns.Count(turn => turn.NativeUsageRecovered),
                NativeUsageLowerBoundTurns = turns.Count(turn => turn.NativeUsageRecovered),
                NativeKnownTokensAdded = turns.Sum(turn => turn.NativeKnownTokensAdded),
                NativeFilesRead = native.FilesRead,
                NativeBytesRead = native.BytesRead,
                NativeCacheHits = native.CacheHits
            },
            models, timeline, bucketMinutes)
        {
            Supplier = supplier,
            TimeZone = zone.Id,
            Provenance = Provenance(turns),
            EvidenceSources = EvidenceSources(turns)
        };
        if (codexLedger is not null)
            overview = await WithCodexOverlapAsync(overview, projectedTurns, codexLedger, sourcesComplete, cancellationToken);
        if (InScope("claudeAgent"))
            overview = await WithClaudeOverlapAsync(overview, uniqueTurns, sourcesComplete, cancellationToken);
        return overview;
    }

    private IReadOnlyList<SourceLocation> ResolveLocations()
    {
        if (_fixture is not null)
            return [new SourceLocation("T3 夹具", _fixture.T3Home)];
        if (_sourceRoots is not null)
            return _sourceRoots.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((root, index) => new SourceLocation($"T3 Code {index + 1}", root)).ToArray();
        var configured = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
            return [new SourceLocation("T3 Code 自定义目录", configured)];
        var candidates = new[]
        {
            new SourceLocation("T3 Code", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3")),
            new SourceLocation("T3 School", Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "T3-School", "t3"))
        };
        var present = candidates.Where(location => Directory.Exists(location.Root)).ToArray();
        return present.Length > 0 ? present : [candidates[0]];
    }

    private async Task<SourceRead> ReadSourceAsync(
        SourceLocation location, CancellationToken cancellationToken, bool includeRequested = true)
    {
        if (_fixture is not null) return await ReadSourceOnceAsync(location, cancellationToken, includeRequested);
        // A changed database is read by one caller at a time: the next one finds what the first just read.
        await _sourceGate.WaitAsync(cancellationToken);
        try { return await ReadSourceOnceAsync(location, cancellationToken, includeRequested); }
        finally { _sourceGate.Release(); }
    }

    private async Task<SourceRead> ReadSourceOnceAsync(
        SourceLocation location, CancellationToken cancellationToken, bool includeRequested)
    {
        var userdata = Path.Combine(location.Root, "userdata");
        var versionPath = Path.Combine(userdata, "desktop-last-started-version");
        var settingsPath = Path.Combine(userdata, "settings.json");
        var databasePath = Path.Combine(userdata, "statev2.sqlite");
        // The signature is captured before the database is read so a write
        // between the two steps cannot be adopted by the saved snapshot. A
        // fixture always reads the database.
        SqliteFileSignature? signature = null;
        TurnBook? book = null;
        SmallFileState? versionState = null;
        SmallFileState? settingsState = null;
        if (_fixture is null)
        {
            signature = SqliteFileSignature.Capture(databasePath);
            versionState = SmallFileState.Capture(versionPath);
            settingsState = SmallFileState.Capture(settingsPath);
            if (signature is not null
                && TryReuseSnapshot(location.Root, signature, versionState, settingsState, includeRequested) is { } reused)
            {
                Interlocked.Increment(ref _skippedReads);
                return reused;
            }
            if (await TryFollowSourceAsync(location, databasePath, signature, versionState, settingsState,
                    includeRequested, cancellationToken) is { } followed)
                return followed;
            // A page that once needed the requested models would otherwise force a full read every time.
            includeRequested |= UsableBook(location.Root, versionState, settingsState, false)?.Result.IncludesRequestedModels == true;
        }
        var result = new SourceRead(location) { IncludesRequestedModels = includeRequested };
        try
        {
            _fixture?.RequireSourcePath(userdata);
            try
            {
                if (File.Exists(versionPath))
                    result.Version = (await File.ReadAllTextAsync(_fixture?.RequireSourcePath(versionPath) ?? versionPath, cancellationToken)).Trim();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                result.Error = "T3 版本信息无法读取。";
            }
            if (File.Exists(settingsPath))
            {
                try
                {
                    using var settings = JsonDocument.Parse(
                        await File.ReadAllTextAsync(_fixture?.RequireSourcePath(settingsPath) ?? settingsPath, cancellationToken));
                    if (settings.RootElement.ValueKind != JsonValueKind.Object)
                        throw new JsonException("Expected a T3 settings object.");
                    if (settings.RootElement.TryGetProperty("providerInstances", out var instances)
                        && instances.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var instance in instances.EnumerateObject())
                        {
                            var driver = String(instance.Value, "driver");
                            if (driver is null) continue;
                            var enabled = !instance.Value.TryGetProperty("enabled", out var value)
                                          || value.ValueKind != JsonValueKind.False;
                            result.Instances.Add(new T3CodeInstance(instance.Name, driver, enabled));
                            var config = instance.Value.TryGetProperty("config", out var rawConfig)
                                ? rawConfig : default;
                            result.NativeRoots[instance.Name] = _fixture is null
                                ? NativeRoots(driver, config)
                                : FixtureNativeRoots(driver, instance.Value);
                        }
                    }
                }
                catch (Exception exception) when (exception is JsonException or IOException
                                                      or UnauthorizedAccessException)
                {
                    result.Error = "T3 实例配置无法读取；历史提供方与模型仍取自已记录的轮次。";
                }
            }
            _fixture?.RequireProjectionPath(databasePath);
            // ReadOnly cannot create an empty database when T3 is absent or a path changes.
            _ = File.GetAttributes(databasePath);
            Interlocked.Increment(ref _databaseReads);
            using var measurement = Metrics?.Measure("t3.turns.read");
            await using var connection = await OpenSourceAsync(databasePath, cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: true);
            // The turns and the position in T3's log come from the same database snapshot.
            var position = _fixture is null && result.Error is null
                ? await ReadLogPositionAsync(connection, transaction, cancellationToken) : null;
            var expected = position is { } reached
                && UsableBook(location.Root, versionState, settingsState, includeRequested) is { } prior
                ? await FollowAsync(connection, transaction, prior, reached, true, cancellationToken) : null;
            var configured = result.Instances.ToArray();
            var held = await ReadTurnsAsync(connection, transaction, result, position is not null, null, null, cancellationToken);
            if (held is not null) result.Turns.AddRange(held.OrderBy(turn => turn.RowId).Select(turn => turn.Turn));
            var deletedThreads = held is null ? null : await ReadDeletedThreadsAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            Complete(result);
            // Unless T3 has just saved its settings, the log is what was wrong.
            if (expected is not null && !SameSource(expected.Result, result)
                && versionState == SmallFileState.Capture(versionPath) && settingsState == SmallFileState.Capture(settingsPath)) _followDisabled = true;
            if (position is { } at && held is not null && versionState is { } versionFile && settingsState is { } settingsFile)
                book = new TurnBook
                {
                    Position = at, VersionFile = versionFile, SettingsFile = settingsFile, ConfiguredInstances = configured,
                    Turns = held.ToDictionary(turn => turn.Id, StringComparer.Ordinal), DeletedThreads = deletedThreads!,
                    Result = result, FullReadAt = MonotonicMilliseconds(), PurgeCheckedAt = MonotonicMilliseconds()
                };
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            result.State = "missing";
            result.Error = "未找到 T3 Code 本地数据。";
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            result.State = "unsupported_schema";
            result.Error = "此 T3 数据库未提供当前支持的轮次用量投影。";
        }
        catch (Exception exception) when (exception is SqliteException or IOException
                                              or UnauthorizedAccessException)
        {
            result.State = "unreadable";
            result.Error = "T3 本地数据无法读取；请检查文件占用或当前用户的访问权限。";
        }
        if (!result.Readable) result.Turns.Clear();
        if (_fixture is null)
        {
            lock (_snapshotGate)
            {
                var follows = book is not null && result.Readable && result.Error is null && !_followDisabled;
                if (follows) _books[location.Root] = book!;
                else _books.Remove(location.Root);
                if (result.Readable && !follows) _readInFull.Add(location.Root);
                else _readInFull.Remove(location.Root);
            }
            if (result.Readable && result.Error is null)
                RememberSnapshot(location.Root, signature, versionState, settingsState, result);
        }
        return result;
    }

    // Known limitation: replacing the database in place with another file that
    // has the same header and length while T3 is stopped, or rewriting its data
    // pages outside SQLite, is invisible to the signature; the five-minute
    // lifetime forces a real read at least that often. The result is only the
    // in-memory display projection and is never written to any ledger.
    // Callers only read the returned SourceRead, so the saved instance is
    // handed back as is.
    private SourceRead? TryReuseSnapshot(string root, SqliteFileSignature signature,
        SmallFileState? versionFile, SmallFileState? settingsFile, bool includeRequested)
    {
        if (versionFile is not { } versionState || settingsFile is not { } settingsState) return null;
        var now = MonotonicMilliseconds();
        lock (_snapshotGate)
        {
            if (!_snapshots.TryGetValue(root, out var saved)
                || (includeRequested && !saved.Result.IncludesRequestedModels)
                || !saved.Signature.Equals(signature)
                || saved.VersionFile != versionState
                || saved.SettingsFile != settingsState)
                return null;
            var age = now - saved.RecordedAtMilliseconds;
            // A monotonic reading that moved backwards counts as fully expired.
            if (age < 0 || age >= SnapshotLifetimeMilliseconds) return null;
            return saved.Result;
        }
    }

    private void RememberSnapshot(string root, SqliteFileSignature? signature,
        SmallFileState? versionFile, SmallFileState? settingsFile, SourceRead result)
    {
        lock (_snapshotGate)
        {
            if (signature is null || versionFile is not { } versionState
                || settingsFile is not { } settingsState)
            {
                _snapshots.Remove(root);
                return;
            }
            _snapshots[root] = new SourceSnapshot(signature, versionState, settingsState,
                result, MonotonicMilliseconds());
        }
    }

    private static Turn MergeNativeTurn(IEnumerable<Turn> group)
    {
        var best = group.OrderByDescending(turn => turn.Usage.Status switch
            { "complete" => 2, "partial" => 1, _ => 0 })
            .ThenByDescending(turn => turn.At).First();
        return best with
        {
            // The earliest start across copies; the Overview flow clamps a stale one to two hours.
            StartedAt = group.Min(turn => turn.StartedAt),
            ObservedModels = group.SelectMany(turn => turn.ObservedModels)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            RequestedModels = group.SelectMany(turn => turn.RequestedModels)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            NativeRoots = group.SelectMany(turn => turn.NativeRoots)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            ModelEvidenceSources = group.SelectMany(turn => turn.ModelEvidenceSources)
                .Distinct(StringComparer.Ordinal).ToArray()
        };
    }

    private IReadOnlyList<string> FixtureNativeRoots(string driver, JsonElement instance)
    {
        if (driver is not ("claudeAgent" or "codex")) return [];
        var (home, _, _) = _fixture!.ResolveProviderHome(instance, driver);
        if (home is null) return [];
        return driver == "codex"
            ? [Path.Combine(home, "sessions"), Path.Combine(home, "archived_sessions")]
            : [Path.Combine(home, "projects")];
    }

    internal static IReadOnlyList<string> NativeRoots(
        string driver,
        JsonElement config,
        WslLocalHomeResolver? wslResolver = null)
    {
        if (driver is not ("claudeAgent" or "codex")) return [];
        var home = String(config, "homePath");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable(driver == "codex" ? "CODEX_HOME" : "CLAUDE_CONFIG_DIR");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                driver == "codex" ? ".codex" : ".claude");
        else if (home == "~" || home.StartsWith("~/", StringComparison.Ordinal)
                              || home.StartsWith("~\\", StringComparison.Ordinal))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                home.Length == 1 ? "" : home[2..]);
        try
        {
            if ((wslResolver ?? WslLocalHomeResolver.Shared).TryNormalizeVerifiedLocalPath(home, out var wslHome))
            {
                return driver == "codex"
                    ? [WslLocalHomeResolver.CombinePath(wslHome, "sessions"), WslLocalHomeResolver.CombinePath(wslHome, "archived_sessions")]
                    : [WslLocalHomeResolver.CombinePath(wslHome, "projects")];
            }

            if (!Path.IsPathFullyQualified(home)
                || home.StartsWith("\\\\", StringComparison.Ordinal)
                || home.StartsWith("//", StringComparison.Ordinal)) return [];
            home = Path.GetFullPath(home);
            return driver == "codex"
                ? [Path.Combine(home, "sessions"), Path.Combine(home, "archived_sessions")]
                : [Path.Combine(home, "projects")];
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException) { return []; }
    }

    private static Turn ApplyNativeEvidence(Turn turn, T3NativeEvidence evidence)
    {
        var modelRecovered = turn.ObservedModels.Count == 0 && evidence.Models.Count > 0;
        var usageRecovered = (turn.Usage.Input is null && evidence.Usage.Input is not null)
                             || (turn.Usage.Output is null && evidence.Usage.Output is not null);
        if (!modelRecovered && !usageRecovered) return turn;
        var usage = usageRecovered ? turn.Usage with
        {
            Input = turn.Usage.Input ?? evidence.Usage.Input,
            Output = turn.Usage.Output ?? evidence.Usage.Output,
            Cached = turn.Usage.Cached ?? evidence.Usage.Cached,
            Created = turn.Usage.Created ?? evidence.Usage.Created,
            Reasoning = turn.Usage.Reasoning ?? evidence.Usage.Reasoning,
            Status = "partial"
        } : turn.Usage;
        return turn with
        {
            Usage = usage,
            ObservedModels = modelRecovered ? evidence.Models : turn.ObservedModels,
            NativeModelRecovered = modelRecovered,
            NativeUsageRecovered = usageRecovered,
            NativeKnownTokensAdded = (usage.Input ?? 0) + (usage.Output ?? 0)
                                    - (turn.Usage.Input ?? 0) - (turn.Usage.Output ?? 0),
            NativeEvidenceSource = evidence.Source,
            ModelEvidenceSources = modelRecovered
                ? ["claude_native_assistant_response_model"] : turn.ModelEvidenceSources
        };
    }

    private static string Provenance(IEnumerable<Turn> turns) => turns.Any(turn =>
        turn.NativeModelRecovered || turn.NativeUsageRecovered)
        ? "t3_projection_with_native_evidence" : "t3_local_projection";

    private static IReadOnlyList<string> EvidenceSources(IEnumerable<Turn> turns) =>
        turns.Select(turn => turn.NativeEvidenceSource).OfType<string>()
            .Prepend("t3_local_projection").Distinct(StringComparer.Ordinal).ToArray();

    // Keep the background lookup predicate identical to the actual model
    // evidence parser, including blank entries and malformed usage payloads.
    internal static bool UsageHasModel(string? json) => ParseUsage(json).Models.Count != 0;

    private static Usage ParseUsage(string? json)
    {
        if (json is null) return Usage.Unavailable;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Usage.Unavailable;
            var models = root.TryGetProperty("models", out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()!).Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
                : [];
            if (String(root, "usageScope") != "main_agent"
                || String(root, "usageStatus") == "unavailable")
                return Usage.Unavailable with { Models = models };
            // Claude's otherUsage is a broader SDK-ledger delta minus this
            // main-agent usage; it is not another component of these counters.
            var input = Counter(root, "inputTokens");
            var output = Counter(root, "outputTokens");
            var cached = Counter(root, "cachedInputTokens");
            var created = Counter(root, "cacheCreationTokens");
            var reasoning = Counter(root, "reasoningTokens");
            var any = input is not null || output is not null || cached is not null
                      || created is not null || reasoning is not null;
            var complete = String(root, "usageStatus") == "complete" && input is not null && output is not null;
            return new Usage(input, cached, created, output, reasoning,
                complete ? "complete" : any ? "partial" : "unavailable", models);
        }
        catch (JsonException)
        {
            return Usage.Unavailable;
        }
    }

    private static T3CodeUsageTotals Aggregate(IReadOnlyCollection<Turn> turns, bool sourcesComplete)
    {
        long? Sum(Func<Usage, long?> select)
        {
            var known = turns.Select(turn => select(turn.Usage)).Where(value => value.HasValue).ToArray();
            return known.Length == 0 ? turns.Count == 0 && sourcesComplete ? 0 : null
                : known.Sum(value => value!.Value);
        }
        var input = Sum(usage => usage.Input);
        var output = Sum(usage => usage.Output);
        var status = turns.Count == 0 ? sourcesComplete ? "complete" : "unavailable"
            : turns.All(turn => turn.Usage.Status == "complete") ? "complete"
            : turns.All(turn => turn.Usage.Status == "unavailable") ? "unavailable" : "partial";
        if (!sourcesComplete && status == "complete") status = "partial";
        return new T3CodeUsageTotals(turns.Count, input, Sum(usage => usage.Cached),
            Sum(usage => usage.Created), output, Sum(usage => usage.Reasoning),
            input is null && output is null ? null : (input ?? 0) + (output ?? 0), status,
            turns.Select(turn => turn.At).Max());
    }

    private static string ModelStatus(IReadOnlyCollection<string> models) =>
        models.Count == 1 ? "observed" : models.Count > 1 ? "mixed" : "unknown";

    private static IReadOnlyList<T3CodeTimelinePoint> BuildTimeline(
        IReadOnlyCollection<Turn> turns, int bucketMinutes, bool sourcesComplete, TimeZoneInfo zone) =>
        turns.GroupBy(turn => AnalyticsCalendar.Start(turn.At!.Value, zone, bucketMinutes == 60 ? "hour" : "day"))
            .OrderBy(group => group.Key)
            .Select(group =>
            {
                var aggregate = Aggregate(group.ToArray(), sourcesComplete);
                return new T3CodeTimelinePoint(group.Key, aggregate.Turns,
                    aggregate.TotalTokens, aggregate.TokenStatus)
                {
                    EndsAt = AnalyticsCalendar.End(group.Key, zone, bucketMinutes == 60 ? "hour" : "day")
                };
            }).ToArray();

    private static long? Counter(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static string? String(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : null;

    private static string? ReadString(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetValue(index) as string;

    private static DateTimeOffset? Time(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;

    private sealed record SourceLocation(string Name, string Root);
    private readonly record struct SmallFileState(bool Exists, long Length, DateTime LastWriteTimeUtc)
    {
        public static SmallFileState? Capture(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists
                    ? new SmallFileState(true, info.Length, info.LastWriteTimeUtc)
                    : new SmallFileState(false, 0, default);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private sealed record SourceSnapshot(
        SqliteFileSignature Signature, SmallFileState VersionFile, SmallFileState SettingsFile,
        SourceRead Result, long RecordedAtMilliseconds);
    private sealed class SourceRead(SourceLocation location)
    {
        public SourceLocation Location { get; } = location;
        public bool IncludesRequestedModels { get; init; }
        public string State { get; set; } = "missing";
        public string? Version { get; set; }
        public bool Readable { get; set; }
        public string? Error { get; set; }
        public List<Turn> Turns { get; } = [];
        public List<T3CodeInstance> Instances { get; } = [];
        public Dictionary<string, IReadOnlyList<string>> NativeRoots { get; } = new(StringComparer.Ordinal);
    }

    private sealed record Turn(string Identity, string Provider, string? InstanceId,
        DateTimeOffset? At, IReadOnlyList<string> ObservedModels,
        IReadOnlyList<string> RequestedModels, Usage Usage)
    {
        public DateTimeOffset? StartedAt { get; init; }
        public string? NativeSessionId { get; init; }
        public string? NativeTurnId { get; init; }
        public IReadOnlyList<string> NativeRoots { get; init; } = [];
        public bool NativeModelRecovered { get; init; }
        public bool NativeUsageRecovered { get; init; }
        public long NativeKnownTokensAdded { get; init; }
        public string? NativeEvidenceSource { get; init; }
        public IReadOnlyList<string> ModelEvidenceSources { get; init; } = [];
    }

    private sealed record Usage(long? Input, long? Cached, long? Created,
        long? Output, long? Reasoning, string Status, IReadOnlyList<string> Models)
    {
        public static Usage Unavailable { get; } = new(null, null, null, null, null, "unavailable", []);
    }
}
