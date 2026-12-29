using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.IO;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Harnesses.Collectors;

internal readonly record struct LocalUsageSource(string FilePath, string? Distro)
{
    internal string Slot => Distro is null ? "windows" : $"wsl:{Distro}";
    internal string Platform => Distro is null ? HarnessPlatformEnvs.Windows : HarnessPlatformEnvs.Wsl;

    internal static IEnumerable<LocalUsageSource> Candidates(
        HarnessDiscoveryContext context, IEnumerable<string> paths, bool supportsWsl = true)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wsl = new List<LocalUsageSource>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (path.Length >= 2 && (path[0] is '/' or '\\') && (path[1] is '/' or '\\'))
            {
                if (!supportsWsl || !WslLocalHomeResolver.TryParseWslLocalPath(
                        path, out var distro, out _, out var normalized)) continue;

                foreach (var home in context.WslHomes)
                {
                    if (!home.IsReachable || !distro.Equals(home.DistroName, StringComparison.OrdinalIgnoreCase)
                        || !WslLocalHomeResolver.TryParseWslLocalPath(home.HomePath, out _, out _, out var root)
                        || !(normalized.Equals(root, StringComparison.OrdinalIgnoreCase)
                            || normalized.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))) continue;
                    if (seen.Add(normalized)) wsl.Add(new(normalized, home.DistroName));
                    break;
                }
                continue;
            }

            if (!Path.IsPathFullyQualified(path)) continue;
            string full;
            try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { continue; }
            if (seen.Add(full)) yield return new(full, null);
        }
        foreach (var source in wsl) yield return source;
    }

    internal static IEnumerable<string> DefaultPaths(
        HarnessDiscoveryContext context, string? local, string[] localParts, string[]? wslParts)
    {
        if (!string.IsNullOrWhiteSpace(local))
            yield return WslLocalHomeResolver.CombinePath(local, localParts);
        if (wslParts is null) yield break;
        foreach (var home in context.WslHomes)
            if (home.IsReachable && !string.IsNullOrWhiteSpace(home.HomePath))
                yield return WslLocalHomeResolver.CombineHomePath(home.HomePath, wslParts);
    }

    internal static ValueTask<HarnessProbeResult> Probe(
        string id, HarnessDiscoveryContext context, IEnumerable<LocalUsageSource> sources,
        bool directory, CancellationToken cancellationToken, bool probeOnly = false)
    {
        var disabled = context.DisabledHarnesses.Contains(id);
        var metadata = probeOnly ? """{"collector":"probe_only"}""" : null;
        HarnessProbeResult? failure = null;
        if (!disabled)
        {
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source.Distro is not null && !OperatingSystem.IsWindows()) continue;
                var kind = source.Distro is null ? HarnessDiscoveryKind.LocalProbe : HarnessDiscoveryKind.WslProbe;
                try
                {
                    FileSystemInfo info = directory
                        ? new DirectoryInfo(source.FilePath) : new FileInfo(source.FilePath);
                    var attributes = info.Attributes;
                    if (attributes == (FileAttributes)(-1) || (attributes & FileAttributes.ReparsePoint) != 0
                        || ((attributes & FileAttributes.Directory) != 0) != directory) continue;
                    DateTimeOffset activity = info.LastWriteTimeUtc;
                    var state = !probeOnly && context.NowUtc - activity <= TimeSpan.FromMinutes(10)
                        ? HarnessInstallState.Active : HarnessInstallState.InstalledIdle;
                    return new(new HarnessProbeResult(id, source.Slot, state, kind, source.Platform,
                        source.Distro, HarnessFingerprints.HashLocator(source.FilePath), context.NowUtc,
                        activity, MetadataJson: metadata));
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failure ??= new(id, source.Slot, HarnessInstallState.Unavailable, kind, source.Platform,
                        source.Distro, null, context.NowUtc, ErrorCode: Error(ex), MetadataJson: metadata);
                }
            }
        }
        return new(failure ?? new HarnessProbeResult(id, "windows",
            disabled ? HarnessInstallState.Disabled : HarnessInstallState.NotInstalled,
            HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, context.NowUtc,
            MetadataJson: metadata));
    }

    internal static string Error(Exception ex) =>
        ex is UnauthorizedAccessException ? "access_denied" : "io_error";

    internal static HarnessCollectResult Empty(string id, HarnessCollectContext context) =>
        new(id, context.Probe.InstanceSlot, 0, 0, 0, 0, 0, 0);
}

// A dirty checkpoint remains authoritative even when its file leaves the 64-entry read cache.
internal sealed class LocalUsageCheckpoints(string id, TimeSpan interval) : IAsyncDisposable
{
    private readonly Dictionary<string, (HarnessCheckpoint? Value, long Use)> _cache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HarnessCheckpoint> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private IHarnessUsageStore? _store;
    private DateTimeOffset _dirtySince;
    private long _use;

    internal int Count => _cache.Count;

    private void Remember(string path, HarnessCheckpoint? value)
    {
        _cache[path] = (value, ++_use);
        if (_cache.Count > 64)
            _cache.Remove(_cache.MinBy(static entry => entry.Value.Use).Key);
    }

    internal async ValueTask<HarnessCheckpoint?> ReadAsync(
        IHarnessUsageStore store, string path, CancellationToken cancellationToken)
    {
        HarnessCheckpoint? value;
        if (_cache.TryGetValue(path, out var entry)) value = entry.Value;
        else if (_dirty.TryGetValue(path, out var pending)) value = pending;
        else value = await store.GetCheckpointAsync(id, path, cancellationToken).ConfigureAwait(false);
        Remember(path, value);
        return value;
    }

    internal async Task<HarnessCollectResult> PublishAsync(
        HarnessCollectContext context, List<HarnessUsageEvent> events, List<HarnessCheckpoint> updates,
        string? error, CancellationToken cancellationToken)
    {
        // Never expose a cursor (including on shutdown) before the corresponding events are durable.
        var written = events.Count == 0 ? null
            : await context.Store.UpsertUsageEventsAsync(events, cancellationToken).ConfigureAwait(false);
        if (updates.Count != 0)
        {
            _store = context.Store;
            if (_dirty.Count == 0) _dirtySince = context.NowUtc;
            foreach (var update in updates)
            {
                Remember(update.SourcePath, update);
                _dirty[update.SourcePath] = update;
            }
        }

        var flushed = 0;
        if (_dirty.Count != 0 && context.NowUtc - _dirtySince >= interval)
        {
            await context.Store.UpsertCheckpointsAsync(_dirty.Values.ToArray(), cancellationToken)
                .ConfigureAwait(false);
            flushed = _dirty.Count;
            _dirty.Clear();
        }
        return new(id, context.Probe.InstanceSlot, events.Count, written?.InsertedCount ?? 0,
            written?.SupersededCount ?? 0, written?.CorroborationOnlyCount ?? 0,
            written?.DuplicateCount ?? 0, flushed,
            events.Count == 0 ? null : events.Max(static e => e.ObservedAt), error);
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not { } store || _dirty.Count == 0) return;
        var pending = _dirty.Values.ToArray();
        _dirty.Clear();
        var timeout = TimeSpan.FromMilliseconds(750);
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        try
        {
            await Task.Run(() => store.UpsertCheckpointsAsync(pending, token), token)
                .WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (Exception) { /* Best effort. Durable event keys make a replay safe. */ }
    }
}

// Both logs publish only newline boundaries. Their parsers own the format-specific cursor.
internal readonly record struct LocalTailResult(long Offset, string Cursor, long BytesRead);

internal sealed class LocalUsageTail(
    string id, bool directory, TimeSpan fullInterval, TimeSpan hotWindow, TimeSpan flushInterval,
    Func<long> clock, Func<DateTimeOffset> utcNow)
{
    private const int IdentitySampleBytes = 256;

    internal delegate Task<LocalTailResult> ReadAppend(
        FileStream stream, LocalUsageSource source, DateTime lastWriteUtc, HarnessCheckpoint? previous,
        List<HarnessUsageEvent> events, CancellationToken cancellationToken);

    private readonly ConcurrentDictionary<string, SourceFileTiering> _tiers = new(StringComparer.OrdinalIgnoreCase);
    private readonly LocalUsageCheckpoints _checkpoints = new(id, flushInterval);
    internal int CachedSessionCount => _checkpoints.Count;
    internal long LastBytesRead { get; private set; }
    internal int LastFullRounds { get; private set; }

    internal void Name(string path)
    {
        if (directory && !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return;
        var root = directory ? Path.GetDirectoryName(path) : path;
        if (root is not null && _tiers.TryGetValue(root, out var tier)) tier.Name(path);
    }

    internal async Task<HarnessCollectResult> CollectAsync(
        HarnessCollectContext context, IEnumerable<LocalUsageSource> sources,
        bool tiering, ReadAppend read, CancellationToken cancellationToken)
    {
        LastBytesRead = 0;
        LastFullRounds = 0;
        if (context.Probe.InstallState is not (HarnessInstallState.Active or HarnessInstallState.InstalledIdle))
            return LocalUsageSource.Empty(id, context);

        var events = new List<HarnessUsageEvent>();
        var updates = new List<HarnessCheckpoint>();
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? error = null;
        try
        {
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source.Distro is not null && !OperatingSystem.IsWindows()) continue;
                var root = source.FilePath;
                roots.Add(root);
                var tier = _tiers.GetOrAdd(root, _ => new SourceFileTiering(fullInterval, hotWindow));
                if (context.FullScan || !tiering) tier.RequireFull();
                var started = clock();
                var round = tier.Begin(started);
                if (!round.Full && tier.HotFiles.Count == 0 && round.Named.Count == 0) continue;
                var seen = round.Full ? new List<SourceFileSeen>() : null;
                if (round.Full) LastFullRounds++;
                try
                {
                    var folder = directory ? root : Path.GetDirectoryName(root);
                    if (folder is null || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                    {
                        tier.RequireFull();
                        continue;
                    }
                    IEnumerable<string> paths = round.Full
                        ? FullPaths(root)
                        : tier.HotFiles.Keys.Union(round.Named, StringComparer.OrdinalIgnoreCase);
                    foreach (var path in paths)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var before = events.Count;
                        try
                        {
                            var file = new FileInfo(path);
                            var attributes = file.Attributes;
                            if (attributes == (FileAttributes)(-1)
                                || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                            {
                                if (!round.Full) tier.RequireFull();
                                continue;
                            }
                            var unfinished = await ReadFileAsync(context, source with { FilePath = path },
                                file.LastWriteTimeUtc, tier, read, events, updates, cancellationToken).ConfigureAwait(false);
                            seen?.Add(new(path, file.LastWriteTimeUtc, unfinished));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            events.RemoveRange(before, events.Count - before);
                            tier.RequireFull();
                            seen?.Add(new(path, DateTime.MinValue, true));
                            error ??= LocalUsageSource.Error(ex);
                        }
                    }
                    if (seen is not null)
                        tier.CompleteFull(started, utcNow().UtcDateTime, seen, completedMilliseconds: clock());
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
                {
                    tier.RequireFull();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    tier.Fail();
                    error ??= LocalUsageSource.Error(ex);
                }
            }
            foreach (var old in _tiers.Keys)
                if (!roots.Contains(old)) _tiers.TryRemove(old, out _);
            return await _checkpoints.PublishAsync(context, events, updates, error, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            foreach (var tier in _tiers.Values) tier.Fail();
            throw;
        }
    }

    private IEnumerable<string> FullPaths(string root)
    {
        if (!directory) return [root];
        return Directory.EnumerateFiles(root, "*.jsonl", new EnumerationOptions
        {
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        });
    }

    private async Task<bool> ReadFileAsync(
        HarnessCollectContext context, LocalUsageSource source, DateTime modified,
        SourceFileTiering tier, ReadAppend read, List<HarnessUsageEvent> events,
        List<HarnessCheckpoint> updates, CancellationToken cancellationToken)
    {
        var path = source.FilePath;
        var previous = await _checkpoints.ReadAsync(context.Store, path, cancellationToken).ConfigureAwait(false);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, FileOptions.Asynchronous);
        var length = stream.Length;
        string? head = null;
        var reset = previous is not null && (length < previous.ByteOffset
            // A same-size Continue rewrite can change only the unsampled middle.
            || (id == HarnessIds.ContinueDev && previous.ByteOffset > 2 * IdentitySampleBytes
                && length == previous.FileLength && modified != previous.LastWriteUtc.UtcDateTime)
            || previous.FileIdentity != Identity(stream, previous.ByteOffset, ref head));
        if (reset)
        {
            previous = null;
            head = null;
        }
        var offset = previous?.ByteOffset ?? 0;
        if (length == offset && !reset) return false;

        stream.Position = offset;
        var before = events.Count;
        var result = await read(stream, source, modified, previous, events, cancellationToken).ConfigureAwait(false);
        LastBytesRead += result.BytesRead;
        if (result.Offset > offset || reset)
        {
            updates.Add(new(id, path, result.Offset, length, modified,
                Identity(stream, result.Offset, ref head), result.Cursor,
                (previous?.RecordsSeen ?? 0) + events.Count - before, true, context.NowUtc));
            if (result.Offset > offset) tier.MarkRead(path);
        }
        return result.Offset < length;
    }

    private string Identity(FileStream stream, long offset, ref string? fullHead)
    {
        // Hash only committed bytes. Appending to a short file must not alter the old head.
        var size = (int)Math.Min(IdentitySampleBytes, offset);
        Span<byte> bytes = stackalloc byte[size];
        var head = fullHead;
        if (head is null)
        {
            stream.Position = 0;
            stream.ReadExactly(bytes);
            LastBytesRead += size;
            head = Convert.ToHexString(SHA256.HashData(bytes));
            if (size == IdentitySampleBytes) fullHead = head;
        }
        var tail = head;
        if (offset > size)
        {
            stream.Position = offset - size;
            stream.ReadExactly(bytes);
            LastBytesRead += size;
            tail = Convert.ToHexString(SHA256.HashData(bytes));
        }
        return FormattableString.Invariant($"v1:{head}:{tail}:{offset}");
    }

    internal ValueTask DisposeAsync() => _checkpoints.DisposeAsync();
}

public sealed class ContinueCollectorOptions
{
    public IReadOnlyList<string>? DataDirectoryOverrides { get; init; }
    public bool ColdFileTiering { get; set; } = true;
    public Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan FullScanInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan HotWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed class ContinueCollector : IHarnessCollector
{
    private static readonly string[] RecordIdFields = ["eventId", "interactionId", "completionId", "requestId", "id"];

    private readonly record struct ParsedContinueLine(HarnessUsageEvent Event, string LegacyKey, long Offset);

    private readonly record struct LegacyContinueRow(
        string ExecutionHarnessId,
        string SessionId,
        DateTimeOffset ObservedAt,
        string ModelNormalized,
        string BillingProviderId,
        long FreshInputTokens,
        long CachedInputTokens,
        long CacheWrite5mTokens,
        long CacheWrite1hTokens,
        long OutputTokens,
        long ReasoningOutputTokens,
        double? CostUsd);

    private readonly ContinueCollectorOptions _options;
    private readonly LocalUsageTail _tail;

    public ContinueCollector(ContinueCollectorOptions? options = null)
    {
        _options = options ?? new();
        _tail = new(HarnessId, true, _options.FullScanInterval, _options.HotWindow,
            _options.CheckpointFlushInterval, _options.MonotonicMilliseconds, _options.UtcNow);
    }

    public string HarnessId => HarnessIds.ContinueDev;
    public string DisplayName => "Continue";
    public HarnessSourceTier SourceTier => HarnessSourceTier.WrapperHarnessTurn;
    public bool SupportsWsl => true;
    internal long LastBytesRead => _tail.LastBytesRead;
    internal int CachedSessionCount => _tail.CachedSessionCount;
    internal int LastFullRounds => _tail.LastFullRounds;
    internal long SkippedLines { get; private set; }
    internal void Name(string path) => _tail.Name(path);

    private IEnumerable<LocalUsageSource> Sources(HarnessDiscoveryContext context) =>
        LocalUsageSource.Candidates(context, _options.DataDirectoryOverrides is { Count: > 0 } dirs
            ? dirs : LocalUsageSource.DefaultPaths(context, context.UserProfileDirectory,
                [".continue", "dev_data"], [".continue", "dev_data"]));

    public ValueTask<HarnessProbeResult> ProbeAsync(
        HarnessDiscoveryContext context, CancellationToken cancellationToken = default) =>
        LocalUsageSource.Probe(HarnessId, context, Sources(context), directory: true, cancellationToken);

    public Task<HarnessCollectResult> CollectOnceAsync(
        HarnessCollectContext context, CancellationToken cancellationToken = default) =>
        _tail.CollectAsync(context, Sources(context.Discovery), _options.ColdFileTiering,
            (stream, source, _, previous, events, token) =>
                ReadAppendAsync(context.Store, stream, source, previous, events, token),
            cancellationToken);

    private async Task<LocalTailResult> ReadAppendAsync(
        IHarnessUsageStore store, FileStream stream, LocalUsageSource source, HarnessCheckpoint? previous,
        List<HarnessUsageEvent> events, CancellationToken cancellationToken)
    {
        const int limit = 1_048_576;
        var hash = HarnessFingerprints.HashLocator(source.FilePath);
        var session = Path.GetFileNameWithoutExtension(source.FilePath);
        var offset = previous?.ByteOffset ?? 0;
        var position = offset;
        var end = stream.Length;
        var discard = false;
        long bytes = 0;
        var parsed = new List<ParsedContinueLine>();
        while (position < end)
        {
            // With equal line and chunk limits, a full chunk without LF would otherwise
            // be read forever. Allow the reader one lookahead byte at that boundary.
            var batch = await SharedJsonlReader.ReadCompleteLinesAsync(stream, position,
                maxBytesToRead: limit, maxLineBytes: limit, discardLeadingOversizedLine: discard,
                cancellationToken, captureContinuityProof: false, previousContinuityFingerprint: null)
                .ConfigureAwait(false);
            bytes += stream.Position - position;
            if (batch.NextOffset == position && stream.Position == position + limit && stream.Position < end)
            {
                batch = await SharedJsonlReader.ReadCompleteLinesAsync(stream, position,
                    limit + 1, limit, false, cancellationToken, false, null).ConfigureAwait(false);
                bytes += stream.Position - position;
            }
            SkippedLines += batch.SkippedOversizedLines + batch.SkippedNonTokenOversizedLines;
            for (var i = 0; i < batch.Lines.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var usage = ParseLine(batch.Lines[i], batch.LineEndOffsets[i], hash, source, session);
                if (usage is { } lineEvent) parsed.Add(lineEvent);
                else SkippedLines++;
            }

            if (batch.NextOffset <= position) break;
            position = batch.NextOffset;
            discard = batch.IsDiscardingOversizedLine;
            if (!discard) offset = position;
            if (batch.HasIncompleteTail && stream.Position >= end) break;
        }

        if (parsed.Count > 0)
        {
            var legacyRows = await LoadLegacyRowsAsync(store, parsed, cancellationToken).ConfigureAwait(false);
            foreach (var item in parsed)
            {
                if (legacyRows.TryGetValue(item.LegacyKey, out var persisted) && MatchesLegacy(persisted, item.Event))
                {
                    events.Add(item.Event with
                    {
                        EventKey = item.LegacyKey,
                        TurnId = FormattableString.Invariant($"offset:{item.Offset}")
                    });
                }
                else
                {
                    events.Add(item.Event);
                }
            }
        }

        return new(offset, FormattableString.Invariant($"offset:{offset}"), bytes);
    }

    private ParsedContinueLine? ParseLine(
        string line, long offset, string hash, LocalUsageSource source, string fallbackSession)
    {
        try
        {
            using var document = JsonDocument.Parse(line.TrimStart('\uFEFF'));
            var row = document.RootElement;
            if (row.ValueKind != JsonValueKind.Object
                || !Count(row, "promptTokens", out var input)
                || !Count(row, "completionTokens", out var output)
                || !row.TryGetProperty("timestamp", out var ts) || !Timestamp(ts, out var time)) return null;
            var model = Text(row, "model");
            var modelNormalized = HarnessFingerprints.NormalizeModel(model);
            var billingProviderId = BillingProviderIds.Resolve(Text(row, "provider"), model);
            var sessionId = Text(row, "sessionId") ?? fallbackSession;
            decimal? costUsd = row.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number
                && cost.TryGetDecimal(out var amount) && amount >= 0 ? amount : null;
            var tokens = HarnessTokenBreakdown.FromDisaggregatedUsage(input, 0, 0, 0, output);
            var identity = MeteringIdentity(
                sessionId, time, tokens, modelNormalized, billingProviderId, costUsd, SourceRecordId(row));
            var legacyKey = FormattableString.Invariant($"continue_dev:{source.Slot}:{hash[..16]}:{offset}");
            var usage = new HarnessUsageEvent
            {
                HarnessId = HarnessId,
                HarnessSourceTier = SourceTier,
                EventKey = $"{legacyKey}:{identity}",
                SessionId = sessionId,
                TurnId = FormattableString.Invariant($"offset:{offset}:{identity}"),
                ObservedAt = time,
                ModelRaw = model,
                ModelNormalized = modelNormalized,
                BillingProviderId = billingProviderId,
                BillingMode = BillingMode.Unknown,
                FreshInputTokens = tokens.FreshInputTokens,
                OutputTokens = tokens.OutputTokens,
                CostUsd = costUsd,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = source.Platform,
                SourceLocatorHash = hash,
                SourcePosition = FormattableString.Invariant($"bytes:{offset}")
            };
            return new ParsedContinueLine(usage, legacyKey, offset);
        }
        catch (JsonException) { return null; }
    }

    private static string MeteringIdentity(
        string sessionId,
        DateTimeOffset observedAt,
        HarnessTokenBreakdown tokens,
        string modelNormalized,
        string billingProviderId,
        decimal? costUsd,
        string? sourceRecordId)
    {
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"continue:v1|{sessionId.Trim().ToLowerInvariant()}|{observedAt.UtcTicks}|{tokens.FreshInputTokens}|{tokens.OutputTokens}|{modelNormalized}|{billingProviderId}|{FormatCost(costUsd)}|{sourceRecordId ?? string.Empty}");
        return HarnessFingerprints.ComputeSha256Hex(payload)[..16];
    }

    private static string FormatCost(decimal? cost)
    {
        if (cost is not { } value) return string.Empty;
        var text = value.ToString("G29", CultureInfo.InvariantCulture);
        if (text.Contains('.')) text = text.TrimEnd('0').TrimEnd('.');
        return text;
    }

    private static string? SourceRecordId(JsonElement row)
    {
        foreach (var name in RecordIdFields)
        {
            var value = Text(row, name);
            if (value is null || value.Length > 128 || HasControlCharacter(value)) continue;
            return $"{name}:{value}";
        }
        return null;
    }

    private static bool HasControlCharacter(string value)
    {
        foreach (var ch in value)
            if (char.IsControl(ch)) return true;
        return false;
    }

    private static async Task<Dictionary<string, LegacyContinueRow>> LoadLegacyRowsAsync(
        IHarnessUsageStore store, List<ParsedContinueLine> parsed, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, LegacyContinueRow>(StringComparer.Ordinal);
        if (parsed.Count == 0 || store is not HarnessUsageStore concrete || !File.Exists(concrete.DatabasePath))
            return result;

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = concrete.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA query_only=ON;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var check = connection.CreateCommand())
            {
                check.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'harness_usage_events';";
                if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                    return result;
            }

            await using var query = connection.CreateCommand();
            query.CommandText = """
                SELECT event_key, harness_id, inner_harness_id, session_id, observed_at,
                       model_normalized, billing_provider_id,
                       input_tokens, cached_input_tokens, cache_write_5m_tokens, cache_write_1h_tokens,
                       output_tokens, reasoning_output_tokens, cost_usd
                FROM harness_usage_events
                WHERE event_key IN (SELECT value FROM json_each($keys));
                """;
            var keysParam = query.Parameters.Add("$keys", SqliteType.Text);

            const int chunkSize = 512;
            for (var start = 0; start < parsed.Count; start += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(chunkSize, parsed.Count - start);
                var keys = new string[count];
                for (var i = 0; i < count; i++) keys[i] = parsed[start + i].LegacyKey;
                keysParam.Value = JsonSerializer.Serialize(keys);

                await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var eventKey = reader.GetString(0);
                    var harnessId = reader.GetString(1);
                    var innerHarnessId = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var executionHarnessId = string.IsNullOrWhiteSpace(innerHarnessId) ? harnessId : innerHarnessId;
                    var observedAt = DateTimeOffset.Parse(
                        reader.GetString(4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    result[eventKey] = new LegacyContinueRow(
                        executionHarnessId,
                        reader.GetString(3),
                        observedAt,
                        reader.IsDBNull(5) ? "unknown" : reader.GetString(5),
                        reader.GetString(6),
                        reader.GetInt64(7),
                        reader.GetInt64(8),
                        reader.GetInt64(9),
                        reader.GetInt64(10),
                        reader.GetInt64(11),
                        reader.GetInt64(12),
                        reader.IsDBNull(13) ? null : reader.GetDouble(13));
                }
            }
        }
        catch (SqliteException) when (!File.Exists(concrete.DatabasePath))
        {
            return result;
        }

        return result;
    }

    private static bool MatchesLegacy(LegacyContinueRow persisted, HarnessUsageEvent candidate) =>
        string.Equals(persisted.ExecutionHarnessId, HarnessIds.ContinueDev, StringComparison.Ordinal)
        && string.Equals(persisted.SessionId, candidate.SessionId.Trim(), StringComparison.OrdinalIgnoreCase)
        && persisted.ObservedAt == candidate.ObservedAt
        && persisted.FreshInputTokens == candidate.FreshInputTokens
        && persisted.CachedInputTokens == candidate.CachedInputTokens
        && persisted.CacheWrite5mTokens == candidate.CacheWrite5mTokens
        && persisted.CacheWrite1hTokens == candidate.CacheWrite1hTokens
        && persisted.OutputTokens == candidate.OutputTokens
        && persisted.ReasoningOutputTokens == candidate.ReasoningOutputTokens
        && string.Equals(persisted.ModelNormalized, candidate.ModelNormalized ?? "unknown", StringComparison.Ordinal)
        && string.Equals(persisted.BillingProviderId, candidate.BillingProviderId, StringComparison.Ordinal)
        && SameCost(persisted.CostUsd, candidate.CostUsd);

    private static bool SameCost(double? persisted, decimal? candidate)
    {
        if (persisted is not { } stored) return !candidate.HasValue;
        if (candidate is not { } value) return false;
        return stored.Equals(Convert.ToDouble(value, CultureInfo.InvariantCulture));
    }

    private static bool Count(JsonElement row, string name, out long count)
    {
        count = 0;
        return row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt64(out count) && count >= 0;
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            && field.GetString()?.Trim() is { Length: > 0 } value ? value : null;

    private static bool Timestamp(JsonElement field, out DateTimeOffset value)
    {
        value = default;
        if (field.ValueKind == JsonValueKind.String)
        {
            if (!field.TryGetDateTime(out var date)) return false;
            value = date.Kind == DateTimeKind.Unspecified
                ? new DateTimeOffset(date, TimeSpan.Zero) : new DateTimeOffset(date).ToUniversalTime();
            return true;
        }
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var epoch)
            || epoch is < 0 or > 253402300799999) return false;
        value = epoch < 100_000_000_000
            ? DateTimeOffset.FromUnixTimeSeconds(epoch) : DateTimeOffset.FromUnixTimeMilliseconds(epoch);
        return true;
    }

    public ValueTask DisposeAsync() => _tail.DisposeAsync();
}

public sealed class GooseCollectorOptions
{
    public string? DatabasePathOverride { get; init; }
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed class GooseCollector : IHarnessCollector
{
    private readonly record struct Baseline(long i, long o, long c, long u);

    private readonly GooseCollectorOptions _options;
    private readonly LocalUsageCheckpoints _checkpoints;
    private readonly Dictionary<string, (SqliteFileSignature Signature, string? Error)> _signatures =
        new(StringComparer.OrdinalIgnoreCase);

    public GooseCollector(GooseCollectorOptions? options = null)
    {
        _options = options ?? new();
        _checkpoints = new(HarnessId, _options.CheckpointFlushInterval);
    }

    public string HarnessId => HarnessIds.Goose;
    public string DisplayName => "Goose";
    public HarnessSourceTier SourceTier => HarnessSourceTier.WrapperHarnessTurn;
    public bool SupportsWsl => true;
    internal long SqliteOpenCount { get; private set; }
    internal long SkippedRows { get; private set; }

    private IEnumerable<LocalUsageSource> Sources(HarnessDiscoveryContext context) =>
        LocalUsageSource.Candidates(context, !string.IsNullOrWhiteSpace(_options.DatabasePathOverride)
            ? [_options.DatabasePathOverride]
            : LocalUsageSource.DefaultPaths(context, context.RoamingAppDataDirectory,
                ["Block", "goose", "data", "sessions", "sessions.db"],
                [".local", "share", "goose", "sessions", "sessions.db"]));

    public ValueTask<HarnessProbeResult> ProbeAsync(
        HarnessDiscoveryContext context, CancellationToken cancellationToken = default) =>
        LocalUsageSource.Probe(HarnessId, context, Sources(context), directory: false, cancellationToken);

    public async Task<HarnessCollectResult> CollectOnceAsync(
        HarnessCollectContext context, CancellationToken cancellationToken = default)
    {
        if (context.Probe.InstallState is not (HarnessInstallState.Active or HarnessInstallState.InstalledIdle))
            return LocalUsageSource.Empty(HarnessId, context);

        var events = new List<HarnessUsageEvent>();
        var updates = new List<HarnessCheckpoint>();
        var changed = new List<(string Path, SqliteFileSignature Signature)>();
        string? error = null;
        foreach (var source in Sources(context.Discovery))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Distro is not null && !OperatingSystem.IsWindows()) continue;
            var path = source.FilePath;
            var before = events.Count;
            SqliteFileSignature? signature = null;
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    _signatures.Remove(path);
                    continue;
                }
                signature = SqliteFileSignature.Capture(path);
                if (signature is null)
                {
                    error ??= "signature_unstable";
                    continue;
                }
                if (_signatures.TryGetValue(path, out var known) && known.Signature == signature
                    && (!context.FullScan || known.Error is not null))
                {
                    error ??= known.Error;
                    continue;
                }

                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 1
                }.ToString());
                SqliteOpenCount++;
                connection.Open();
                using var transaction = connection.BeginTransaction(deferred: true);
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                if (!SupportedSchema(command))
                {
                    _signatures[path] = (signature, "unsupported_schema");
                    error = "unsupported_schema";
                    continue;
                }

                var checkpoint = await _checkpoints.ReadAsync(context.Store, path, cancellationToken)
                    .ConfigureAwait(false);
                var cursor = ReadSessions(command, source, checkpoint, events, cancellationToken);
                transaction.Commit();
                if (cursor != checkpoint?.CursorToken || events.Count > before)
                {
                    updates.Add(new(HarnessId, path, 0, file.Length, file.LastWriteTimeUtc, null, cursor,
                        (checkpoint?.RecordsSeen ?? 0) + events.Count - before, true, context.NowUtc));
                }
                changed.Add((path, signature));
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
                                       or JsonException or InvalidCastException or FormatException or OverflowException)
            {
                events.RemoveRange(before, events.Count - before);
                if (signature is not null && ex is SqliteException { SqliteErrorCode: 1 or 26 })
                    _signatures[path] = (signature, "unsupported_schema");
                error ??= ex switch
                {
                    UnauthorizedAccessException => "access_denied",
                    SqliteException { SqliteErrorCode: 1 or 26 } => "unsupported_schema",
                    _ => "sqlite_read_failed"
                };
            }
        }

        if (error is not null && updates.Count == 0)
            return LocalUsageSource.Empty(HarnessId, context) with { ErrorCode = error };
        var result = await _checkpoints.PublishAsync(context, events, updates, error, cancellationToken)
            .ConfigureAwait(false);
        foreach (var (path, signature) in changed) _signatures[path] = (signature, null);
        return result;
    }

    private static bool SupportedSchema(SqliteCommand command)
    {
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='sessions'";
        if (command.ExecuteScalar() is null) return false;
        command.CommandText = "PRAGMA table_info(sessions)";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var name = reader.GetString(1).ToLowerInvariant();
            var type = reader.GetString(2).ToUpperInvariant();
            if (name switch
            {
                "id" => type == "TEXT" && reader.GetInt32(5) == 1,
                "model" or "provider" or "created_at" or "updated_at" => type == "TEXT",
                "input_tokens" or "output_tokens" or "cached_input_tokens" =>
                    type == "INTEGER" && reader.GetInt32(3) == 1,
                _ => false
            }) columns.Add(name);
        }
        return columns.Count == 8;
    }

    private string ReadSessions(
        SqliteCommand command, LocalUsageSource source, HarnessCheckpoint? checkpoint,
        List<HarnessUsageEvent> events, CancellationToken cancellationToken)
    {
        var previous = checkpoint?.CursorToken is { } json
            ? JsonSerializer.Deserialize<Dictionary<string, Baseline>>(json) : null;
        var snapshot = new Dictionary<string, Baseline>(StringComparer.Ordinal);
        var hash = HarnessFingerprints.HashLocator(source.FilePath);
        var ordinal = checkpoint?.RecordsSeen ?? 0;
        command.CommandText = """
            SELECT id, model, provider, input_tokens, output_tokens, cached_input_tokens, created_at, updated_at
            FROM sessions ORDER BY rowid
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.GetValue(0) is not string id || string.IsNullOrWhiteSpace(id))
            {
                SkippedRows++;
                continue;
            }
            var prior = default(Baseline);
            var hasPrior = previous is not null && previous.TryGetValue(id, out prior);
            var timestamp = reader.IsDBNull(7) ? reader.GetValue(6) : reader.GetValue(7);
            if (reader.GetValue(3) is not long input || input < 0
                || reader.GetValue(4) is not long output || output < 0
                || reader.GetValue(5) is not long cached || cached < 0
                || timestamp is not string updated
                || !DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
            {
                // A malformed intermediate row must not erase an already counted baseline.
                if (hasPrior) snapshot[id] = prior;
                SkippedRows++;
                continue;
            }
            snapshot[id] = new(input, output, cached, time.UtcTicks);
            if (input < prior.i || output < prior.o || cached < prior.c) prior = default;
            var tokens = HarnessTokenBreakdown.FromDisaggregatedUsage(
                input - prior.i, cached - prior.c, 0, 0, output - prior.o);
            if (tokens.IsZero) continue;

            var model = reader.GetValue(1) as string;
            var delta = HarnessFingerprints.ComputeSha256Hex(FormattableString.Invariant(
                $"{tokens.FreshInputTokens}:{tokens.OutputTokens}:{tokens.CachedInputTokens}"))[..16];
            events.Add(new HarnessUsageEvent
            {
                EventKey = $"goose:{source.Slot}:{id}:{time.UtcTicks}:{delta}",
                HarnessId = HarnessId,
                HarnessSourceTier = SourceTier,
                SessionId = id,
                TurnId = $"{updated}:{++ordinal}",
                ObservedAt = time,
                IngestedAt = _options.UtcNow(),
                ModelRaw = model,
                ModelNormalized = HarnessFingerprints.NormalizeModel(model),
                BillingProviderId = BillingProviderIds.Resolve(reader.GetValue(2) as string, model),
                BillingMode = BillingMode.Unknown,
                FreshInputTokens = tokens.FreshInputTokens,
                CachedInputTokens = tokens.CachedInputTokens,
                OutputTokens = tokens.OutputTokens,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = source.Platform,
                SourceLocatorHash = hash,
                SourcePosition = $"session:{id}:delta:{updated}"
            });
        }
        return JsonSerializer.Serialize(snapshot);
    }

    public ValueTask DisposeAsync() => _checkpoints.DisposeAsync();
}

public sealed class ProbeOnlyHarnessCollector(
    string harnessId, string displayName, HarnessSourceTier sourceTier, bool supportsWsl,
    IReadOnlyList<string>? candidateDirectoryOverrides = null) : IHarnessCollector
{
    public string HarnessId { get; } = harnessId;
    public string DisplayName { get; } = displayName;
    public HarnessSourceTier SourceTier { get; } = sourceTier;
    public bool SupportsWsl { get; } = supportsWsl;

    public ValueTask<HarnessProbeResult> ProbeAsync(
        HarnessDiscoveryContext context, CancellationToken cancellationToken = default)
    {
        IEnumerable<string> paths = candidateDirectoryOverrides ?? (HarnessId switch
        {
            HarnessIds.Windsurf => LocalUsageSource.DefaultPaths(context, context.RoamingAppDataDirectory,
                ["Windsurf", "User", "globalStorage"], null),
            HarnessIds.CopilotCli => LocalUsageSource.DefaultPaths(context, context.UserProfileDirectory,
                [".copilot", "session-state"], [".copilot", "session-state"]),
            _ => Array.Empty<string>()
        });
        return LocalUsageSource.Probe(HarnessId, context,
            LocalUsageSource.Candidates(context, paths, SupportsWsl), directory: true,
            cancellationToken, probeOnly: true);
    }

    public Task<HarnessCollectResult> CollectOnceAsync(
        HarnessCollectContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(LocalUsageSource.Empty(HarnessId, context));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
