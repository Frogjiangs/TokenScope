using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Harnesses.Collectors;

public sealed class OpenCodeStandaloneCollectorOptions
{
    public string? DatabasePathOverride { get; init; }
    public IReadOnlyList<string>? T3HomeOverrides { get; init; }
    public bool ReadEnvironmentOverrides { get; init; } = true;
    public Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxPendingRowIds { get; init; } = 64;
}

public sealed class OpenCodeStandaloneCollector : IHarnessCollector
{
    private sealed record Threads(SqliteFileSignature Signature, HashSet<string> Ids);
    private sealed record Database(SqliteFileSignature Signature, HashSet<string> Links, string? Error);
    private sealed record Header(long Updated, string? Parent, long LastSeq);
    // q covers all assistant rows through this sequence except the unfinished holes in p.
    private sealed record Cursor(long u, long q, bool t, long[]? p);
    private readonly OpenCodeStandaloneCollectorOptions _options;
    private readonly NativeLedgerBuffer _buffer;
    private readonly Dictionary<string, Threads> _threads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Database?> _databases = new(StringComparer.OrdinalIgnoreCase);
    private readonly NativeLedgerCache<(string Path, string Id), Cursor> _sessions = new();

    public OpenCodeStandaloneCollector(OpenCodeStandaloneCollectorOptions? options = null)
    {
        _options = options ?? new();
        _buffer = new(HarnessId, _options.CheckpointFlushInterval);
    }

    public string HarnessId => HarnessIds.OpenCode;
    public string DisplayName => "OpenCode";
    public HarnessSourceTier SourceTier => HarnessSourceTier.NativeResponseLedger;
    public bool SupportsWsl => true;
    internal long SqliteOpenCount { get; private set; }
    internal long SkippedRows { get; private set; }
    internal int CachedSessionCount => _sessions.Count;

    private IEnumerable<NativeLedgerSource> Sources(HarnessDiscoveryContext context)
    {
        if (!string.IsNullOrWhiteSpace(_options.DatabasePathOverride))
        {
            if (NativeLedgerSource.IsLocal(_options.DatabasePathOverride))
                yield return new(_options.DatabasePathOverride);
            yield break;
        }

        var data = _options.ReadEnvironmentOverrides ? Environment.GetEnvironmentVariable("OPENCODE_DATA_DIR") : null;
        if (data is not null && NativeLedgerSource.IsLocal(data))
            yield return new(data.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ? data : Path.Combine(data, "opencode.db"));
        if (context.LocalAppDataDirectory is { } app && NativeLedgerSource.IsLocal(app))
            yield return new(Path.Combine(app, "opencode", "opencode.db"));
        if (context.UserProfileDirectory is { } profile && NativeLedgerSource.IsLocal(profile))
            yield return new(Path.Combine(profile, ".local", "share", "opencode", "opencode.db"));
        foreach (var home in context.WslHomes.Where(NativeLedgerSource.ValidHome))
            yield return new(WslLocalHomeResolver.CombineHomePath(home.HomePath, ".local", "share", "opencode", "opencode.db"), home.DistroName);
    }

    private IEnumerable<string> T3Homes(HarnessDiscoveryContext context)
    {
        if (_options.T3HomeOverrides is { Count: > 0 } homes)
        {
            foreach (var home in homes) yield return home;
            yield break;
        }
        var configured = _options.ReadEnvironmentOverrides ? Environment.GetEnvironmentVariable("T3CODE_HOME") : null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            yield return configured;
            yield break;
        }
        if (context.UserProfileDirectory is { } profile) yield return Path.Combine(profile, ".t3");
        if (context.LocalAppDataDirectory is { } app) yield return Path.Combine(app, "T3-School", "t3");
    }

    public ValueTask<HarnessProbeResult> ProbeAsync(HarnessDiscoveryContext context, CancellationToken cancellationToken = default)
        => NativeLedgerSource.Probe(HarnessId, Sources(context), context, false, cancellationToken);

    public async Task<HarnessCollectResult> CollectOnceAsync(HarnessCollectContext context, CancellationToken cancellationToken = default)
    {
        if (context.Probe.InstallState is not (HarnessInstallState.Active or HarnessInstallState.InstalledIdle))
            return _buffer.Empty(context);

        var events = new List<HarnessUsageEvent>();
        var changes = new List<(string Path, Database State, HarnessCheckpoint Checkpoint, Dictionary<string, Cursor> Cursors)>();
        string? error = null;
        HashSet<string>? links = null;
        foreach (var source in Sources(context.Discovery).DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = source.Path;
            var start = events.Count;
            try
            {
                if (!File.Exists(path))
                {
                    if (_databases.ContainsKey(path)) _databases[path] = null;
                    continue;
                }

                var signature = SqliteFileSignature.Capture(path);
                if (signature is null)
                {
                    error ??= "signature_unstable";
                    continue;
                }
                links ??= ReadLinks(context.Discovery, cancellationToken);
                var reappeared = _databases.TryGetValue(path, out var previous) && previous is null;
                if (!context.FullScan && previous is not null && signature == previous.Signature && previous.Links.SetEquals(links))
                {
                    error ??= previous.Error;
                    continue;
                }

                var saved = await _buffer.LoadAsync(context.Store, path, cancellationToken).ConfigureAwait(false);
                var file = new FileInfo(path);
                var length = file.Length;
                var modified = file.LastWriteTimeUtc;
                var reset = reappeared || saved is null || length < saved.FileLength || previous?.Error is not null;
                var cursors = ReadDatabase(source, reset ? null : saved, links, events, cancellationToken);
                if (cursors is null)
                {
                    error = "unsupported_schema";
                    _databases[path] = new(signature, links, error);
                    continue;
                }

                var checkpoint = new HarnessCheckpoint(HarnessId, path, 0, length, modified, null,
                    JsonSerializer.Serialize(cursors), (saved?.RecordsSeen ?? 0) + events.Count - start, true, context.NowUtc);
                changes.Add((path, new(signature, links, null), checkpoint, cursors));
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
                or FormatException or OverflowException or InvalidCastException or ArgumentOutOfRangeException)
            {
                events.RemoveRange(start, events.Count - start);
                error ??= ex is UnauthorizedAccessException ? "access_denied" : "sqlite_read_failed";
            }
        }

        // Publish the cursors and signatures only after the corresponding ledger writes succeeded.
        var written = await NativeLedgerBuffer.WriteAsync(context.Store, events, cancellationToken).ConfigureAwait(false);
        foreach (var (path, state, checkpoint, cursors) in changes)
        {
            _databases[path] = state;
            _sessions.RemoveWhere(key => key.Path == path && !cursors.ContainsKey(key.Id));
            foreach (var (id, cursor) in cursors) _sessions.Put((path, id), cursor);
            _buffer.Stage(context, checkpoint);
        }
        return await _buffer.FinishAsync(context, events, written, error, cancellationToken).ConfigureAwait(false);
    }

    private SqliteConnection Connection(string path)
    {
        SqliteOpenCount++;
        return new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
    }

    private HashSet<string> ReadLinks(HarnessDiscoveryContext context, CancellationToken token)
    {
        var links = new HashSet<string>(StringComparer.Ordinal);
        foreach (var home in T3Homes(context).Where(NativeLedgerSource.IsLocal).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(home, "userdata", "statev2.sqlite");
            if (!File.Exists(path))
            {
                _threads.Remove(path);
                continue;
            }
            var signature = SqliteFileSignature.Capture(path) ?? throw new IOException();
            if (!_threads.TryGetValue(path, out var cached) || signature != cached.Signature)
            {
                using var db = Connection(path);
                db.Open();
                using var tx = db.BeginTransaction(deferred: true);
                using var command = db.CreateCommand();
                command.Transaction = tx;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                const string table = "orchestration_v2_projection_provider_threads";
                if (Columns(command, table).IsSupersetOf(["driver", "payload_json"]))
                {
                    command.CommandText = """
                        SELECT DISTINCT json_extract(payload_json,'$.nativeThreadRef.nativeId')
                        FROM orchestration_v2_projection_provider_threads
                        WHERE driver='opencode' AND json_valid(payload_json);
                        """;
                    using var rows = command.ExecuteReader();
                    while (rows.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if (rows.GetValue(0) is string id && !string.IsNullOrWhiteSpace(id)) ids.Add(id);
                    }
                }
                tx.Commit();
                _threads[path] = cached = new(signature, ids);
            }
            links.UnionWith(cached.Ids);
        }
        return links;
    }

    private static HashSet<string> Columns(SqliteCommand command, string table)
    {
        command.CommandText = """
            SELECT name FROM pragma_table_info($table)
            WHERE EXISTS (SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table);
            """;
        command.Parameters.AddWithValue("$table", table);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var rows = command.ExecuteReader())
            while (rows.Read()) columns.Add(rows.GetString(0));
        command.Parameters.Clear();
        return columns;
    }

    private Dictionary<string, Cursor>? ReadDatabase(NativeLedgerSource source, HarnessCheckpoint? saved,
        HashSet<string> links, List<HarnessUsageEvent> events, CancellationToken token)
    {
        using var db = Connection(source.Path);
        db.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var columns = Columns(command, "session_v2");
        if (!columns.IsSupersetOf(["id", "time_updated"]) ||
            !Columns(command, "session_message").IsSupersetOf(["session_id", "type", "seq", "time_updated", "time_created", "data"]))
            return null;

        var parent = columns.Contains("parent_id") ? "s.parent_id" : "NULL";
        command.CommandText = $"""
            SELECT s.id, s.time_updated, {parent},
                   (SELECT max(seq) FROM session_message m WHERE m.session_id=s.id AND m.type='assistant')
            FROM session_v2 s ORDER BY s.id;
            """;
        var headers = new Dictionary<string, Header>(StringComparer.Ordinal);
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var parentId = rows.GetValue(2) as string;
                headers[rows.GetString(0)] = new(rows.IsDBNull(1) ? 0 : rows.GetInt64(1),
                    string.IsNullOrWhiteSpace(parentId) ? null : parentId, rows.IsDBNull(3) ? -1 : rows.GetInt64(3));
            }
        }

        // Keep the range scan and the bounded pending-row lookups indexable. Malformed
        // in-flight JSON remains pending so an in-place repair cannot be missed.
        command.CommandText = """
            WITH candidates AS (
                SELECT seq, data FROM session_message
                WHERE session_id=$id AND type='assistant' AND seq > $after
                UNION ALL
                SELECT seq, data FROM session_message
                WHERE session_id=$id AND type='assistant' AND seq <= $after
                  AND seq IN (SELECT value FROM json_each($pending))
            ), messages AS (
                SELECT seq, CASE WHEN json_valid(data) THEN data END AS body FROM candidates
            )
            SELECT seq,
                   CASE WHEN json_type(body,'$.time.completed')='integer' THEN json_extract(body,'$.time.completed') END,
                   json_extract(body,'$.id'), json_extract(body,'$.model.id'),
                   coalesce(nullif(trim(json_extract(body,'$.providerID')),''),json_extract(body,'$.model.providerID')),
                   CASE WHEN json_type(body,'$.tokens.input')='integer' THEN json_extract(body,'$.tokens.input') END,
                   CASE WHEN json_type(body,'$.tokens.cache.read')='integer' THEN json_extract(body,'$.tokens.cache.read') END,
                   CASE WHEN json_type(body,'$.tokens.cache.write')='integer' THEN json_extract(body,'$.tokens.cache.write') END,
                   CASE WHEN json_type(body,'$.tokens.output')='integer' THEN json_extract(body,'$.tokens.output') END,
                   CASE WHEN json_type(body,'$.tokens.reasoning')='integer' THEN json_extract(body,'$.tokens.reasoning') END,
                   CASE WHEN json_type(body,'$.cost') IN ('integer','real') THEN json_extract(body,'$.cost') END,
                   coalesce(json_type(body,'$.time.completed'),'null') = 'null' AS pending
            FROM messages ORDER BY seq;
            """;
        var session = command.Parameters.Add("$id", SqliteType.Text);
        var after = command.Parameters.Add("$after", SqliteType.Integer);
        var pending = command.Parameters.Add("$pending", SqliteType.Text);
        var locator = HarnessFingerprints.HashLocator(source.Path);
        var next = new Dictionary<string, Cursor>(StringComparer.Ordinal);
        Dictionary<string, Cursor>? restored = null;
        foreach (var (id, header) in headers)
        {
            token.ThrowIfCancellationRequested();
            var (root, wrapped) = Lineage(headers, id, links);
            Cursor? old = null;
            if (saved?.CursorToken is { } json)
            {
                old = _sessions.Get((source.Path, id));
                if (old is null)
                {
                    restored ??= Restore(json);
                    restored.TryGetValue(id, out old);
                }
            }
            if (old is not null && (old.t != wrapped || header.LastSeq < old.q || header.Updated < old.u))
                old = null;
            if (old is not null && old.q == header.LastSeq && old.u == header.Updated && old.p is null)
            {
                next[id] = old;
                continue;
            }

            var high = old?.q ?? -1;
            session.Value = id;
            after.Value = high;
            pending.Value = old?.p is { } holes ? JsonSerializer.Serialize(holes) : "[]";
            var unfinished = new List<long>();
            var through = header.LastSeq;
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var seq = rows.GetInt64(0);
                if (rows.GetValue(1) is long ms && ms is >= 0 and <= 253402300799999)
                {
                    var usage = ReadUsage(rows, source, locator, id, header.Parent, root, wrapped, seq, ms);
                    if (usage is not null) events.Add(usage);
                    else SkippedRows++;
                    continue;
                }
                // A non-null, invalid completion timestamp is terminal, not a streaming gap.
                if (!rows.GetBoolean(11)) continue;
                if (unfinished.Count < Math.Clamp(_options.MaxPendingRowIds, 1, 64)) unfinished.Add(seq);
                else through = Math.Min(through, seq - 1);
            }
            next[id] = new(header.Updated, through, wrapped, unfinished.Count == 0 ? null : unfinished.ToArray());
        }
        tx.Commit();
        return next;
    }

    private static Dictionary<string, Cursor> Restore(string token)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, Cursor>>(token) ?? []; }
        catch (JsonException) { return []; }
    }

    private static (string? Root, bool Wrapped) Lineage(Dictionary<string, Header> headers, string id, HashSet<string> links)
    {
        var wrapped = links.Contains(id);
        var current = id;
        var visited = new HashSet<string>(StringComparer.Ordinal) { id };
        for (var depth = 0; depth < 64; depth++)
        {
            if (!headers.TryGetValue(current, out var header) || header.Parent is not { } parent)
                return (current == id ? null : current, wrapped);
            if (!visited.Add(parent)) return (null, wrapped);
            current = parent;
            wrapped |= links.Contains(current);
        }
        return (headers.TryGetValue(current, out var last) && last.Parent is not null ? null : current, wrapped);
    }

    private HarnessUsageEvent? ReadUsage(SqliteDataReader rows, NativeLedgerSource source, string locator,
        string id, string? parent, string? root, bool wrapped, long seq, long completed)
    {
        long? Count(int column) => rows.GetValue(column) is long n ? Math.Max(0L, n) : null;
        var input = Count(5);
        var cached = Count(6);
        var write = Count(7);
        var output = Count(8);
        var reasoning = Count(9);
        var tokens = HarnessTokenBreakdown.FromDisaggregatedUsage(input ?? 0, cached ?? 0, write ?? 0, 0,
            checked((output ?? 0) + (reasoning ?? 0)), reasoning ?? 0);
        if (tokens.IsZero) return null;
        var model = rows.GetValue(3) as string;
        var provider = rows.GetValue(4) as string;
        var position = seq.ToString(CultureInfo.InvariantCulture);
        return new HarnessUsageEvent
        {
            EventKey = $"oc:{source.Slot}:{id}:{position}",
            HarnessId = wrapped ? HarnessIds.T3Code : HarnessIds.OpenCode,
            InnerHarnessId = wrapped ? HarnessIds.OpenCode : null,
            HarnessSourceTier = SourceTier,
            BillingProviderId = BillingProviderIds.Resolve(provider, model),
            BillingMode = BillingProviderIds.Normalize(provider) == BillingProviderIds.Unknown ? BillingMode.Unknown : BillingMode.ApiMetered,
            SessionId = id, ParentSessionId = parent, RootSessionId = root,
            TurnId = rows.GetValue(2) is string turn && !string.IsNullOrWhiteSpace(turn) ? turn : position,
            ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(completed),
            ModelRaw = model, ModelNormalized = HarnessFingerprints.NormalizeModel(model),
            FreshInputTokens = tokens.FreshInputTokens, CachedInputTokens = tokens.CachedInputTokens,
            CacheWrite5mTokens = tokens.CacheWrite5mTokens, OutputTokens = tokens.OutputTokens,
            ReasoningOutputTokens = tokens.ReasoningOutputTokens,
            CostUsd = rows.GetValue(10) switch
            {
                long value when value >= 0 => value,
                double value when value >= 0 && value < (double)decimal.MaxValue => (decimal)value,
                _ => null
            },
            Exactness = HarnessExactness.Exact, PlatformEnv = source.Platform,
            SourceLocatorHash = locator, SourcePosition = $"seq:{position}"
        };
    }

    public ValueTask DisposeAsync() => _buffer.DisposeAsync();
}

// The two native ledgers share the same metadata-only discovery and checkpoint policy.
internal readonly record struct NativeLedgerSource(string Path, string? Distro = null)
{
    internal string Slot => Distro is null ? HarnessPlatformEnvs.Windows : $"wsl:{Distro}";
    internal string Platform => Distro is null ? HarnessPlatformEnvs.Windows : HarnessPlatformEnvs.Wsl;

    internal static bool IsLocal(string path) =>
        System.IO.Path.IsPathFullyQualified(path) &&
        !(path.Length >= 2 && (path[0] is '\\' or '/') && (path[1] is '\\' or '/'));

    internal static bool ValidHome(WslDistroHome home) =>
        home.IsReachable && (IsLocal(home.HomePath) ||
            (OperatingSystem.IsWindows() && WslLocalHomeResolver.TryParseWslLocalPath(home.HomePath, out var distro, out _, out _)
                && string.Equals(distro, home.DistroName, StringComparison.OrdinalIgnoreCase)));

    internal static ValueTask<HarnessProbeResult> Probe(string id, IEnumerable<NativeLedgerSource> sources,
        HarnessDiscoveryContext context, bool directory, CancellationToken token)
    {
        if (context.DisabledHarnesses.Contains(id))
            return ValueTask.FromResult(new HarnessProbeResult(id, HarnessPlatformEnvs.Windows,
                HarnessInstallState.Disabled, HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, context.NowUtc));

        HarnessProbeResult? failure = null;
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            var kind = source.Distro is null ? HarnessDiscoveryKind.LocalProbe : HarnessDiscoveryKind.WslProbe;
            try
            {
                var attributes = File.GetAttributes(source.Path);
                if (attributes.HasFlag(FileAttributes.Directory) != directory || attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                DateTimeOffset modified = File.GetLastWriteTimeUtc(source.Path);
                var state = modified >= context.NowUtc.AddMinutes(-10) ? HarnessInstallState.Active : HarnessInstallState.InstalledIdle;
                return ValueTask.FromResult(new HarnessProbeResult(id, source.Slot, state, kind, source.Platform,
                    source.Distro, HarnessFingerprints.HashLocator(source.Path), context.NowUtc, modified));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                failure ??= new(id, source.Slot, HarnessInstallState.Unavailable, kind, source.Platform,
                    source.Distro, null, context.NowUtc, ErrorCode: ex is UnauthorizedAccessException ? "access_denied" : "io_error");
            }
        }
        return ValueTask.FromResult(failure ?? new HarnessProbeResult(id, HarnessPlatformEnvs.Windows,
            HarnessInstallState.NotInstalled, HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, context.NowUtc));
    }
}

internal sealed class NativeLedgerCache<TKey, TValue> where TKey : notnull where TValue : class
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _index = [];
    private readonly LinkedList<(TKey Key, TValue Value)> _recent = new();
    internal int Count => _index.Count;

    internal TValue? Get(TKey key)
    {
        if (!_index.TryGetValue(key, out var node)) return null;
        _recent.Remove(node);
        _recent.AddFirst(node);
        return node.Value.Value;
    }

    internal void Put(TKey key, TValue value)
    {
        if (_index.Remove(key, out var prior)) _recent.Remove(prior);
        _index[key] = _recent.AddFirst((key, value));
        if (_index.Count <= 64) return;
        _index.Remove(_recent.Last!.Value.Key);
        _recent.RemoveLast();
    }

    internal void RemoveWhere(Func<TKey, bool> match)
    {
        foreach (var key in _index.Keys.Where(match).ToArray())
        {
            _recent.Remove(_index[key]);
            _index.Remove(key);
        }
    }
}

internal sealed class NativeLedgerBuffer(string harnessId, TimeSpan interval) : IAsyncDisposable
{
    // Raw store metadata only. Parsed session state is held separately in the bounded LRU.
    private readonly Dictionary<string, HarnessCheckpoint?> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HarnessCheckpoint> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _dirtySince;
    private IHarnessUsageStore? _store;

    internal HarnessCollectResult Empty(HarnessCollectContext context) =>
        new(harnessId, context.Probe.InstanceSlot, 0, 0, 0, 0, 0, 0);

    internal async ValueTask<HarnessCheckpoint?> LoadAsync(IHarnessUsageStore store, string path, CancellationToken token)
    {
        if (_dirty.TryGetValue(path, out var pending)) return pending;
        if (!_known.TryGetValue(path, out var checkpoint))
            _known[path] = checkpoint = await store.GetCheckpointAsync(harnessId, path, token).ConfigureAwait(false);
        return checkpoint;
    }

    internal void ForgetWhere(Func<string, bool> removed)
    {
        foreach (var path in _known.Keys.Where(removed).ToArray()) _known.Remove(path);
    }

    internal void Stage(HarnessCollectContext context, HarnessCheckpoint checkpoint)
    {
        var path = checkpoint.SourcePath;
        if (_known.TryGetValue(path, out var old) && old is not null && (old with { UpdatedAt = checkpoint.UpdatedAt }) == checkpoint)
            return;
        if (_dirty.Count == 0) _dirtySince = context.NowUtc;
        _store = context.Store;
        _known[path] = _dirty[path] = checkpoint;
    }

    internal static async Task<HarnessUsageWriteResult?> WriteAsync(IHarnessUsageStore store,
        List<HarnessUsageEvent> events, CancellationToken token) =>
        events.Count == 0 ? null : await store.UpsertUsageEventsAsync(events, token).ConfigureAwait(false);

    internal async Task<HarnessCollectResult> FinishAsync(HarnessCollectContext context, List<HarnessUsageEvent> events,
        HarnessUsageWriteResult? written, string? error, CancellationToken token)
    {
        var flushed = 0;
        if (_dirty.Count != 0 && context.NowUtc - _dirtySince >= interval)
        {
            await context.Store.UpsertCheckpointsAsync(_dirty.Values.ToArray(), token).ConfigureAwait(false);
            flushed = _dirty.Count;
            _dirty.Clear();
        }
        return new(harnessId, context.Probe.InstanceSlot, events.Count, written?.InsertedCount ?? 0,
            written?.SupersededCount ?? 0, written?.CorroborationOnlyCount ?? 0, written?.DuplicateCount ?? 0,
            flushed, events.Count == 0 ? null : events.Max(e => e.ObservedAt), error);
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not { } store || _dirty.Count == 0) return;
        var batch = _dirty.Values.ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        var token = timeout.Token;
        try
        {
            // SQLite can perform synchronous work before returning its Task.
            await Task.Run(() => store.UpsertCheckpointsAsync(batch, token), token).WaitAsync(token).ConfigureAwait(false);
            _dirty.Clear();
        }
        catch (Exception)
        {
            // Shutdown is best effort. The next scan can replay the same event keys.
        }
    }
}
