using TokenScope.Core.Configuration;
using System.Text.Json;
using TokenScope.Core.Harnesses;
using TokenScope.Core.IO;

namespace TokenScope.Core.T3Code;

internal sealed record T3NativeEvidenceTarget(string Key, string Driver, string SessionId,
    string TurnId, IReadOnlyList<string> Roots);

internal sealed record T3NativeUsage(long? Input, long? Cached, long? Created, long? Output, long? Reasoning)
{
    public static T3NativeUsage Empty { get; } = new(null, null, null, null, null);
    public T3NativeUsage MergeCopies(T3NativeUsage other) => new(
        Max(Input, other.Input), Max(Cached, other.Cached), Max(Created, other.Created),
        Max(Output, other.Output), Max(Reasoning, other.Reasoning));
    private static long? Max(long? a, long? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}

internal sealed record T3NativeEvidence(IReadOnlyList<string> Models, T3NativeUsage Usage, string Source);
internal sealed record T3NativeEvidenceRead(IReadOnlyDictionary<string, T3NativeEvidence> Evidence,
    int FilesRead, long BytesRead, int CacheHits);

/// <summary>
/// Follows only native files named by T3's native identities. Cache state is
/// metadata and byte offsets; neither message bodies nor provider ledgers are stored.
/// </summary>
internal sealed class T3NativeEvidenceReader(FixtureSources? fixture = null, WslLocalHomeResolver? wslResolver = null)
{
    private const int ChunkBytes = 32 * 1024 * 1024;
    private const int MaximumLineBytes = 16 * 1024 * 1024;
    private readonly WslLocalHomeResolver? _wslResolver =
        fixture is null ? (wslResolver ?? WslLocalHomeResolver.Shared) : null;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _paths = new(StringComparer.OrdinalIgnoreCase);

    public async Task<T3NativeEvidenceRead> ReadAsync(
        IReadOnlyList<T3NativeEvidenceTarget> targets, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var mapped = new List<(T3NativeEvidenceTarget Target, string[] Paths)>();
            foreach (var target in targets)
            {
                if (!Guid.TryParseExact(target.SessionId, "D", out _)
                    || !Guid.TryParseExact(target.TurnId, "D", out _)) continue;
                mapped.Add((target, ResolvePaths(target)));
            }
            var available = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
            var readFiles = 0;
            long readBytes = 0;
            var cacheHits = 0;
            foreach (var entry in mapped.SelectMany(pair => pair.Paths.Select(path =>
                         (Path: path, pair.Target.Driver, pair.Target.SessionId)))
                         .DistinctBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var (state, bytes, cached) = await ReadFileAsync(
                        entry.Path, entry.Driver, entry.SessionId, cancellationToken);
                    available[entry.Path] = state;
                    if (cached) cacheHits++; else readFiles++;
                    readBytes += bytes;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                      or InvalidDataException or ZstdSharp.ZstdException)
                {
                    // Unavailable native evidence never becomes a zero or a
                    // stale cached correction to otherwise readable T3 data.
                }
            }
            var evidence = new Dictionary<string, T3NativeEvidence>(StringComparer.Ordinal);
            foreach (var (target, paths) in mapped)
            {
                if (target.Driver == "claudeAgent")
                {
                    var models = new HashSet<string>(StringComparer.Ordinal);
                    var usage = T3NativeUsage.Empty;
                    foreach (var path in paths)
                    {
                        if (!available.TryGetValue(path, out var state)
                            || !state.ClaudeUuids.TryGetValue(target.TurnId, out var messageKey)
                            || !state.ClaudeMessages.TryGetValue(messageKey, out var reply)) continue;
                        models.UnionWith(reply.Models);
                        usage = usage.MergeCopies(reply.Usage);
                    }
                    if (models.Count > 0)
                        evidence[target.Key] = new(models.Order(StringComparer.Ordinal).ToArray(),
                            usage, "claude_native_assistant_uuid");
                }
                else if (target.Driver == "codex")
                {
                    var requests = new Dictionary<Counters, Counters>();
                    var conflicts = new HashSet<Counters>();
                    foreach (var path in paths)
                    {
                        if (!available.TryGetValue(path, out var state)
                            || !state.CodexRequests.TryGetValue(target.TurnId, out var nativeRequests)) continue;
                        foreach (var (key, delta) in nativeRequests)
                        {
                            if (requests.TryGetValue(key, out var existing) && existing != delta)
                                conflicts.Add(key);
                            else requests[key] = delta;
                        }
                    }
                    foreach (var conflict in conflicts) requests.Remove(conflict);
                    if (requests.Count > 0)
                        evidence[target.Key] = new([], new(
                            requests.Values.Sum(value => value.Input),
                            requests.Values.Sum(value => value.Cached), null,
                            requests.Values.Sum(value => value.Output),
                            requests.Values.Sum(value => value.Reasoning)), "codex_native_turn_delta");
                }
            }
            return new(evidence, readFiles, readBytes, cacheHits);
        }
        finally { _gate.Release(); }
    }

    private string[] ResolvePaths(T3NativeEvidenceTarget target)
    {
        var key = $"{target.Driver}\0{target.SessionId}\0{string.Join('\0', target.Roots)}";
        if (_paths.TryGetValue(key, out var cached) && cached.Length > 0
            && cached.All(path => SafeExistingFile(target, path)))
            return cached;
        var found = new List<string>();
        foreach (var root in target.Roots)
        {
            try
            {
                if ((fixture is not null && !fixture.AllowsSourcePath(root)) || !TryResolveLocalDirectory(root, out var resolvedRoot)) continue;
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
                    RecurseSubdirectories = target.Driver == "codex"
                };
                IEnumerable<string> candidates;
                if (target.Driver == "claudeAgent")
                    candidates = Directory.EnumerateDirectories(resolvedRoot, "*", options)
                        .Select(directory => WslLocalHomeResolver.CombinePath(directory, target.SessionId + ".jsonl"));
                else
                    // Paginated rollouts end in <thread>_<page>.jsonl and archived
                    // ones are compressed (.jsonl.zst); all are read (ACC-16, C-40).
                    candidates = new[]
                        {
                            "*" + target.SessionId + ".jsonl", "*" + target.SessionId + "_*.jsonl",
                            "*" + target.SessionId + ".jsonl.zst", "*" + target.SessionId + "_*.jsonl.zst"
                        }
                        .SelectMany(pattern => Directory.EnumerateFiles(resolvedRoot, pattern, options));
                foreach (var path in candidates)
                    if ((fixture is null || fixture.AllowsSourcePath(path)) && File.Exists(path) && SafePath(resolvedRoot, path))
                    {
                        var normalized = path.StartsWith("\\\\", StringComparison.Ordinal) ? path : Path.GetFullPath(path);
                        found.Add(normalized);
                    }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or ArgumentException or NotSupportedException) { }
        }
        var paths = found.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _paths[key] = paths;
        return paths;
    }

    private bool SafeExistingFile(T3NativeEvidenceTarget target, string path)
    {
        try { return (fixture is null || fixture.AllowsSourcePath(path)) && File.Exists(path) && target.Roots.Any(root => LocalDirectory(root) && SafePath(root, path)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private bool LocalDirectory(string root) => TryResolveLocalDirectory(root, out _);

    internal bool TryResolveLocalDirectory(string root, out string resolvedRoot,
        Func<string, FileAttributes>? getAttributes = null)
    {
        resolvedRoot = string.Empty;
        if (_wslResolver is not null && _wslResolver.TryNormalizeVerifiedLocalPath(root, out var wslRoot))
        {
            root = wslRoot;
        }
        else if (!Path.IsPathFullyQualified(root)
            || root.StartsWith("\\\\", StringComparison.Ordinal)
            || root.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        // EnumerationOptions skips links below a root, but cannot protect the root itself.
        try
        {
            var attributes = getAttributes is null ? File.GetAttributes(root) : getAttributes(root);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or ArgumentException or NotSupportedException)
        {
            return false;
        }

        resolvedRoot = root;
        return true;
    }

    private bool SafePath(string root, string path) => IsSafeLocalPath(root, path, _wslResolver);

    internal static bool IsSafeLocalPath(
        string root,
        string path,
        WslLocalHomeResolver? wslResolver,
        Func<string, FileAttributes>? getAttributes = null)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var readAttributes = getAttributes ?? File.GetAttributes;

        if (wslResolver is not null && wslResolver.TryNormalizeVerifiedLocalPath(root, out var wslRoot))
        {
            if (!wslResolver.TryNormalizeVerifiedLocalPath(path, out var wslPath))
            {
                return false;
            }

            if (!string.Equals(wslPath, wslRoot, StringComparison.OrdinalIgnoreCase)
                && !wslPath.StartsWith(wslRoot + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                var current = wslPath;
                while (current.Length >= wslRoot.Length)
                {
                    if ((readAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    if (string.Equals(current, wslRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    var separator = current.LastIndexOf('\\');
                    if (separator < wslRoot.Length)
                    {
                        return false;
                    }

                    current = current[..separator];
                }
            }
            catch (Exception exception) when (exception is IOException
                                                  or UnauthorizedAccessException
                                                  or ArgumentException
                                                  or NotSupportedException)
            {
                return false;
            }

            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(root)
                || !Path.IsPathFullyQualified(path)
                || root.StartsWith("\\\\", StringComparison.Ordinal)
                || root.StartsWith("//", StringComparison.Ordinal)
                || path.StartsWith("\\\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            for (var current = fullPath; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((readAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                if (string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or ArgumentException
                                              or NotSupportedException)
        {
            return false;
        }

        return false;
    }

    private async Task<(FileState State, long Bytes, bool Cached)> ReadFileAsync(
        string path, string driver, string sessionId, CancellationToken cancellationToken)
    {
        var info = new FileInfo(CheckedSource(path));
        var length = info.Length;
        var writtenAt = info.LastWriteTimeUtc;
        if (RolloutLineReader.IsCompressedRollout(path))
            return await ReadCompressedFileAsync(path, driver, sessionId, length, writtenAt, cancellationToken);
        if (!_files.TryGetValue(path, out var state))
            _files[path] = state = new FileState(driver, sessionId);
        if (state.ObservedLength == length && state.LastWriteAt == writtenAt)
            return (state, 0, true);
        long bytes = 0;
        var reset = length < state.Offset || (length == state.ObservedLength && state.ObservedLength >= 0);
        if (!reset && state.Offset > 0)
        {
            var head = await ReadGuardAsync(path, 0, state.Head.Length, cancellationToken);
            var tail = await ReadGuardAsync(path, state.Offset - state.Tail.Length,
                state.Tail.Length, cancellationToken);
            bytes += head.Length + tail.Length;
            reset = head != state.Head || tail != state.Tail;
        }
        if (reset) _files[path] = state = new FileState(driver, sessionId);
        while (state.Offset < length)
        {
            var leadingNonTokenType = state.DiscardingNonTokenType;
            var result = await SharedJsonlReader.ReadCompleteLinesAsync(CheckedSource(path), state.Offset,
                (int)Math.Min(ChunkBytes, length - state.Offset), MaximumLineBytes,
                state.DiscardingOversized, cancellationToken,
                leadingOversizedLineIsNonToken: state.DiscardingNonTokenOversized);
            if (result.NextOffset <= state.Offset) break;
            var unknownBoundaries = result.OversizedLineBoundaries.ToHashSet();
            var nonTokenBoundaries = result.NonTokenOversizedLineBoundaries.ToLookup(boundary => boundary.LineIndex);
            for (var index = 0; index <= result.Lines.Count; index++)
            {
                if (driver == "codex")
                {
                    if (unknownBoundaries.Contains(index)) state.BreakCodexChain();
                    foreach (var boundary in nonTokenBoundaries[index])
                        ApplyOversizedBoundary(state, boundary.RecordType ?? leadingNonTokenType);
                }
                if (index == result.Lines.Count) break;
                try
                {
                    if (driver == "claudeAgent") ReadClaudeLine(state, result.Lines[index]);
                    else if (driver == "codex") ReadCodexLine(state, result.Lines[index]);
                }
                catch (JsonException) { if (driver == "codex") state.BreakCodexChain(); }
            }
            var pendingNonTokenType = result.DiscardingNonTokenRecordType
                                      ?? (result.IsDiscardingNonTokenOversizedLine ? leadingNonTokenType : null);
            if (driver == "codex" && result.IsDiscardingOversizedLine)
                ApplyOversizedBoundary(state,
                    result.IsDiscardingNonTokenOversizedLine ? pendingNonTokenType : null);
            bytes += result.NextOffset - state.Offset;
            state.Offset = result.NextOffset;
            state.DiscardingOversized = result.IsDiscardingOversizedLine;
            state.DiscardingNonTokenOversized = result.IsDiscardingNonTokenOversizedLine;
            state.DiscardingNonTokenType = pendingNonTokenType;
        }
        state.ObservedLength = length;
        state.LastWriteAt = writtenAt;
        state.Head = await ReadGuardAsync(path, 0, (int)Math.Min(256, state.Offset), cancellationToken);
        state.Tail = await ReadGuardAsync(path, Math.Max(0, state.Offset - 256),
            (int)Math.Min(256, state.Offset), cancellationToken);
        bytes += state.Head.Length + state.Tail.Length;
        return (state, bytes, false);
    }

    /// <summary>
    /// A compressed rollout is a finished archive: it is read once in full
    /// through the shared rollout reader and re-read only if it changes.
    /// Oversized lines keep the chain semantics of the plain reader.
    /// </summary>
    private async Task<(FileState State, long Bytes, bool Cached)> ReadCompressedFileAsync(
        string path, string driver, string sessionId, long length, DateTime writtenAt,
        CancellationToken cancellationToken)
    {
        if (_files.TryGetValue(path, out var cached)
            && cached.ObservedLength == length && cached.LastWriteAt == writtenAt)
            return (cached, 0, true);
        var state = new FileState(driver, sessionId);
        _files[path] = state;
        var oversized = new List<string?>();
        await using (var reader = RolloutLineReader.Open(CheckedSource(path), new RolloutReadOptions
                     {
                         MaxLineBytes = MaximumLineBytes,
                         OnOversizedLine = line => oversized.Add(line.RecordType)
                     }))
        {
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (driver == "codex")
                    foreach (var recordType in oversized) ApplyOversizedBoundary(state, recordType);
                oversized.Clear();
                try
                {
                    if (driver == "claudeAgent") ReadClaudeLine(state, line.Text);
                    else if (driver == "codex") ReadCodexLine(state, line.Text);
                }
                catch (JsonException) { if (driver == "codex") state.BreakCodexChain(); }
            }

            if (driver == "codex")
                foreach (var recordType in oversized) ApplyOversizedBoundary(state, recordType);
            state.Offset = reader.Offset;
        }

        state.ObservedLength = length;
        state.LastWriteAt = writtenAt;
        return (state, state.Offset, false);
    }

    private static void ApplyOversizedBoundary(FileState state, string? recordType)
    {
        if (recordType is "compacted" or "response_item") return;
        if (recordType == "turn_context")
        {
            state.ContextTurn = null;
            state.Previous = null;
        }
        else state.BreakCodexChain();
    }

    private string CheckedSource(string path) => fixture?.RequireSourcePath(path) ?? path;

    private async Task<AppendGuard> ReadGuardAsync(string path, long offset, int count,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(CheckedSource(path), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        stream.Position = offset;
        var bytes = new byte[count];
        var read = 0;
        while (read < count)
        {
            var next = await stream.ReadAsync(bytes.AsMemory(read), cancellationToken);
            if (next == 0) break;
            read += next;
        }
        // Retain a small append-synchronization fingerprint, not plaintext
        // fragments from the beginning/end of a conversation record.
        ulong fingerprint = 14695981039346656037UL;
        for (var index = 0; index < read; index++)
            fingerprint = unchecked((fingerprint ^ bytes[index]) * 1099511628211UL);
        return new(read, fingerprint);
    }

    private static void ReadClaudeLine(FileState state, string line)
    {
        if (!line.Contains("\"assistant\"", StringComparison.Ordinal)) return;
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (Text(root, "type") != "assistant" || Text(root, "sessionId") != state.SessionId
            || Text(root, "uuid") is not { } uuid
            || !root.TryGetProperty("message", out var message)) return;
        var model = Text(message, "model");
        if (model is null or "<synthetic>") return;
        var usage = T3NativeUsage.Empty;
        if (message.TryGetProperty("usage", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            var input = Number(raw, "input_tokens");
            var cached = Number(raw, "cache_read_input_tokens");
            var created = Number(raw, "cache_creation_input_tokens");
            var output = Number(raw, "output_tokens");
            var reasoning = raw.TryGetProperty("output_tokens_details", out var details)
                ? Number(details, "thinking_tokens") : null;
            usage = new(input is null && cached is null && created is null ? null
                : (input ?? 0) + (cached ?? 0) + (created ?? 0), cached, created, output, reasoning);
        }
        var key = Text(message, "id") ?? uuid;
        if (state.ClaudeMessages.TryGetValue(key, out var previous))
            state.ClaudeMessages[key] = new(previous.Models.Append(model).Distinct(StringComparer.Ordinal).ToArray(),
                previous.Usage.MergeCopies(usage));
        else state.ClaudeMessages[key] = new([model], usage);
        state.ClaudeUuids[uuid] = key;
    }

    private static void ReadCodexLine(FileState state, string line)
    {
        if (!line.Contains("\"session_meta\"", StringComparison.Ordinal)
            && !line.Contains("\"turn_context\"", StringComparison.Ordinal)
            && !line.Contains("\"event_msg\"", StringComparison.Ordinal)) return;
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("payload", out var payload)) return;
        var type = Text(root, "type");
        if (type == "session_meta")
        {
            state.CanonicalSession = (Text(payload, "id") ?? Text(payload, "session_id")) == state.SessionId;
            state.BreakCodexChain();
            return;
        }
        if (!state.CanonicalSession) return;
        if (type == "turn_context")
        {
            state.ContextTurn = Text(payload, "turn_id");
            return; // A selected context model is never response-model evidence.
        }
        if (type != "event_msg") return;
        var threadId = Text(payload, "thread_id") ?? Text(payload, "session_id");
        if (threadId is not null && threadId != state.SessionId) { state.BreakCodexChain(); return; }
        var kind = Text(payload, "type");
        var turnId = Text(payload, "turn_id");
        if (kind == "task_started")
        {
            state.ActiveTurn = turnId;
            state.ContextTurn = null;
            return;
        }
        if (kind is "task_complete" or "task_completed" or "turn_aborted" or "context_compacted")
        {
            if (turnId is null || turnId == state.ActiveTurn) state.BreakCodexChain();
            return;
        }
        if (kind != "token_count") return;
        if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) return;
        if (!info.TryGetProperty("total_token_usage", out var total)
            || !Counters.TryRead(total, out var current)) { state.Previous = null; return; }
        if (state.Previous is { } previous && state.ActiveTurn is { } active
            && state.ContextTurn == active && (turnId is null || turnId == active)
            && info.TryGetProperty("last_token_usage", out var lastRaw)
            && Counters.TryRead(lastRaw, out var last) && current.MonotonicFrom(previous))
        {
            var delta = current.Minus(previous);
            if (delta == last && delta.Input + delta.Output > 0)
            {
                if (!state.CodexRequests.TryGetValue(active, out var requests))
                    state.CodexRequests[active] = requests = [];
                requests.TryAdd(current, delta);
            }
        }
        state.Previous = current;
    }

    private static string? Text(JsonElement root, string key) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
    private static long? Number(JsonElement root, string key) => root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var result) && result >= 0 ? result : null;

    private sealed record ClaudeReply(IReadOnlyList<string> Models, T3NativeUsage Usage);
    private readonly record struct AppendGuard(int Length, ulong Fingerprint);
    private sealed class FileState(string driver, string sessionId)
    {
        public string Driver { get; } = driver;
        public string SessionId { get; } = sessionId;
        public long Offset { get; set; }
        public long ObservedLength { get; set; } = -1;
        public DateTime LastWriteAt { get; set; }
        public AppendGuard Head { get; set; }
        public AppendGuard Tail { get; set; }
        public bool DiscardingOversized { get; set; }
        public bool DiscardingNonTokenOversized { get; set; }
        public string? DiscardingNonTokenType { get; set; }
        public Dictionary<string, string> ClaudeUuids { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ClaudeReply> ClaudeMessages { get; } = new(StringComparer.Ordinal);
        public bool CanonicalSession { get; set; }
        public string? ActiveTurn { get; set; }
        public string? ContextTurn { get; set; }
        public Counters? Previous { get; set; }
        public Dictionary<string, Dictionary<Counters, Counters>> CodexRequests { get; } = new(StringComparer.Ordinal);
        public void BreakCodexChain() { ActiveTurn = null; ContextTurn = null; Previous = null; }
    }

    private readonly record struct Counters(long Input, long Cached, long Output, long Reasoning, long Total)
    {
        public static bool TryRead(JsonElement raw, out Counters result)
        {
            result = default;
            if (Number(raw, "input_tokens") is not { } input
                || Number(raw, "cached_input_tokens") is not { } cached
                || Number(raw, "output_tokens") is not { } output
                || Number(raw, "reasoning_output_tokens") is not { } reasoning
                || Number(raw, "total_tokens") is not { } total
                || input + output != total || cached > input || reasoning > output) return false;
            result = new(input, cached, output, reasoning, total);
            return true;
        }
        public bool MonotonicFrom(Counters previous) => Input >= previous.Input && Cached >= previous.Cached
            && Output >= previous.Output && Reasoning >= previous.Reasoning && Total >= previous.Total;
        public Counters Minus(Counters previous) => new(Input - previous.Input, Cached - previous.Cached,
            Output - previous.Output, Reasoning - previous.Reasoning, Total - previous.Total);
    }
}
