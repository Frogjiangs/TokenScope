using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Harnesses.Collectors;

public sealed class CursorUsageCollectorOptions
{
    public string? DatabasePathOverride { get; init; }
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxRowsPerBatch { get; init; } = 512;
    public int MaxBatchesPerCollect { get; init; } = 8;
}

public sealed class CursorUsageCollector : IHarnessCollector
{
    private const string UnsupportedSchema = "unsupported_schema";
    private const string Windows = HarnessPlatformEnvs.Windows;
    private const int MaxPendingBubbles = 64;

    // A BLOB may contain UTF-8 JSON. CAST avoids depending on SQLite's legacy BLOB
    // interpretation. Guard malformed rows before applying any JSON path functions.
    private const string AnchorSampleSql = """
        SELECT count(*), count(CASE WHEN json_valid(payload) THEN
            CASE WHEN json_type(payload, '$.tokenCount') IS NOT NULL
                   OR json_type(payload, '$.usageData') IS NOT NULL
                   OR json_type(payload, '$.modelConfig') IS NOT NULL
                   OR json_type(payload, '$.modelInfo') IS NOT NULL
                   OR json_type(payload, '$.type') IS NOT NULL
                   OR json_type(payload, '$.createdAt') IS NOT NULL
                   OR json_type(payload, '$.timestamp') IS NOT NULL THEN 1 END
            END)
        FROM (
            SELECT CAST(value AS TEXT) AS payload FROM cursorDiskKV
            WHERE key LIKE 'bubbleId:%' ORDER BY rowid LIMIT 16
        );
        """;

    // Keep all payloads, arrays and objects in SQLite, even if a normally scalar
    // field changes shape. JSON booleans also map to SQLite integers, so check
    // the JSON type before extracting token counts.
    private const string BubbleProjectionSql = """
        SELECT id, CASE WHEN length(key) <= 1024 THEN key END,
               CASE json_type(doc, '$.tokenCount.inputTokens') WHEN 'integer' THEN json_extract(doc, '$.tokenCount.inputTokens') END,
               CASE json_type(doc, '$.tokenCount.outputTokens') WHEN 'integer' THEN json_extract(doc, '$.tokenCount.outputTokens') END,
               CASE json_type(doc, '$.tokenCount.cacheReadTokens') WHEN 'integer' THEN json_extract(doc, '$.tokenCount.cacheReadTokens') END,
               CASE json_type(doc, '$.tokenCount.cacheWriteTokens') WHEN 'integer' THEN json_extract(doc, '$.tokenCount.cacheWriteTokens') END,
               CASE json_type(doc, '$.usageData.inputTokens') WHEN 'integer' THEN json_extract(doc, '$.usageData.inputTokens') END,
               CASE json_type(doc, '$.usageData.outputTokens') WHEN 'integer' THEN json_extract(doc, '$.usageData.outputTokens') END,
               CASE json_type(doc, '$.usageData.cacheReadTokens') WHEN 'integer' THEN json_extract(doc, '$.usageData.cacheReadTokens') END,
               CASE json_type(doc, '$.usageData.cacheWriteTokens') WHEN 'integer' THEN json_extract(doc, '$.usageData.cacheWriteTokens') END,
               CASE WHEN json_type(doc, '$.modelConfig.modelName') = 'text'
                     AND length(json_extract(doc, '$.modelConfig.modelName')) <= 512 THEN json_extract(doc, '$.modelConfig.modelName') END,
               CASE WHEN json_type(doc, '$.modelInfo.modelName') = 'text'
                     AND length(json_extract(doc, '$.modelInfo.modelName')) <= 512 THEN json_extract(doc, '$.modelInfo.modelName') END,
               CASE WHEN json_type(doc, '$.providerName') = 'text'
                     AND length(json_extract(doc, '$.providerName')) <= 512 THEN json_extract(doc, '$.providerName') END,
               CASE WHEN json_type(doc, '$.createdAt') IN ('text','integer','real')
                     AND length(json_extract(doc, '$.createdAt')) <= 64 THEN json_extract(doc, '$.createdAt') END,
               CASE WHEN json_type(doc, '$.timestamp') IN ('text','integer','real')
                     AND length(json_extract(doc, '$.timestamp')) <= 64 THEN json_extract(doc, '$.timestamp') END,
               doc IS NOT NULL,
               CASE json_type(doc, '$.type') WHEN 'integer' THEN json_extract(doc, '$.type') END,
               CASE WHEN coalesce(json_type(doc, '$.createdAt'), 'null') = 'null'
                      AND coalesce(json_type(doc, '$.timestamp'), 'null') = 'null' THEN 0 ELSE 1 END,
               CASE WHEN coalesce(json_type(doc, '$.tokenCount.inputTokens'), 'null') NOT IN ('integer','null')
                      OR coalesce(json_type(doc, '$.tokenCount.outputTokens'), 'null') NOT IN ('integer','null')
                      OR coalesce(json_type(doc, '$.usageData.inputTokens'), 'null') NOT IN ('integer','null')
                      OR coalesce(json_type(doc, '$.usageData.outputTokens'), 'null') NOT IN ('integer','null') THEN 1 ELSE 0 END
        FROM bubbles ORDER BY id;
        """;

    private const string IncrementalBubbleQuerySql = """
        WITH bubbles AS (
            SELECT rowid AS id, key,
                   CASE WHEN json_valid(CAST(value AS TEXT)) THEN CAST(value AS TEXT) END AS doc
            FROM cursorDiskKV
            WHERE rowid > $lastRowid AND key LIKE 'bubbleId:%'
            ORDER BY rowid LIMIT $limit
        )
        """ + "\n" + BubbleProjectionSql;

    private const string PendingBubbleQuerySql = """
        WITH bubbles AS (
            SELECT rowid AS id, key,
                   CASE WHEN json_valid(CAST(value AS TEXT)) THEN CAST(value AS TEXT) END AS doc
            FROM cursorDiskKV
            WHERE rowid IN (SELECT value FROM json_each($pending)) AND key LIKE 'bubbleId:%'
        )
        """ + "\n" + BubbleProjectionSql;

    private readonly CursorUsageCollectorOptions _options;
    private readonly WrapperCheckpoints _checkpoints;
    private string? _databasePath;
    private SqliteFileSignature? _lastValidSignature;
    private SqliteFileSignature? _lastUnsupportedSignature;

    public CursorUsageCollector(CursorUsageCollectorOptions? options = null)
    {
        _options = options ?? new CursorUsageCollectorOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.MaxRowsPerBatch, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.MaxBatchesPerCollect, 0);
        _checkpoints = new(HarnessId, _options.CheckpointFlushInterval);
    }

    public string HarnessId => HarnessIds.Cursor;
    public string DisplayName => "Cursor";
    public HarnessSourceTier SourceTier => HarnessSourceTier.WrapperHarnessTurn;
    public bool SupportsWsl => true;
    internal long SqliteOpenCount { get; private set; }
    internal long SkippedRows { get; private set; }
    internal Func<string, bool>? WslDirectoryExistsOverride { get; set; }
    internal sealed record CursorWslProbeCandidate(string DistroName, string CursorDirectoryPath);

    internal string? ResolveWindowsDatabasePath(HarnessDiscoveryContext context)
    {
        if (!string.IsNullOrWhiteSpace(_options.DatabasePathOverride))
            return WrapperPaths.Local(_options.DatabasePathOverride);
        var roaming = WrapperPaths.Local(context.RoamingAppDataDirectory);
        return roaming is null ? null : Path.Combine(roaming, "Cursor", "User", "globalStorage", "state.vscdb");
    }

    internal static IReadOnlyList<CursorWslProbeCandidate> BuildWslProbeCandidates(HarnessDiscoveryContext context) =>
        WrapperPaths.Homes(context).Select(home => new CursorWslProbeCandidate(home.DistroName,
            WslLocalHomeResolver.CombineHomePath(home.HomePath, ".cursor"))).ToArray();

    public ValueTask<HarnessProbeResult> ProbeAsync(HarnessDiscoveryContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValueTask<HarnessProbeResult> Local(HarnessInstallState state, string? path = null,
            DateTimeOffset? modified = null, string? error = null) =>
            new(new HarnessProbeResult(HarnessId, Windows, state, HarnessDiscoveryKind.LocalProbe, Windows,
                null, path is null ? null : HarnessFingerprints.HashLocator(path), context.NowUtc, modified, error));

        if (context.DisabledHarnesses.Contains(HarnessId)) return Local(HarnessInstallState.Disabled);
        if (ResolveWindowsDatabasePath(context) is { } path)
        {
            try
            {
                var file = new FileInfo(path);
                if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                {
                    DateTimeOffset modified = file.LastWriteTimeUtc;
                    return Local(context.NowUtc - modified <= TimeSpan.FromMinutes(10)
                        ? HarnessInstallState.Active : HarnessInstallState.InstalledIdle, path, modified);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Local(HarnessInstallState.Unavailable, path, error: WrapperPaths.Error(ex));
            }
        }

        foreach (var candidate in BuildWslProbeCandidates(context))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exists = WslDirectoryExistsOverride?.Invoke(candidate.CursorDirectoryPath)
                ?? (OperatingSystem.IsWindows() && Directory.Exists(candidate.CursorDirectoryPath));
            if (!exists) continue;
            return ValueTask.FromResult(new HarnessProbeResult(HarnessId, $"wsl:{candidate.DistroName}",
                HarnessInstallState.InstalledIdle, HarnessDiscoveryKind.WslProbe, HarnessPlatformEnvs.Wsl,
                candidate.DistroName, HarnessFingerprints.HashLocator(candidate.CursorDirectoryPath),
                context.NowUtc, MetadataJson: """{"collector":"probe_only"}"""));
        }
        return Local(HarnessInstallState.NotInstalled);
    }

    public async Task<HarnessCollectResult> CollectOnceAsync(HarnessCollectContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Cursor Remote records usage in the host's database.
        if (context.Probe.InstallState is not (HarnessInstallState.Active or HarnessInstallState.InstalledIdle)
            || context.Probe.InstanceSlot != Windows || context.Probe.PlatformEnv != Windows
            || context.Probe.DiscoveryKind == HarnessDiscoveryKind.WslProbe
            || ResolveWindowsDatabasePath(context.Discovery) is not { } path)
            return _checkpoints.Empty(context);

        try
        {
            return await CollectWindowsAsync(context, path, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException) { return _checkpoints.Empty(context, "sqlite_read_failed"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or OverflowException or InvalidCastException or ArgumentOutOfRangeException)
        {
            return _checkpoints.Empty(context, WrapperPaths.Error(ex));
        }
    }

    private async Task<HarnessCollectResult> CollectWindowsAsync(HarnessCollectContext context, string path,
        CancellationToken token)
    {
        if (!string.Equals(_databasePath, path, StringComparison.OrdinalIgnoreCase))
        {
            _databasePath = path;
            _lastValidSignature = _lastUnsupportedSignature = null;
        }

        var file = new FileInfo(path);
        if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return _checkpoints.Empty(context);

        var signature = SqliteFileSignature.Capture(path);
        if (signature is null) return _checkpoints.Empty(context, "signature_unstable");
        // Discovery requests a full scan after an unavailable result. That alone
        // cannot repair a schema, so even that retry must wait for new evidence.
        if (signature == _lastUnsupportedSignature) return _checkpoints.Empty(context, UnsupportedSchema);
        if (!context.FullScan && signature == _lastValidSignature)
            return await _checkpoints.FinishAsync(context, [], null, null, token).ConfigureAwait(false);

        var events = new List<HarnessUsageEvent>();
        HarnessCheckpoint? next = null;
        var more = false;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();

        using (var connection = new SqliteConnection(connectionString))
        {
            SqliteOpenCount++;
            connection.Open();
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA query_only = ON;";
                pragma.ExecuteNonQuery();
            }
            using var transaction = connection.BeginTransaction(deferred: true);
            var schema = VerifySchema(connection, transaction);
            if (schema == Schema.Unsupported)
            {
                _lastUnsupportedSignature = signature;
                _lastValidSignature = null;
                return _checkpoints.Empty(context, UnsupportedSchema);
            }

            if (schema == Schema.Valid)
            {
                var checkpoint = await _checkpoints.LoadAsync(context.Store, path, token).ConfigureAwait(false);
                // Legacy rowid-only checkpoints skipped in-place finalizations. Rebuild once
                // through the normal paged scan. Even an empty pending set has a versioned identity.
                if (checkpoint is not null && string.IsNullOrWhiteSpace(checkpoint.FileIdentity))
                    checkpoint = null;
                var previous = ParseCursor(checkpoint?.CursorToken);
                var previousPending = ParsePending(checkpoint?.FileIdentity);
                var savedPendingToken = SerializePending(previousPending);
                var rowId = previous;
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SELECT coalesce(max(rowid), 0) FROM cursorDiskKV;";
                if (command.ExecuteScalar() is long max && max < previous)
                {
                    rowId = 0;
                    previousPending.Clear();
                }
                else
                {
                    previousPending.RemoveAll(item => item.RowId > rowId);
                }

                var locator = HarnessFingerprints.HashLocator(path);
                var nextPending = new Dictionary<long, PendingBubble>();
                if (previousPending.Count > 0)
                {
                    var priorByRowId = previousPending.ToDictionary(static item => item.RowId);
                    using var pendingCommand = connection.CreateCommand();
                    pendingCommand.Transaction = transaction;
                    pendingCommand.CommandText = PendingBubbleQuerySql;
                    pendingCommand.Parameters.AddWithValue(
                        "$pending",
                        JsonSerializer.Serialize(previousPending.Select(static item => item.RowId)));
                    using var pendingReader = pendingCommand.ExecuteReader();
                    while (pendingReader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        var pendingRowId = pendingReader.GetInt64(0);
                        if (!priorByRowId.TryGetValue(pendingRowId, out var prior)) continue;
                        var parsed = ReadBubble(pendingReader, pendingRowId, locator, context.NowUtc);
                        var sameBubble = parsed.KeyHash is not null
                            && string.Equals(parsed.KeyHash, prior.KeyHash, StringComparison.Ordinal);
                        var effectivePriorState = sameBubble ? prior.State : PendingState.Zero;

                        if (parsed.Usage is { } usage)
                        {
                            if (effectivePriorState == PendingState.Zero || usage.Exactness == HarnessExactness.Exact)
                                events.Add(usage);
                            if (parsed.Pending is { } nextState && parsed.KeyHash is not null)
                                nextPending[pendingRowId] = new(pendingRowId, nextState, parsed.KeyHash);
                        }
                        else if (parsed.Pending is { } nextState && parsed.KeyHash is not null)
                        {
                            var state = effectivePriorState == PendingState.Partial ? PendingState.Partial : nextState;
                            nextPending[pendingRowId] = new(pendingRowId, state, parsed.KeyHash);
                        }
                    }
                }

                command.CommandText = IncrementalBubbleQuerySql;
                var cursor = command.Parameters.Add("$lastRowid", SqliteType.Integer);
                command.Parameters.AddWithValue("$limit", _options.MaxRowsPerBatch);
                for (var batch = 0; batch < _options.MaxBatchesPerCollect; batch++)
                {
                    token.ThrowIfCancellationRequested();
                    cursor.Value = rowId;
                    var count = 0;
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            token.ThrowIfCancellationRequested();
                            rowId = reader.GetInt64(0);
                            count++;
                            var parsed = ReadBubble(reader, rowId, locator, context.NowUtc);
                            if (parsed.KeyHash is { } keyHash) RemovePendingByKeyHash(nextPending, keyHash);
                            if (parsed.Usage is { } usage)
                            {
                                events.Add(usage);
                                if (parsed.Pending is { } nextState && parsed.KeyHash is not null)
                                    nextPending[rowId] = new(rowId, nextState, parsed.KeyHash);
                            }
                            else
                            {
                                SkippedRows++;
                                if (parsed.Pending is { } nextState && parsed.KeyHash is not null)
                                    nextPending[rowId] = new(rowId, nextState, parsed.KeyHash);
                            }
                        }
                    }
                    if (count < _options.MaxRowsPerBatch) break;
                    if (batch == _options.MaxBatchesPerCollect - 1)
                    {
                        // Distinguish a full final page from a real backlog.
                        command.CommandText = "SELECT 1 FROM cursorDiskKV WHERE rowid > $lastRowid AND key LIKE 'bubbleId:%' LIMIT 1;";
                        command.Parameters.RemoveAt("$limit");
                        cursor.Value = rowId;
                        more = command.ExecuteScalar() is not null;
                    }
                }

                var nextPendingToken = SerializePending(BoundPending(nextPending.Values));
                var pendingChanged = !string.Equals(savedPendingToken, nextPendingToken, StringComparison.Ordinal);
                if (rowId != previous || events.Count > 0 || pendingChanged)
                {
                    next = new(HarnessId, path, 0, file.Length, file.LastWriteTimeUtc, nextPendingToken,
                        FormattableString.Invariant($"rowid:{rowId}"), (checkpoint?.RecordsSeen ?? 0) + events.Count,
                        !more, context.NowUtc);
                }
            }
            transaction.Commit();
        }

        // Publish usage first. If the store fails, the same source signature must
        // remain eligible for retry, with its original rowid.
        var result = await WrapperCheckpoints.WriteAsync(context.Store, events, token).ConfigureAwait(false);
        if (next is not null) _checkpoints.Stage(context, next);
        _lastUnsupportedSignature = null;
        _lastValidSignature = more ? null : signature;
        return await _checkpoints.FinishAsync(context, events, result, null, token).ConfigureAwait(false);
    }

    private enum Schema { Unsupported, Empty, Valid }

    private static Schema VerifySchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        try
        {
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'cursorDiskKV';";
            if (command.ExecuteScalar() is null) return Schema.Unsupported;
            command.CommandText = "PRAGMA table_info(cursorDiskKV);";
            var key = false;
            var value = false;
            using (var columns = command.ExecuteReader())
            {
                while (columns.Read())
                {
                    var name = columns.GetString(1);
                    if (name.Equals("rowid", StringComparison.OrdinalIgnoreCase)) return Schema.Unsupported;
                    key |= name.Equals("key", StringComparison.OrdinalIgnoreCase);
                    value |= name.Equals("value", StringComparison.OrdinalIgnoreCase);
                }
            }
            if (!key || !value) return Schema.Unsupported;

            command.CommandText = "SELECT rowid FROM cursorDiskKV LIMIT 1;";
            _ = command.ExecuteScalar();
            command.CommandText = "SELECT json_valid('{}');";
            if (command.ExecuteScalar() is not 1L) return Schema.Unsupported;
            command.CommandText = AnchorSampleSql;
            using var sample = command.ExecuteReader();
            if (!sample.Read()) return Schema.Unsupported;
            if (sample.GetInt64(0) == 0) return Schema.Empty;
            return sample.GetInt64(1) > 0 ? Schema.Valid : Schema.Unsupported;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1)
        {
            // A missing rowid/JSON function is a schema incompatibility. A busy
            // or inaccessible database must be retried, never negatively cached.
            return Schema.Unsupported;
        }
    }

    private enum PendingState { Zero = 0, Partial = 1 }

    private readonly record struct PendingBubble(long RowId, PendingState State, string KeyHash);

    private readonly record struct BubbleRead(HarnessUsageEvent? Usage, PendingState? Pending, string? KeyHash);

    private sealed record PendingStateEntry(long r, int s, string k);

    private sealed record PendingStatePayload(int v, PendingStateEntry[] p);

    private readonly record struct Counts(long? Input, long? Output, long? Read, long? Write)
    {
        public bool Exact => Input.HasValue && Output.HasValue && Read.HasValue && Write.HasValue;
        public bool IsZero => (Input ?? 0) == 0 && (Output ?? 0) == 0 && (Read ?? 0) == 0 && (Write ?? 0) == 0;
    }

    private static BubbleRead ReadBubble(SqliteDataReader row, long rowId, string locator, DateTimeOffset now)
    {
        if (row.GetValue(1) is not string key) return default;
        var parts = key.Split(':');
        if (parts.Length != 3 || parts[0] != "bubbleId"
            || string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2])) return default;
        var validJson = row.GetValue(15) is long valid && valid != 0;
        if (!validJson) return default;

        var keyHash = KeyHash(key);
        var bubbleType = row.GetValue(16) is long kind ? kind : (long?)null;
        var hasTimestampField = row.GetValue(17) is long tsPresent && tsPresent != 0;
        var hasInvalidTokenType = row.GetValue(18) is long badToken && badToken != 0;
        var timestamp = Timestamp(row.GetValue(13)) ?? Timestamp(row.GetValue(14));

        long? Number(int index) => row.GetValue(index) is long n && n >= 0 ? n : null;
        string? Text(int index) => row.GetValue(index) is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

        var primary = new Counts(Number(2), Number(3), Number(4), Number(5));
        var fallback = new Counts(Number(6), Number(7), Number(8), Number(9));
        var counts = primary.Exact ? primary
            : fallback.Input.HasValue ? fallback
            : primary.Input.HasValue || primary.Output.HasValue ? primary : fallback;
        var hasCounts = counts.Input.HasValue || counts.Output.HasValue;

        if (!timestamp.HasValue)
        {
            // Explicitly malformed timestamps are terminal; in-flight zero/assistant bubbles
            // without a timestamp yet can still finalize in place at the same rowid.
            if (hasTimestampField || hasInvalidTokenType) return default;
            if ((hasCounts && counts.IsZero) || bubbleType == 2)
                return new(null, PendingState.Zero, keyHash);
            return default;
        }

        if (!hasCounts)
        {
            if (bubbleType == 2 && !hasInvalidTokenType)
                return new(null, PendingState.Zero, keyHash);
            return default;
        }

        var tokens = HarnessTokenBreakdown.FromInclusiveInputUsage(counts.Input ?? 0, counts.Read ?? 0,
            counts.Write ?? 0, 0, counts.Output ?? 0);
        if (tokens.IsZero)
            return hasInvalidTokenType ? default : new(null, PendingState.Zero, keyHash);

        var composer = parts[1].Trim();
        var bubble = parts[2].Trim();
        var model = Text(10) ?? Text(11);
        var usage = new HarnessUsageEvent
        {
            EventKey = $"cursor:windows:{composer}:{bubble}",
            HarnessId = HarnessIds.Cursor,
            HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
            BillingProviderId = BillingProviderIds.Resolve(Text(12), model),
            BillingMode = BillingMode.ApiMetered,
            SessionId = composer,
            TurnId = bubble,
            ObservedAt = timestamp.Value,
            ModelRaw = model,
            ModelNormalized = HarnessFingerprints.NormalizeModel(model),
            FreshInputTokens = tokens.FreshInputTokens,
            CachedInputTokens = tokens.CachedInputTokens,
            CacheWrite5mTokens = tokens.CacheWrite5mTokens,
            OutputTokens = tokens.OutputTokens,
            Exactness = counts.Exact ? HarnessExactness.Exact : HarnessExactness.Partial,
            PlatformEnv = Windows,
            SourceLocatorHash = locator,
            SourcePosition = FormattableString.Invariant($"rowid:{rowId}"),
            IngestedAt = now
        };
        return new(usage, counts.Exact ? null : PendingState.Partial, keyHash);
    }

    private static string KeyHash(string key) => HarnessFingerprints.ComputeSha256Hex(key)[..16];

    private static void RemovePendingByKeyHash(Dictionary<long, PendingBubble> pending, string keyHash)
    {
        List<long>? stale = null;
        foreach (var (id, item) in pending)
        {
            if (string.Equals(item.KeyHash, keyHash, StringComparison.Ordinal))
                (stale ??= []).Add(id);
        }
        if (stale is null) return;
        foreach (var id in stale) pending.Remove(id);
    }

    private static PendingBubble[] BoundPending(IEnumerable<PendingBubble> entries) =>
        entries
            .OrderByDescending(static item => item.RowId)
            .Take(MaxPendingBubbles)
            .OrderBy(static item => item.RowId)
            .ToArray();

    private static string SerializePending(IReadOnlyCollection<PendingBubble> entries)
    {
        var items = entries.Count == 0
            ? Array.Empty<PendingStateEntry>()
            : entries.OrderBy(static item => item.RowId)
                .Select(static item => new PendingStateEntry(item.RowId, (int)item.State, item.KeyHash))
                .ToArray();
        return JsonSerializer.Serialize(new PendingStatePayload(1, items));
    }

    private static List<PendingBubble> ParsePending(string? fileIdentity)
    {
        var result = new List<PendingBubble>();
        if (string.IsNullOrWhiteSpace(fileIdentity)) return result;
        try
        {
            using var document = JsonDocument.Parse(fileIdentity);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var v) || v != 1
                || !root.TryGetProperty("p", out var items) || items.ValueKind != JsonValueKind.Array)
                return result;

            var byRowId = new Dictionary<long, PendingBubble>();
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("r", out var rProp) || rProp.ValueKind != JsonValueKind.Number
                    || !rProp.TryGetInt64(out var rowId) || rowId <= 0
                    || !item.TryGetProperty("s", out var sProp) || sProp.ValueKind != JsonValueKind.Number
                    || !sProp.TryGetInt32(out var stateRaw) || stateRaw is not (0 or 1)
                    || !item.TryGetProperty("k", out var kProp) || kProp.ValueKind != JsonValueKind.String
                    || kProp.GetString() is not { Length: > 0 } keyHash)
                    continue;
                byRowId[rowId] = new(rowId, (PendingState)stateRaw, keyHash);
            }

            result.AddRange(BoundPending(byRowId.Values));
            return result;
        }
        catch (JsonException)
        {
            return result;
        }
    }

    private static DateTimeOffset? Timestamp(object raw) => raw switch
    {
        long ms when ms is >= 0 and <= 253_402_300_799_999L => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        double ms when ms is >= 0 and <= 253_402_300_799_999L => DateTimeOffset.FromUnixTimeMilliseconds((long)ms),
        string text when DateTimeOffset.TryParseExact(text,
            text.Contains('.') ? "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK" : "yyyy-MM-dd'T'HH:mm:ssK",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var utc) => utc,
        _ => null
    };

    private static long ParseCursor(string? cursor) =>
        cursor is not null && cursor.StartsWith("rowid:", StringComparison.Ordinal)
        && long.TryParse(cursor.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var rowId)
            ? rowId : 0;

    public ValueTask DisposeAsync() => _checkpoints.DisposeAsync();
}
