using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TokenScope.Core.IO;

namespace TokenScope.Core.Harnesses.Collectors;

public sealed class GeminiCliCollectorOptions
{
    public IReadOnlyList<string>? TmpRootOverrides { get; init; }
    public bool ReadEnvironmentOverrides { get; init; } = true;
    public bool ColdFileTiering { get; set; } = true;
    public Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan FullScanInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan HotWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
}

internal sealed record GeminiUsageRecord(string MessageId, DateTimeOffset Timestamp, string? ModelRaw,
    long FreshInput, long CachedInput, long OutputTokens, long ReasoningOutput, long TotalTokens, bool Exact)
{
    internal int Ordinal { get; init; }
    internal string? ResponseId { get; init; }
}

internal readonly record struct GeminiSessionParseResult(bool Completed, int RecordsSeen, int Skipped, string? SessionId);

public sealed class GeminiCliCollector : IHarnessCollector
{
    private sealed record Snapshot(int Count, string? LastId, long PrefixLength, string? PrefixIdentity,
        ImmutableDictionary<string, JsonlMessage>? Messages = null);
    private sealed record Change(HarnessCheckpoint Checkpoint, Snapshot Parsed);
    private readonly GeminiCliCollectorOptions _options;
    private readonly NativeLedgerBuffer _buffer;
    private readonly NativeLedgerCache<string, Snapshot> _sessions = new();
    private readonly ConcurrentDictionary<string, SourceFileTiering> _tiers = new(StringComparer.OrdinalIgnoreCase);

    public GeminiCliCollector(GeminiCliCollectorOptions? options = null)
    {
        _options = options ?? new();
        MonotonicMilliseconds = _options.MonotonicMilliseconds;
        _buffer = new(HarnessId, _options.CheckpointFlushInterval);
    }

    public string HarnessId => HarnessIds.GeminiCli;
    public string DisplayName => "Gemini CLI";
    public HarnessSourceTier SourceTier => HarnessSourceTier.NativeResponseLedger;
    public bool SupportsWsl => true;
    internal Func<long> MonotonicMilliseconds { get; set; }
    internal int CachedSessionCount => _sessions.Count;
    internal long DirectoryScanCount { get; private set; }
    internal long SkippedMessages { get; private set; }
    internal long LastJsonlBytesRead { get; private set; }
    internal bool IsUnfinished(string path) => IsJsonl(path)
        ? _unfinishedJsonl.Contains(path)
        : _tiers.Values.Any(tier => tier.TryGetListed(path, out var listed) && listed.Unfinished);
    private readonly HashSet<string> _unfinishedJsonl = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsJsonl(string path) => path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
    private static bool IsChatFile(string name) => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || IsJsonl(name);

    private IEnumerable<NativeLedgerSource> Sources(HarnessDiscoveryContext context)
    {
        if (_options.TmpRootOverrides is { Count: > 0 } roots)
        {
            foreach (var root in roots.Where(NativeLedgerSource.IsLocal)) yield return new(root);
            yield break;
        }
        var configured = _options.ReadEnvironmentOverrides ? Environment.GetEnvironmentVariable("GEMINI_CLI_HOME") : null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (NativeLedgerSource.IsLocal(configured)) yield return new(Path.Combine(configured, "tmp"));
        }
        else if (context.UserProfileDirectory is { } profile && NativeLedgerSource.IsLocal(profile))
            yield return new(Path.Combine(profile, ".gemini", "tmp"));
        foreach (var home in context.WslHomes.Where(NativeLedgerSource.ValidHome))
            yield return new(WslLocalHomeResolver.CombinePath(home.HomePath, ".gemini", "tmp"), home.DistroName);
    }

    public ValueTask<HarnessProbeResult> ProbeAsync(HarnessDiscoveryContext context, CancellationToken cancellationToken = default)
        => NativeLedgerSource.Probe(HarnessId, Sources(context), context, true, cancellationToken);

    internal void Name(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return;
        foreach (var (root, tier) in _tiers)
        {
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative)) continue;
            var parts = relative.Split(Path.DirectorySeparatorChar);
            if (parts.Length is 3 or 4 && parts[0] is not ("." or "..") &&
                parts[1].Equals("chats", StringComparison.OrdinalIgnoreCase) &&
                (parts.Length == 4 || parts[2].StartsWith("session-", StringComparison.OrdinalIgnoreCase)) &&
                IsChatFile(parts[^1]))
                tier.Name(WslLocalHomeResolver.CombinePath(root, parts));
        }
    }

    public async Task<HarnessCollectResult> CollectOnceAsync(HarnessCollectContext context, CancellationToken cancellationToken = default)
    {
        LastJsonlBytesRead = 0;
        if (context.Probe.InstallState is not (HarnessInstallState.Active or HarnessInstallState.InstalledIdle))
            return _buffer.Empty(context);

        var events = new List<HarnessUsageEvent>();
        var changes = new List<Change>();
        string? error = null;
        try
        {
            foreach (var source in Sources(context.Discovery).DistinctBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_tiers.TryGetValue(source.Path, out var tier))
                {
                    if (!Directory.Exists(source.Path)) continue;
                    tier = new(_options.FullScanInterval, _options.HotWindow, unlistedNameForcesFull: false);
                    _tiers[source.Path] = tier;
                }
                var started = MonotonicMilliseconds();
                if (context.FullScan || !_options.ColdFileTiering) tier.RequireFull();
                var round = tier.Begin(started);
                IEnumerable<string> files;
                try
                {
                    if (round.Full)
                    {
                        DirectoryScanCount++;
                        files = Enumerate(source.Path, cancellationToken);
                    }
                    else files = tier.HotFiles.Keys.Union(round.Named, StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    tier.Fail();
                    error ??= ex is UnauthorizedAccessException ? "access_denied" : "io_error";
                    continue;
                }

                var seen = round.Full ? new List<SourceFileSeen>() : null;
                foreach (var path in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var modified = DateTime.MinValue;
                    var unfinished = false;
                    try
                    {
                        var parts = Path.GetRelativePath(source.Path, path).Split(Path.DirectorySeparatorChar);
                        if (!round.Full) CheckParents(source.Path, parts);
                        var parentSessionId = parts.Length == 4 ? parts[2] : null;
                        var file = new FileInfo(path);
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                        var length = file.Length;
                        modified = file.LastWriteTimeUtc;
                        var saved = await _buffer.LoadAsync(context.Store, path, cancellationToken).ConfigureAwait(false);
                        var change = IsJsonl(path)
                            ? await ReadJsonlAsync(source, path, parentSessionId, length, modified, saved, events, context.NowUtc, cancellationToken)
                                .ConfigureAwait(false)
                            : ReadSnapshot(source, path, parentSessionId, length, modified, saved, events, context.NowUtc, cancellationToken);
                        unfinished = (change?.Checkpoint ?? saved) is { Completed: false };
                        if (change is not null)
                        {
                            changes.Add(change);
                            if (length > (saved?.ByteOffset ?? 0) || change.Parsed.Count > (saved?.RecordsSeen ?? 0))
                                tier.MarkRead(path);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException)
                    {
                        tier.RequireFull();
                        unfinished = true;
                        error ??= ex switch
                        {
                            UnauthorizedAccessException => "access_denied",
                            IOException => "io_error",
                            _ => "invalid_json"
                        };
                    }
                    if (IsJsonl(path))
                    {
                        if (unfinished)
                        {
                            _unfinishedJsonl.Add(path);
                            if (!round.Full) tier.Name(path);
                        }
                        else _unfinishedJsonl.Remove(path);
                    }
                    seen?.Add(new(path, modified, unfinished, source.Path));
                }
                if (seen is not null)
                {
                    tier.CompleteFull(started, context.NowUtc.UtcDateTime, seen, completedMilliseconds: MonotonicMilliseconds());
                    bool Removed(string path) => IsInRoot(path, source.Path) && !tier.TryGetListed(path, out _);
                    _unfinishedJsonl.RemoveWhere(Removed);
                    _sessions.RemoveWhere(Removed);
                    _buffer.ForgetWhere(Removed);
                }
            }

            // Resuming a legacy session can create a JSONL copy with the same stem and IDs.
            // Prefer its latest exact revision over the frozen snapshot in the same batch.
            if (events.Any(e => e.SourcePosition.StartsWith("jsonl:", StringComparison.Ordinal))
                && events.Any(e => e.SourcePosition.StartsWith("msg:", StringComparison.Ordinal)))
            {
                var revisions = events.Where(e => e.Exactness == HarnessExactness.Exact
                    && e.SourcePosition.StartsWith("jsonl:", StringComparison.Ordinal))
                    .Select(e => e.EventKey).ToHashSet(StringComparer.Ordinal);
                events.RemoveAll(e => e.SourcePosition.StartsWith("msg:", StringComparison.Ordinal)
                    && revisions.Contains(e.EventKey));
            }
            var written = await NativeLedgerBuffer.WriteAsync(context.Store, events, cancellationToken).ConfigureAwait(false);
            foreach (var change in changes)
            {
                _sessions.Put(change.Checkpoint.SourcePath, change.Parsed);
                _buffer.Stage(context, change.Checkpoint);
            }
            return await _buffer.FinishAsync(context, events, written, error, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach (var tier in _tiers.Values) tier.Fail();
            throw;
        }
    }

    private static bool IsInRoot(string path, string root) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void CheckParents(string root, string[] parts)
    {
        var directory = root;
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        for (var i = 0; i < parts.Length - 1; i++)
        {
            directory = Path.Combine(directory, parts[i]);
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        }
    }

    private static List<string> Enumerate(string root, CancellationToken token)
    {
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        var files = new List<string>();
        foreach (var project in Directory.EnumerateDirectories(root, "*", options))
        {
            token.ThrowIfCancellationRequested();
            var chats = WslLocalHomeResolver.CombinePath(project, "chats");
            FileAttributes attributes;
            try { attributes = File.GetAttributes(chats); }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { continue; }
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            AddFiles(chats, "session-*");
            foreach (var parent in Directory.EnumerateDirectories(chats, "*", options))
            {
                token.ThrowIfCancellationRequested();
                AddFiles(parent, "*");
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;

        void AddFiles(string directory, string pattern)
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern, options))
            {
                token.ThrowIfCancellationRequested();
                if (IsChatFile(file)) files.Add(file);
            }
        }
    }

    private Change? ReadSnapshot(NativeLedgerSource source, string path, string? parentSessionId, long length, DateTime modified,
        HarnessCheckpoint? saved, List<HarnessUsageEvent> events, DateTimeOffset now, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        if (stream.Length != length) throw new IOException();
        var previous = _sessions.Get(path);
        var continuous = saved is { Completed: true } && length >= saved.ByteOffset &&
            Identity(stream, saved.ByteOffset) == saved.FileIdentity;
        if (continuous && saved is not null && length == saved.ByteOffset && modified == saved.LastWriteUtc.UtcDateTime)
            return null;

        // Appending to messages normally overwrites the closing ]}. Verify the part before
        // that trailer as well, then confirm the boundary message ID in the new snapshot.
        var growing = saved is { Completed: true } && length > saved.ByteOffset;
        if (growing && !continuous && saved is not null)
        {
            if (previous is { PrefixIdentity: not null })
                continuous = Identity(stream, previous.PrefixLength) == previous.PrefixIdentity;
            else if (saved.ByteOffset >= 2)
                continuous = Identity(stream, saved.ByteOffset, restoreClosingBytes: true) == saved.FileIdentity;
        }
        var stem = Path.GetFileNameWithoutExtension(path);
        var records = new List<GeminiUsageRecord>();
        stream.Position = 0;
        GeminiSessionParseResult parsed;
        try { parsed = Parse(stream, records.Add, token); }
        catch (InvalidOperationException ex) { throw new JsonException("Invalid Gemini string.", ex); }
        if (!parsed.Completed) throw new JsonException();
        if (stream.Length != length || File.GetLastWriteTimeUtc(path) != modified) throw new IOException();
        SkippedMessages += parsed.Skipped;
        var first = 0;
        if (growing && continuous && saved is not null && saved.RecordsSeen > 0 &&
            saved.RecordsSeen <= records.Count)
        {
            var n = (int)saved.RecordsSeen;
            var id = records[n - 1].MessageId;
            if (previous is not null ? previous.Count == n && previous.LastId == id : saved.CursorToken == Cursor(n, id))
                first = n;
        }

        var identity = Identity(stream, length);
        var prefix = PrefixLength(stream, length);
        var lastId = records.Count == 0 ? null : records[^1].MessageId;
        var snapshot = new Snapshot(records.Count, lastId, prefix, prefix == length ? null : Identity(stream, prefix));
        var checkpoint = new HarnessCheckpoint(HarnessId, path, length, length, modified, identity,
            Cursor(records.Count, lastId), records.Count, true, now);
        var locator = HarnessFingerprints.HashLocator(path);
        for (var index = first; index < records.Count; index++)
        {
            var record = records[index];
            events.Add(UsageEvent(source, stem, parsed.SessionId, parentSessionId, locator, record,
                FormattableString.Invariant($"msg:{record.Ordinal}")));
        }
        return new(checkpoint, snapshot);
    }

    private HarnessUsageEvent UsageEvent(NativeLedgerSource source, string stem, string? sessionId, string? parentSessionId,
        string locator, GeminiUsageRecord record, string position)
    {
        // v0.40 records a short agent ID in the child header but emits the shared Config's session.id over OTLP.
        var fileKey = parentSessionId is null ? stem : $"{parentSessionId}:{stem}";
        return new HarnessUsageEvent
        {
            EventKey = $"gemini_cli:{source.Slot}:{fileKey}:{record.MessageId}",
            HarnessId = HarnessIds.GeminiCli, HarnessSourceTier = SourceTier,
            BillingProviderId = BillingProviderIds.Google, BillingMode = BillingMode.Unknown,
            SessionId = parentSessionId ?? sessionId ?? stem, ParentSessionId = parentSessionId, RootSessionId = parentSessionId,
            TurnId = parentSessionId is not null && record.ResponseId is null ? $"{stem}:{record.MessageId}" : record.MessageId,
            ResponseId = record.ResponseId,
            ObservedAt = record.Timestamp.ToUniversalTime(), ModelRaw = record.ModelRaw,
            ModelNormalized = HarnessFingerprints.NormalizeModel(record.ModelRaw),
            FreshInputTokens = record.FreshInput, CachedInputTokens = record.CachedInput,
            OutputTokens = record.OutputTokens, ReasoningOutputTokens = record.ReasoningOutput,
            Exactness = record.Exact ? HarnessExactness.Exact : HarnessExactness.Partial,
            PlatformEnv = source.Platform, SourceLocatorHash = locator,
            SourcePosition = position
        };
    }

    // ChatRecordingService v0.40 appends the entire message again for tokens and tool calls.
    // Retain only the accounting fields. The last message also survives restart/LRU eviction.
    private sealed record JsonlTokens(long? Input, long? Cached, long? Output, long? Thoughts, long? Tool, long? Total)
    {
        internal GeminiUsageRecord? Usage(string id, DateTimeOffset timestamp, string? model)
        {
            if (Input is null && Output is null) return null;
            try
            {
                return UsageRecord(id, id, timestamp, model, 0, Math.Max(0, Input ?? 0), Math.Max(0, Cached ?? 0),
                    Math.Max(0, Output ?? 0), Math.Max(0, Thoughts ?? 0), Math.Max(0, Tool ?? 0), Total);
            }
            catch (OverflowException) { return null; }
        }
    }
    private sealed record JsonlUpdate(string? Model, JsonlTokens? Tokens);
    private sealed record JsonlRow(string? Type, string? SessionId, string? Id, DateTimeOffset? Timestamp,
        string? Model, JsonlTokens? Tokens, string? MessageId, JsonlUpdate? Updates);
    private sealed record JsonlMessage(string Id, DateTimeOffset Timestamp, string? Model, JsonlTokens? Tokens);
    private sealed record JsonlCursor(string? SessionId, JsonlMessage? Last);
    private static readonly JsonSerializerOptions JsonlOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private async Task<Change?> ReadJsonlAsync(NativeLedgerSource source, string path, string? parentSessionId, long length, DateTime modified,
        HarnessCheckpoint? saved, List<HarnessUsageEvent> events, DateTimeOffset now, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        if (stream.Length != length) throw new IOException();
        string Fingerprint(long offset)
        {
            LastJsonlBytesRead += 2 * Math.Min(offset, 256);
            return Identity(stream, offset);
        }

        JsonlCursor? cursor = null;
        if (saved is { ByteOffset: >= 0, CursorToken: { } json } && length >= saved.ByteOffset
            && !(length == saved.FileLength && saved.Completed && modified != saved.LastWriteUtc.UtcDateTime)
            && Fingerprint(saved.ByteOffset) == saved.FileIdentity)
        {
            if (saved.Completed && length == saved.ByteOffset) return null;
            try { cursor = JsonSerializer.Deserialize<JsonlCursor>(json); }
            catch (JsonException) { /* Rebuild an unreadable checkpoint from the source. */ }
        }

        var start = cursor is null ? 0 : saved!.ByteOffset;
        var count = cursor is null ? 0 : (int)saved!.RecordsSeen;
        var sessionId = cursor?.SessionId;
        var last = cursor?.Last;
        var cached = start == 0 ? null : _sessions.Get(path)?.Messages;
        var messages = (cached ?? ImmutableDictionary<string, JsonlMessage>.Empty).ToBuilder();
        if (last is not null) messages[last.Id] = last;
        var changed = new Dictionary<string, (GeminiUsageRecord? Usage, long Position)>(StringComparer.Ordinal);
        var skipped = 0;
        var offset = start;
        var needHistory = false;

        async Task ReadRangeAsync(long from, long end, bool history)
        {
            if (from == end) return;
            using var reader = RolloutLineReader.Open(path, new RolloutReadOptions
            {
                StartOffset = from, EndOffset = end, MaxLineBytes = SharedJsonlReader.DefaultMaxLineBytes,
                BufferBytes = 32 * 1024
            });
            long? tornLine = null;
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                JsonlRow? row;
                try { row = JsonSerializer.Deserialize<JsonlRow>(line.Text.AsSpan().TrimStart('\uFEFF'), JsonlOptions); }
                catch (JsonException)
                {
                    // An invalid terminated line must never swallow a subsequent valid record.
                    if (reader.Offset == end) tornLine = line.ByteOffset;
                    else if (!history) skipped++;
                    continue;
                }
                if (row is null) continue;
                if (sessionId is null && row.Type is (null or "session_metadata") && !string.IsNullOrWhiteSpace(row.SessionId))
                    sessionId = row.SessionId.Trim();
                if (row.Type is not ("gemini" or "message_update")) continue;

                // Also accept an explicit sparse message_update keyed to an existing message.
                var patch = row.Type == "message_update";
                var id = (patch ? row.MessageId ?? row.Id : row.Id)?.Trim();
                if (string.IsNullOrEmpty(id))
                {
                    if (!history) skipped++;
                    continue;
                }
                messages.TryGetValue(id, out var prior);
                if (patch && prior is null)
                {
                    if (!history && start > 0) needHistory = true;
                    continue;
                }
                if ((prior?.Timestamp ?? row.Timestamp) is not { } timestamp)
                {
                    if (!history) skipped++;
                    continue;
                }
                var model = patch ? row.Updates?.Model ?? row.Model : row.Model;
                var counters = patch ? row.Updates?.Tokens ?? row.Tokens : row.Tokens;
                var message = new JsonlMessage(id, timestamp, model ?? prior?.Model, counters ?? prior?.Tokens);
                if (message == prior) continue;
                var usage = message.Tokens?.Usage(id, timestamp, message.Model);
                if (usage is not { Exact: true } && prior?.Tokens?.Usage(id, timestamp, message.Model) is { Exact: true })
                    continue;
                messages[id] = message;
                last = message;
                // A normal message can precede its token revision. Keep it for updates without invalidating Tier 1 coverage.
                if (!history && message.Tokens is not null) changed[id] = (usage, line.ByteOffset);
            }
            LastJsonlBytesRead += reader.Offset + reader.IncompleteTailBytes - from;
            if (history) return;
            skipped += reader.OversizedLines;
            offset = tornLine ?? reader.Offset;
        }

        await ReadRangeAsync(start, length, false).ConfigureAwait(false);
        if (needHistory)
        {
            // Only a sparse update for an older, evicted ID requires rebuilding the index.
            // Never publish the prefix again.
            messages.Clear();
            changed.Clear();
            skipped = 0;
            await ReadRangeAsync(0, start, true).ConfigureAwait(false);
            await ReadRangeAsync(start, length, false).ConfigureAwait(false);
        }
        var identity = Fingerprint(offset);
        if (stream.Length != length || File.GetLastWriteTimeUtc(path) != modified) throw new IOException();
        var stem = Path.GetFileNameWithoutExtension(path);
        var locator = HarnessFingerprints.HashLocator(path);
        foreach (var (record, position) in changed.Values)
        {
            if (record is null)
            {
                skipped++;
                continue;
            }
            events.Add(UsageEvent(source, stem, sessionId, parentSessionId, locator, record, FormattableString.Invariant($"jsonl:{position}")));
            count++;
        }
        SkippedMessages += skipped;
        var checkpoint = new HarnessCheckpoint(HarnessId, path, offset, length, modified, identity,
            JsonSerializer.Serialize(new JsonlCursor(sessionId, last)), count, offset == length, now);
        return new(checkpoint, new Snapshot(count, last?.Id, offset, identity, messages.ToImmutable()));
    }

    private static string Cursor(int count, string? lastId) => FormattableString.Invariant($"count:{count}:last:{lastId}");

    private static long PrefixLength(Stream stream, long length)
    {
        Span<byte> tail = stackalloc byte[(int)Math.Min(length, 256)];
        stream.Position = length - tail.Length;
        stream.ReadExactly(tail);
        var i = tail.Length - 1;
        while (i >= 0 && IsSpace(tail[i])) i--;
        if (i < 0 || tail[i--] != '}') return length;
        while (i >= 0 && IsSpace(tail[i])) i--;
        if (i < 0 || tail[i--] != ']') return length;
        while (i >= 0 && IsSpace(tail[i])) i--;
        return length - tail.Length + i + 1;
    }

    private static string Identity(Stream stream, long offset, bool restoreClosingBytes = false)
    {
        Span<byte> bytes = stackalloc byte[(int)Math.Min(offset, 256)];
        stream.Position = 0;
        stream.ReadExactly(bytes);
        // After restart or LRU eviction the saved digest still proves a compact
        // snapshot's prefix by putting the old closing bytes back in the hash input.
        if (restoreClosingBytes && offset - 2 < bytes.Length)
            "]}"u8[..(bytes.Length - (int)offset + 2)].CopyTo(bytes[((int)offset - 2)..]);
        var head = Convert.ToHexString(SHA256.HashData(bytes));
        stream.Position = offset - bytes.Length;
        stream.ReadExactly(bytes);
        if (restoreClosingBytes) "]}"u8.CopyTo(bytes[^2..]);
        var tail = Convert.ToHexString(SHA256.HashData(bytes));
        return FormattableString.Invariant($"v1:{head}:{tail}:{offset}");
    }

    public ValueTask DisposeAsync() => _buffer.DisposeAsync();

    internal static GeminiSessionParseResult ParseSession(Stream stream, string sessionStem, Action<GeminiUsageRecord> onRecord)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionStem);
        return Parse(stream, onRecord, CancellationToken.None);
    }

    private static GeminiSessionParseResult Parse(Stream stream, Action<GeminiUsageRecord> onRecord, CancellationToken token)
    {
        const int size = 32 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        var parser = new MessageParser(onRecord);
        try
        {
            var state = new JsonReaderState();
            var buffered = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // The closing quote can be the first byte of a fresh block. In that
                // case the compacted block is still full and must be consumed first.
                var read = buffered == size ? 0 : stream.Read(buffer, buffered, size - buffered);
                var final = buffered < size && read == 0;
                buffered += read;
                var reader = new Utf8JsonReader(buffer.AsSpan(0, buffered), final, state);
                while (reader.Read()) parser.Accept(ref reader);
                if (final) return parser.Result;
                state = reader.CurrentState;
                var used = (int)reader.BytesConsumed;
                buffered -= used;
                if (buffered == size)
                    buffered = SkipLongString(stream, buffer.AsSpan(0, size), token);
                else if (buffered != 0)
                    buffer.AsSpan(used, buffered).CopyTo(buffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsSpace(byte b) => b is 9 or 10 or 13 or 32;

    // Utf8JsonReader can resume between tokens but needs an entire string to return
    // one token. Keep only the delimiter(s) and the two quotes for an oversized
    // string. The reader still validates all enclosing arrays, objects and commas.
    private static int SkipLongString(Stream stream, Span<byte> block, CancellationToken token)
    {
        var start = 0;
        while (start < block.Length && IsSpace(block[start])) start++;
        if (start < block.Length && block[start] == ',') start++;
        while (start < block.Length && IsSpace(block[start])) start++;
        if (start >= block.Length - 1 || block[start] != '"') throw new JsonException();

        var content = block[(start + 1)..];
        var count = content.Length;
        var escaped = false;
        var hex = 0;
        while (count != 0)
        {
            for (var i = 0; i < count; i++)
            {
                var b = content[i];
                if (hex != 0)
                {
                    if (!char.IsAsciiHexDigit((char)b)) throw new JsonException();
                    hex--;
                }
                else if (escaped)
                {
                    if (b == 'u') hex = 4;
                    else if (!"\"\\/bfnrt"u8.Contains(b)) throw new JsonException();
                    escaped = false;
                }
                else if (b == '\\') escaped = true;
                else if (b == '"')
                {
                    content[0] = (byte)'"';
                    content[(i + 1)..count].CopyTo(content[1..]);
                    return start + 1 + count - i;
                }
                else if (b < 0x20) throw new JsonException();
            }
            token.ThrowIfCancellationRequested();
            count = stream.Read(content);
        }
        throw new JsonException();
    }

    private static GeminiUsageRecord UsageRecord(string id, string? responseId, DateTimeOffset timestamp, string? model,
        int ordinal, long input, long cached, long output, long thoughts, long tool, long? total)
    {
        var tokens = HarnessTokenBreakdown.FromDisaggregatedUsage(
            Math.Max(0, input - cached), cached, 0, 0, checked(output + thoughts + tool), thoughts);
        return new GeminiUsageRecord(id, timestamp, model, tokens.FreshInputTokens, tokens.CachedInputTokens,
            tokens.OutputTokens, tokens.ReasoningOutputTokens, tokens.TotalTokens, total is null || total == tokens.TotalTokens)
        {
            Ordinal = ordinal,
            ResponseId = responseId
        };
    }

    private enum Field { Ignore, SessionId, Messages, Type, Id, Timestamp, Model, Tokens, Input, Cached, Output, Thoughts, Tool, Total }

    private sealed class MessageParser(Action<GeminiUsageRecord> emit)
    {
        private Field _field;
        private bool _messages;
        private bool _foundMessages;
        private bool _closed;
        private bool _message;
        private bool _tokens;
        private bool _gemini;
        private int _ordinal = -1;
        private int _records;
        private int _skipped;
        private string? _sessionId;
        private string? _id;
        private string? _model;
        private DateTimeOffset? _timestamp;
        private long? _input, _output, _total;
        private long _cached, _thoughts, _tool;

        internal GeminiSessionParseResult Result => new(_closed && _foundMessages && !_messages, _records, _skipped, _sessionId);

        internal void Accept(ref Utf8JsonReader reader)
        {
            var depth = reader.CurrentDepth;
            var kind = reader.TokenType;
            if (depth == 0)
            {
                if (kind is not (JsonTokenType.StartObject or JsonTokenType.EndObject)) throw new JsonException();
                _closed = kind == JsonTokenType.EndObject;
                return;
            }
            if (kind == JsonTokenType.PropertyName)
            {
                _field = FieldFor(ref reader, depth);
                return;
            }
            var field = _field;
            _field = Field.Ignore;
            if (depth == 1)
            {
                if (field == Field.SessionId && kind == JsonTokenType.String)
                {
                    var id = reader.GetString();
                    _sessionId = string.IsNullOrWhiteSpace(id) ? null : id.Trim();
                }
                if (field == Field.Messages && kind == JsonTokenType.StartArray)
                {
                    _messages = true;
                    _foundMessages = true;
                }
                if (kind == JsonTokenType.EndArray) _messages = false;
                return;
            }
            if (!_messages) return;
            if (depth == 2)
            {
                if (kind is not (JsonTokenType.EndObject or JsonTokenType.EndArray)) _ordinal++;
                if (kind == JsonTokenType.StartObject)
                {
                    _message = true;
                    _gemini = false;
                    _id = _model = null;
                    _timestamp = null;
                    _input = _output = _total = null;
                    _cached = _thoughts = _tool = 0;
                }
                else if (kind == JsonTokenType.EndObject && _message)
                {
                    if (_gemini) FinishMessage();
                    _message = false;
                }
                return;
            }
            if (!_message) return;
            if (depth == 3)
            {
                _tokens = field == Field.Tokens && kind == JsonTokenType.StartObject;
                if (kind != JsonTokenType.String) return;
                switch (field)
                {
                    case Field.Type: _gemini = reader.ValueTextEquals("gemini"u8); break;
                    case Field.Id: _id = reader.GetString(); break;
                    case Field.Model: _model = reader.GetString(); break;
                    case Field.Timestamp:
                        if (reader.TryGetDateTimeOffset(out var timestamp)) _timestamp = timestamp;
                        break;
                }
            }
            else if (depth == 4 && _tokens && kind == JsonTokenType.Number && reader.TryGetInt64(out var value))
            {
                switch (field)
                {
                    case Field.Input: _input = Math.Max(0, value); break;
                    case Field.Cached: _cached = Math.Max(0, value); break;
                    case Field.Output: _output = Math.Max(0, value); break;
                    case Field.Thoughts: _thoughts = Math.Max(0, value); break;
                    case Field.Tool: _tool = Math.Max(0, value); break;
                    case Field.Total: _total = value; break;
                }
            }
        }

        private Field FieldFor(ref Utf8JsonReader reader, int depth)
        {
            if (depth == 1 && reader.ValueTextEquals("sessionId"u8)) return Field.SessionId;
            if (depth == 1 && reader.ValueTextEquals("messages"u8)) return Field.Messages;
            if (!_message) return Field.Ignore;
            if (depth == 3)
            {
                if (reader.ValueTextEquals("type"u8)) return Field.Type;
                if (reader.ValueTextEquals("id"u8)) return Field.Id;
                if (reader.ValueTextEquals("timestamp"u8)) return Field.Timestamp;
                if (reader.ValueTextEquals("model"u8)) return Field.Model;
                if (reader.ValueTextEquals("tokens"u8)) return Field.Tokens;
                // content, displayContent and toolCalls never materialize, even inside nested objects.
            }
            else if (depth == 4 && _tokens)
            {
                if (reader.ValueTextEquals("input"u8)) return Field.Input;
                if (reader.ValueTextEquals("cached"u8)) return Field.Cached;
                if (reader.ValueTextEquals("output"u8)) return Field.Output;
                if (reader.ValueTextEquals("thoughts"u8)) return Field.Thoughts;
                if (reader.ValueTextEquals("tool"u8)) return Field.Tool;
                if (reader.ValueTextEquals("total"u8)) return Field.Total;
            }
            return Field.Ignore;
        }

        private void FinishMessage()
        {
            if (_timestamp is not { } timestamp || (_input is null && _output is null))
            {
                _skipped++;
                return;
            }
            var explicitId = string.IsNullOrWhiteSpace(_id) ? null : _id.Trim();
            var id = explicitId ?? _ordinal.ToString(CultureInfo.InvariantCulture);
            emit(UsageRecord(id, explicitId, timestamp, _model, _ordinal,
                _input ?? 0, _cached, _output ?? 0, _thoughts, _tool, _total));
            _records++;
        }
    }
}
