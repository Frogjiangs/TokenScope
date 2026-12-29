using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;

namespace TokenScope.Core.Collectors;

public sealed record CodexSpeedSample(DateTimeOffset ObservedAt, string? Model,
    long OutputTokens, double ActiveSeconds)
{
    public double TokensPerSecond => OutputTokens / ActiveSeconds;
}

public sealed record CodexSpeedPoint(DateTimeOffset BucketStart, long OutputTokens,
    double ActiveSeconds, int Samples)
{
    public double TokensPerSecond => OutputTokens / ActiveSeconds;
}

public sealed record CodexSpeedSnapshot(DateTimeOffset GeneratedAt, CodexSpeedSample? Latest,
    IReadOnlyList<CodexSpeedPoint> Points, int BucketSeconds, bool Indexing)
{
    public string MeasurementKind => "response_log_interval";
}

/// <summary>Indexes recent response timings separately from the token ledger.</summary>
/// <remarks>
/// With <paramref name="indexPath"/> the per-file read offsets, parser state
/// and seven days of samples are saved, so a restart resumes where the last
/// run stopped instead of re-reading every rollout touched in seven days
/// (about 1.7 GB on this machine). A file that shrank or was rewritten in
/// place is re-read from the start exactly as before.
/// </remarks>
public sealed class CodexSpeedMonitor(string sessionsRoot,
    string? archiveRoot = null, string? indexPath = null, FixtureSources? fixture = null)
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly TimeSpan IndexSaveInterval = TimeSpan.FromMinutes(5);
    // The lightest whole-tree round there is, so it runs more often than the others: asking about an old
    // session that is written behind an open handle is also what tells every other reader about it, through
    // the folder watcher. The other rounds are short now and spend less of each minute looking.
    private static readonly TimeSpan FullScanInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HotWriteWindow = TimeSpan.FromMinutes(10);
    private const int IndexFormatVersion = 1;
    private readonly SafeSourceTreeScanner _scanner = new(new SourcePathStatusRegistry(), fixture?.SourceTreeAccess);
    private readonly Dictionary<string, Rollout> _files = new(StringComparer.OrdinalIgnoreCase);
    private (CodexSpeedSample[] Samples, bool Indexing) _published = ([], true);
    private readonly object _snapshotLock = new();
    private bool _indexLoaded;
    // Most rollouts in the seven-day window are closed. Save changed
    // rollouts as an atomic overlay over a daily checkpoint.
    private readonly HashSet<string> _changed = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _baseSavedAt;
    private bool _indexDirty;
    private DateTimeOffset _indexSavedAt;
    private readonly SourceFileTiering _tiering = new(FullScanInterval, HotWriteWindow);
    private bool _wasIndexing = true;
    private bool _hasPublished;
    private DateTimeOffset _publishedNow;
    private DateTimeOffset _earliestFutureSampleAt = DateTimeOffset.MaxValue;

    /// <summary>Files restored from the saved index at startup (diagnostics).</summary>
    public int RestoredFiles { get; private set; }

    /// <summary>When enabled, only recently written or unfinished files are checked between full scans.</summary>
    public bool ColdFileTiering { get; set; }

    /// <summary>Optional timing sink: one entry per scan pass.</summary>
    public TokenScope.Core.Monitoring.RuntimeOperationMetrics? Metrics { get; set; }

    /// <summary>Told once when scans start failing; the loop keeps retrying at a slow pace.</summary>
    public Action<Exception>? ScanFailed { get; set; }

    private static readonly TimeSpan FailedScanDelay = TimeSpan.FromSeconds(30);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var failing = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using (Metrics?.Measure("speed.scan"))
                        await ScanAsync(DateTimeOffset.UtcNow, cancellationToken);
                    failing = false;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // One unreadable file must not end speed monitoring. The next scan is a full one,
                    // so a failure that repeats is retried slowly and reported once.
                    if (!failing)
                    {
                        failing = true;
                        try { ScanFailed?.Invoke(exception); } catch { }
                    }
                    await Task.Delay(FailedScanDelay, cancellationToken);
                    continue;
                }
                bool indexing;
                lock (_snapshotLock) indexing = _published.Indexing;
                await Task.Delay(indexing ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(2),
                    cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            if (_indexDirty) await SaveIndexAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        }
    }

    internal static bool CanUseScanMetadata(TimeSpan elapsed) =>
        elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMilliseconds(100);

    internal async Task ScanAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        bool indexLoaded = _indexLoaded;
        if (!_indexLoaded)
        {
            _indexLoaded = true;
            await LoadIndexAsync(now, cancellationToken);
        }

        var cutoff = now - Retention;
        var tiering = ColdFileTiering;
        var startedMilliseconds = now.ToUnixTimeMilliseconds();
        if (tiering && (!indexLoaded || _wasIndexing)) _tiering.RequireFull();
        var round = tiering
            ? _tiering.Begin(startedMilliseconds)
            : new SourceFileRound(Full: true, Named: Array.Empty<string>());
        bool fullScan = round.Full;
        // Full and hot scans are timed apart: only then does a slow listing show.
        using var timed = Metrics?.Measure(fullScan ? "speed.scan.full" : "speed.scan.hot");
        try
        {
            // The physical scanner confirms each FileInfo against live values. Bound reuse
            // from before the first stat, not from the end of the directory walk.
            var scanStarted = Stopwatch.GetTimestamp();
            var samplesChanged = !_hasPublished || !indexLoaded;
            FileInfo[] sources;
            if (fullScan)
            {
                var roots = new[] { sessionsRoot, archiveRoot }.OfType<string>().Where(Directory.Exists);
                sources = roots.Distinct(StringComparer.OrdinalIgnoreCase)
                    .SelectMany(root => _scanner.Scan(root, "*.jsonl", "codex-speed", cancellationToken).Files)
                    .Where(file => file.LastWriteTimeUtc >= cutoff.UtcDateTime)
                    .DistinctBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
                var paths = sources.Select(file => file.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var path in _files.Keys.Where(path => !paths.Contains(path)).ToArray())
                {
                    _files.Remove(path);
                    _changed.Add(path);
                    _indexDirty = true;
                    samplesChanged = true;
                }
            }
            else
            {
                var hot = new List<FileInfo>();
                foreach (var path in _tiering.HotFiles.Keys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = new FileInfo(path);
                    file.Refresh();
                    if (!file.Exists) continue;
                    hot.Add(file);
                }
                sources = hot.OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
            }

            var indexing = false;
            var failedThisScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    fixture?.RequireSourcePath(file.FullName);
                    if (fixture is not null || !fullScan || !CanUseScanMetadata(Stopwatch.GetElapsedTime(scanStarted)))
                        file.RefreshLive();
                    if (!_files.TryGetValue(file.FullName, out var state)
                        || file.Length < state.Offset
                        || file.Length == state.ObservedLength && file.LastWriteTimeUtc != state.LastWrite)
                    {
                        _files[file.FullName] = state = new Rollout(file.FullName);
                        samplesChanged = true;
                    }
                    if (state.ObservedLength == file.Length && state.LastWrite == file.LastWriteTimeUtc
                        && !state.MoreToRead) continue;

                    var read = await SharedJsonlReader.ReadCompleteLinesAsync(fixture?.RequireSourcePath(file.FullName) ?? file.FullName,
                        state.Offset, 4 * 1024 * 1024, 1024 * 1024, state.Discarding, cancellationToken,
                        leadingOversizedLineIsNonToken: state.DiscardingNonToken);
                    for (var i = 0; i < read.Lines.Count; i++)
                    {
                        if (read.OversizedLineBoundaries.Contains(i)) state.ClearTiming();
                        state.Read(read.Lines[i], cutoff);
                    }
                    if (read.OversizedLineBoundaries.Contains(read.Lines.Count)
                        || read.IsDiscardingOversizedLine) state.ClearTiming();
                    state.Offset = read.NextOffset;
                    state.ObservedLength = read.FileLength;
                    state.LastWrite = file.LastWriteTimeUtc;
                    state.Discarding = read.IsDiscardingOversizedLine;
                    state.DiscardingNonToken = read.IsDiscardingNonTokenOversizedLine;
                    state.MoreToRead = state.Offset < read.FileLength
                        && (state.Discarding || !read.HasIncompleteTail || read.FileLength - state.Offset > 1024 * 1024);
                    _changed.Add(file.FullName);
                    if (tiering) _tiering.MarkRead(file.FullName);
                    _indexDirty = true;
                    samplesChanged = true;
                    foreach (var key in state.Samples.Where(pair => pair.Value.ObservedAt < cutoff)
                                 .Select(pair => pair.Key).ToArray())
                        state.Samples.Remove(key);
                    indexing |= state.MoreToRead;
                }
                catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
                {
                    // Sessions may be moved to the archive between listing and opening.
                    // Rediscovery on the next pass picks up the new path.
                    failedThisScan.Add(file.FullName);
                }
            }

            CodexSpeedSample[] currentSamples;
            bool currentIndexing;
            lock (_snapshotLock) (currentSamples, currentIndexing) = _published;

            var windowChanged = now < _publishedNow
                || now >= _earliestFutureSampleAt
                || (currentSamples.Length > 0 && currentSamples[0].ObservedAt < cutoff);

            if (samplesChanged || windowChanged)
            {
                var earliestFuture = DateTimeOffset.MaxValue;
                var deduped = new Dictionary<string, CodexSpeedSample>(StringComparer.Ordinal);
                foreach (var state in _files.Values)
                {
                    foreach (var pair in state.Samples)
                    {
                        var observedAt = pair.Value.ObservedAt;
                        if (observedAt > now)
                        {
                            if (observedAt < earliestFuture) earliestFuture = observedAt;
                            continue;
                        }

                        if (observedAt >= cutoff)
                        {
                            deduped.TryAdd(pair.Key, pair.Value);
                        }
                    }
                }

                var samples = deduped.Values.OrderBy(static sample => sample.ObservedAt).ToArray();
                _earliestFutureSampleAt = earliestFuture;
                _publishedNow = now;
                _hasPublished = true;
                lock (_snapshotLock) _published = (samples, indexing);
            }
            else
            {
                _publishedNow = now;
                if (currentIndexing != indexing)
                {
                    lock (_snapshotLock) _published = (currentSamples, indexing);
                }
            }
            if (indexPath is not null && _indexDirty
                && (now - _indexSavedAt >= IndexSaveInterval || _wasIndexing && !indexing))
            {
                await SaveIndexAsync(now, cancellationToken);
            }

            _wasIndexing = indexing;
            if (tiering && fullScan)
            {
                // The recorded write time is used, never a second stat. A file that could not be read
                // in this scan is retried by the next hot scan.
                _tiering.CompleteFull(startedMilliseconds, now.UtcDateTime,
                    sources.Select(file => _files.TryGetValue(file.FullName, out var state)
                        ? new SourceFileSeen(file.FullName, state.LastWrite,
                            state.MoreToRead || state.ObservedLength < 0 || failedThisScan.Contains(file.FullName))
                        : new SourceFileSeen(file.FullName, default, Unfinished: true)),
                    completedMilliseconds: startedMilliseconds
                        + (long)Stopwatch.GetElapsedTime(scanStarted).TotalMilliseconds);
            }
        }
        catch
        {
            if (tiering) _tiering.Fail();
            throw;
        }
    }

    private async Task LoadIndexAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (indexPath is null || !File.Exists(indexPath)) return;
        try
        {
            await using var stream = File.OpenRead(indexPath);
            var index = await JsonSerializer.DeserializeAsync<SpeedIndex>(stream, cancellationToken: cancellationToken);
            if (index is null || index.Version != IndexFormatVersion
                || !string.Equals(index.SessionsRoot, sessionsRoot, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(index.ArchiveRoot ?? string.Empty, archiveRoot ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                return;
            var cutoff = now - Retention;
            foreach (var file in index.Files)
            {
                var rollout = Rollout.Restore(file, cutoff);
                _files[file.Path] = rollout;
            }

            _baseSavedAt = index.SavedAt;
            if (File.Exists(indexPath + ".delta"))
            {
                await using var input = File.OpenRead(indexPath + ".delta");
                // The daily base stays plain JSON. Older overlays are plain too.
                var gzip = input.ReadByte() == 0x1f && input.ReadByte() == 0x8b;
                input.Position = 0;
                await using var unpack = gzip ? new GZipStream(input, CompressionMode.Decompress, leaveOpen: true) : null;
                var delta = await JsonSerializer.DeserializeAsync<SpeedDelta>(
                    (Stream?)unpack ?? input, cancellationToken: cancellationToken);
                if (delta?.Base == _baseSavedAt)
                {
                    foreach (var path in delta.Removed)
                    {
                        _files.Remove(path);
                        _changed.Add(path);
                    }
                    foreach (var file in delta.Files)
                    {
                        _files[file.Path] = Rollout.Restore(file, cutoff);
                        _changed.Add(file.Path);
                    }
                }
            }
            RestoredFiles = _files.Count;
            _indexSavedAt = now;
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // An unreadable index only costs one full re-read, as before.
            _files.Clear();
            _changed.Clear();
            _baseSavedAt = default;
            RestoredFiles = 0;
        }
    }

    private async Task SaveIndexAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (indexPath is null) return;
        string? temporary = null;
        try
        {
            var compact = _baseSavedAt == default || now - _baseSavedAt >= TimeSpan.FromDays(1)
                || _changed.Count * 2 >= _files.Count || !File.Exists(indexPath);
            var target = compact ? indexPath : indexPath + ".delta";
            temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // Coalesce the small writes emitted by the streaming compressor.
            await using (var stream = File.Create(temporary, 64 * 1024))
            {
                if (compact)
                    await JsonSerializer.SerializeAsync(stream, new SpeedIndex(IndexFormatVersion,
                        sessionsRoot, archiveRoot, now, _files.Select(p => p.Value.Save(p.Key)).ToArray()),
                        cancellationToken: cancellationToken);
                else
                {
                    // Every save covers all changes since the base. Compress
                    // directly into the temporary file and finish before rename.
                    await using var packed = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
                    await JsonSerializer.SerializeAsync(packed, new SpeedDelta(_baseSavedAt,
                        _changed.Where(path => !_files.ContainsKey(path)).ToArray(),
                        _changed.Where(_files.ContainsKey).Select(path => _files[path].Save(path)).ToArray()),
                        cancellationToken: cancellationToken);
                }
            }
            File.Move(temporary, target, overwrite: true);
            temporary = null;
            if (compact)
            {
                _baseSavedAt = now;
                _changed.Clear();
                File.Delete(indexPath + ".delta");
            }
            _indexDirty = false;
            _indexSavedAt = now;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            // Retried at the next save interval; the in-memory index stays valid.
            _indexSavedAt = now;
        }
    }

    private sealed record SpeedDelta(DateTimeOffset Base, string[] Removed, RolloutIndex[] Files);

    private sealed record SpeedIndex(
        int Version,
        string SessionsRoot,
        string? ArchiveRoot,
        DateTimeOffset SavedAt,
        RolloutIndex[] Files);

    private sealed record SampleIndex(string Key, DateTimeOffset At, string? Model, long Output, double Seconds);

    private sealed record RolloutIndex(
        string Path,
        long Offset,
        long ObservedLength,
        DateTime LastWrite,
        bool Discarding,
        bool DiscardingNonToken,
        bool MoreToRead,
        DateTimeOffset? Created,
        long? InheritedOrdinal,
        string? Model,
        string? AgentPath,
        string? Session,
        DateTimeOffset? Start,
        bool HasOutput,
        bool Modern,
        long? PreviousOutput,
        long? PreviousTotal,
        SampleIndex[] Samples);

    public CodexSpeedSnapshot GetSnapshot(int hours, DateTimeOffset? evaluatedAt = null)
    {
        var now = evaluatedAt ?? DateTimeOffset.UtcNow;
        hours = Math.Clamp(hours, 1, 168);
        var bucketSeconds = hours <= 1 ? 30 : hours <= 24 ? 300 : 1800;
        (CodexSpeedSample[] Samples, bool Indexing) snapshot;
        lock (_snapshotLock) snapshot = _published;
        var points = snapshot.Samples.Where(sample => sample.ObservedAt >= now.AddHours(-hours))
            .GroupBy(sample => sample.ObservedAt.ToUnixTimeSeconds() / bucketSeconds * bucketSeconds)
            .Select(group => new CodexSpeedPoint(DateTimeOffset.FromUnixTimeSeconds(group.Key),
                group.Sum(sample => sample.OutputTokens), group.Sum(sample => sample.ActiveSeconds), group.Count()))
            .ToArray();
        return new(now, snapshot.Samples.LastOrDefault(), points, bucketSeconds, snapshot.Indexing);
    }

    private sealed class Rollout(string path)
    {
        public long Offset;
        public long ObservedLength = -1;
        public DateTime LastWrite;
        public bool Discarding;
        public bool DiscardingNonToken;
        public bool MoreToRead;
        public readonly Dictionary<string, CodexSpeedSample> Samples = new(StringComparer.Ordinal);

        private DateTimeOffset? _created;
        private long? _inheritedOrdinal;
        private string? _model;
        private string? _agentPath;
        private string? _session;
        private DateTimeOffset? _start;
        private bool _hasOutput;
        private bool _modern;
        private long? _previousOutput;
        private long? _previousTotal;

        public void ClearTiming() { _start = null; _hasOutput = false; }

        public RolloutIndex Save(string key) => new(
            key, Offset, ObservedLength, LastWrite, Discarding, DiscardingNonToken, MoreToRead,
            _created, _inheritedOrdinal, _model, _agentPath, _session, _start, _hasOutput, _modern,
            _previousOutput, _previousTotal,
            Samples.Select(pair => new SampleIndex(pair.Key, pair.Value.ObservedAt, pair.Value.Model,
                pair.Value.OutputTokens, pair.Value.ActiveSeconds)).ToArray());

        public static Rollout Restore(RolloutIndex index, DateTimeOffset cutoff)
        {
            var rollout = new Rollout(index.Path)
            {
                Offset = index.Offset,
                ObservedLength = index.ObservedLength,
                LastWrite = index.LastWrite,
                Discarding = index.Discarding,
                DiscardingNonToken = index.DiscardingNonToken,
                MoreToRead = index.MoreToRead,
                _created = index.Created,
                _inheritedOrdinal = index.InheritedOrdinal,
                _model = index.Model,
                _agentPath = index.AgentPath,
                _session = index.Session,
                _start = index.Start,
                _hasOutput = index.HasOutput,
                _modern = index.Modern,
                _previousOutput = index.PreviousOutput,
                _previousTotal = index.PreviousTotal
            };
            foreach (var sample in index.Samples.Where(sample => sample.At >= cutoff))
                rollout.Samples[sample.Key] = new(sample.At, sample.Model, sample.Output, sample.Seconds);
            return rollout;
        }

        public void Read(string line, DateTimeOffset cutoff)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!DateTimeOffset.TryParse(String(root, "timestamp"), out var at)) return;
                var kind = String(root, "type");
                var data = Field(root, "payload");
                if (kind == "session_meta")
                {
                    var identity = CanonicalSessionIdentity.Resolve(path, String(data, "id") ?? String(data, "session_id"));
                    if (_created is not null || identity.MetadataMismatch || identity.UsesFallback) return;
                    _session = identity.CanonicalSessionId;
                    _created = at;
                    _agentPath = String(data, "agent_path") ?? "/root";
                    _inheritedOrdinal = Integer(data, "subagent_history_start_ordinal");
                    return;
                }
                if (_created is null || at < _created.Value.AddSeconds(-2)) return;
                if (_inheritedOrdinal is > 0
                    && (Integer(root, "ordinal") is not long ordinal || ordinal < _inheritedOrdinal)) return;
                if (kind == "turn_context") { _model = String(data, "model") ?? _model; return; }

                var type = String(data, "type");
                var role = String(data, "role");
                if (kind == "event_msg" && type is "task_complete" or "task_completed" or "turn_aborted")
                {
                    ClearTiming();
                    return;
                }
                if (kind == "event_msg" && type is "task_started" or "user_message"
                    || kind == "response_item" && (type?.EndsWith("_output", StringComparison.Ordinal) == true
                        || type == "message" && role is "user" or "system" or "developer"
                        || type == "agent_message" && String(data, "recipient") == _agentPath))
                {
                    if (!_hasOutput) _start = at;
                    return;
                }
                if (kind == "response_item" && (type == "reasoning" || type == "message" && role == "assistant"
                    || type?.EndsWith("_call", StringComparison.Ordinal) == true))
                {
                    _hasOutput = true;
                    return;
                }

                long? output;
                string key;
                if (kind == "token_usage_record")
                {
                    _modern = true;
                    output = Integer(Field(data, "usage"), "output_tokens");
                    key = String(data, "response_id") is { Length: > 0 } responseId
                        ? $"response:{responseId}" : $"{_session}:{at:O}";
                }
                else if (kind == "event_msg" && type == "token_count" && !_modern)
                {
                    var info = Field(data, "info");
                    var totalUsage = Field(info, "total_token_usage");
                    var total = Integer(totalUsage, "total_tokens");
                    var cumulative = Integer(totalUsage, "output_tokens");
                    if (total is null || total == _previousTotal) return;
                    output = _previousOutput is not null && cumulative >= _previousOutput && total > _previousTotal
                        ? cumulative - _previousOutput : Integer(Field(info, "last_token_usage"), "output_tokens");
                    _previousTotal = total;
                    _previousOutput = cumulative;
                    key = $"{_session}:{at:O}:{total}";
                }
                else return;

                if (_start is { } started && output is > 0 and <= 1_000_000_000
                    && at >= cutoff && at > started && at - started <= TimeSpan.FromMinutes(15))
                    Samples.TryAdd(key, new(at, _model, output.Value, Math.Max(.5, (at - started).TotalSeconds)));
                ClearTiming();
            }
            catch (JsonException) { ClearTiming(); }
        }

        private static JsonElement Field(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
        private static string? String(JsonElement element, string name) =>
            Field(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        private static long? Integer(JsonElement element, string name) =>
            Field(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
    }
}
