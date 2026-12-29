using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TokenScope.Core.IO;

namespace TokenScope.Core.Harnesses.Collectors;

public sealed class ClineRooCollectorOptions
{
    public IReadOnlyList<string>? GlobalStorageRootOverrides { get; init; }
    public bool ColdFileTiering { get; set; } = true;
    public Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan FullScanInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan HotWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed class ClineRooCollector : IHarnessCollector
{
    public const string ClineExtensionId = "saoudrizwan.claude-dev";
    public const string RooCodeExtensionId = "rooveterinaryinc.roo-cline";

    private const int MaxTextBytes = 64 * 1024;
    private const int MaxCachedTasks = 64;
    private readonly ClineRooCollectorOptions _options;
    private readonly WrapperCheckpoints _checkpoints;
    private readonly ConcurrentDictionary<string, SourceFileTiering> _tiers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Snapshot Value, long Use)> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private long _use;

    public ClineRooCollector(string harnessId, ClineRooCollectorOptions? options = null)
    {
        if (harnessId is not (HarnessIds.Cline or HarnessIds.RooCode))
            throw new ArgumentException("Expected Cline or Roo Code.", nameof(harnessId));
        HarnessId = harnessId;
        _options = options ?? new ClineRooCollectorOptions();
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_options.FullScanInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.HotWindow, TimeSpan.Zero);
        MonotonicMilliseconds = _options.MonotonicMilliseconds;
        _checkpoints = new(HarnessId, _options.CheckpointFlushInterval);
    }

    public string HarnessId { get; }
    public string DisplayName => HarnessId == HarnessIds.Cline ? "Cline" : "Roo Code";
    public HarnessSourceTier SourceTier => HarnessSourceTier.WrapperHarnessTurn;
    public bool SupportsWsl => true;
    internal Func<long> MonotonicMilliseconds { get; set; }
    internal int CachedSessionCount => _sessions.Count;
    internal int DirectoryEnumerationCount { get; private set; }
    internal long SkippedRequests { get; private set; }
    internal bool IsUnfinished(string path) =>
        _tiers.Values.Any(tier => tier.TryGetListed(path, out var file) && file.Unfinished);

    internal sealed record StorageRootCandidate(string StorageRoot, string HostIde, string? WslDistro = null)
    {
        public string RootKey => StorageRoot;
        public string InstanceSlot => WslDistro is null ? HarnessPlatformEnvs.Windows : $"wsl:{WslDistro}";
        public string PlatformEnv => WslDistro is null ? HarnessPlatformEnvs.Windows : HarnessPlatformEnvs.Wsl;
        public HarnessDiscoveryKind DiscoveryKind => WslDistro is null
            ? HarnessDiscoveryKind.LocalProbe : HarnessDiscoveryKind.WslProbe;
        public bool CanStat => WslDistro is null || OperatingSystem.IsWindows();
    }

    internal IReadOnlyList<StorageRootCandidate> BuildCandidateRoots(HarnessDiscoveryContext context)
    {
        var extension = HarnessId == HarnessIds.Cline ? ClineExtensionId : RooCodeExtensionId;
        var candidates = new List<StorageRootCandidate>();
        if (_options.GlobalStorageRootOverrides is { Count: > 0 } roots)
        {
            foreach (var path in roots)
            {
                if (WrapperPaths.Local(path) is { } local)
                    candidates.Add(new(local, "override"));
                else if (WslLocalHomeResolver.TryParseWslLocalPath(path, out var distro, out _, out var normalized))
                {
                    var home = WrapperPaths.Homes(context).FirstOrDefault(h =>
                        string.Equals(h.DistroName, distro, StringComparison.OrdinalIgnoreCase)
                        && normalized.StartsWith(h.HomePath + "\\", StringComparison.OrdinalIgnoreCase));
                    if (home is not null) candidates.Add(new(normalized, "override", home.DistroName));
                }
            }
        }
        else
        {
            if (WrapperPaths.Local(context.RoamingAppDataDirectory) is { } roaming)
            {
                foreach (var host in new[] { "Code", "Code - Insiders", "Cursor", "Windsurf" })
                    candidates.Add(new(Path.Combine(roaming, host, "User", "globalStorage", extension), host));
            }
            foreach (var home in WrapperPaths.Homes(context))
            {
                foreach (var server in new[] { ".vscode-server", ".cursor-server" })
                    candidates.Add(new(WslLocalHomeResolver.CombineHomePath(home.HomePath, server, "data",
                        "User", "globalStorage", extension), server[1..], home.DistroName));
            }
        }
        return candidates.DistinctBy(root => root.StorageRoot, StringComparer.OrdinalIgnoreCase)
            .OrderBy(root => root.WslDistro is not null).ToArray();
    }

    public ValueTask<HarnessProbeResult> ProbeAsync(HarnessDiscoveryContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var disabled = context.DisabledHarnesses.Contains(HarnessId);
        HarnessProbeResult? failure = null;
        if (!disabled)
        {
            foreach (var root in BuildCandidateRoots(context))
            {
                if (!root.CanStat) continue;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new DirectoryInfo(root.StorageRoot);
                    if (!IsDirectory(info.Attributes)) continue;
                    DateTimeOffset modified = info.LastWriteTimeUtc;
                    var state = context.NowUtc - modified <= TimeSpan.FromMinutes(10)
                        ? HarnessInstallState.Active : HarnessInstallState.InstalledIdle;
                    return ValueTask.FromResult(new HarnessProbeResult(HarnessId, root.InstanceSlot, state,
                        root.DiscoveryKind, root.PlatformEnv, root.WslDistro,
                        HarnessFingerprints.HashLocator(root.StorageRoot), context.NowUtc, modified));
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    failure ??= new(HarnessId, root.InstanceSlot, HarnessInstallState.Unavailable, root.DiscoveryKind,
                        root.PlatformEnv, root.WslDistro, HarnessFingerprints.HashLocator(root.StorageRoot),
                        context.NowUtc, ErrorCode: WrapperPaths.Error(ex));
                }
            }
        }
        return ValueTask.FromResult(failure ?? new HarnessProbeResult(HarnessId, HarnessPlatformEnvs.Windows,
            disabled ? HarnessInstallState.Disabled : HarnessInstallState.NotInstalled,
            HarnessDiscoveryKind.LocalProbe, HarnessPlatformEnvs.Windows, null, null, context.NowUtc));
    }

    private static bool IsDirectory(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    // Watcher notifications may arrive concurrently. Accept only tasks/<id>/ui_messages.json
    // and always reconstruct the name from an already verified root.
    internal void NameTaskFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFileName(path), "ui_messages.json",
                StringComparison.OrdinalIgnoreCase)) return;
        var task = Path.GetDirectoryName(path);
        var name = Path.GetFileName(task);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains(':')) return;
        var parent = Path.GetDirectoryName(task);
        foreach (var (root, tier) in _tiers)
        {
            var tasks = WslLocalHomeResolver.CombinePath(root, "tasks");
            if (string.Equals(parent, tasks, StringComparison.OrdinalIgnoreCase))
                tier.Name(Path.Combine(tasks, name, "ui_messages.json"));
        }
    }

    public async Task<HarnessCollectResult> CollectOnceAsync(HarnessCollectContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Probe.InstallState is not (HarnessInstallState.InstalledIdle or HarnessInstallState.Active))
            return _checkpoints.Empty(context);

        var events = new List<HarnessUsageEvent>();
        var changes = new List<Change>();
        string? error = null;
        try
        {
            foreach (var root in BuildCandidateRoots(context.Discovery))
            {
                if (!root.CanStat) continue;
                cancellationToken.ThrowIfCancellationRequested();
                _tiers.TryGetValue(root.RootKey, out var tier);
                try
                {
                    if (!IsDirectory(new DirectoryInfo(root.StorageRoot).Attributes))
                    {
                        tier?.RequireFull();
                        continue;
                    }
                    tier ??= _tiers.GetOrAdd(root.RootKey, _ => new SourceFileTiering(
                        _options.FullScanInterval, _options.HotWindow, unlistedNameForcesFull: false));
                    var issue = await CollectRootAsync(root, tier, context, events, changes, cancellationToken)
                        .ConfigureAwait(false);
                    error ??= issue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    tier?.Fail();
                    error ??= WrapperPaths.Error(ex);
                }
            }

            var written = await WrapperCheckpoints.WriteAsync(context.Store, events, cancellationToken).ConfigureAwait(false);
            foreach (var change in changes)
            {
                _checkpoints.Stage(context, change.Checkpoint);
                Remember(change.Checkpoint.SourcePath, change.State);
            }
            return await _checkpoints.FinishAsync(context, events, written, error, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            foreach (var tier in _tiers.Values) tier.Fail();
            throw;
        }
    }

    private async Task<string?> CollectRootAsync(StorageRootCandidate root, SourceFileTiering tier,
        HarnessCollectContext context, List<HarnessUsageEvent> events, List<Change> changes, CancellationToken token)
    {
        var started = MonotonicMilliseconds();
        if (!_options.ColdFileTiering || context.FullScan) tier.RequireFull();
        var round = tier.Begin(started);
        var tasks = WslLocalHomeResolver.CombinePath(root.StorageRoot, "tasks");
        var seen = round.Full ? new List<SourceFileSeen>() : null;
        var paths = round.Full ? Enumerate(tasks, token) : tier.HotFiles.Keys.Union(round.Named, StringComparer.OrdinalIgnoreCase);
        string? error = null;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var modified = DateTime.MinValue;
            var unfinished = false;
            try
            {
                var directory = Path.GetDirectoryName(path) ?? throw new IOException();
                if (!round.Full && (!IsDirectory(File.GetAttributes(tasks)) || !IsDirectory(File.GetAttributes(directory))))
                    throw new IOException();
                var info = new FileInfo(path);
                if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new IOException();
                modified = info.LastWriteTimeUtc;
                var saved = await _checkpoints.LoadAsync(context.Store, path, token).ConfigureAwait(false);
                var change = ReadTask(root, directory, info, saved, events, context.NowUtc, token);
                if (change is not null)
                {
                    changes.Add(change);
                    if (change.Checkpoint.ByteOffset > (saved?.ByteOffset ?? 0)
                        || change.Checkpoint.RecordsSeen > (saved?.RecordsSeen ?? 0)
                        || change.HasNewUsage) tier.MarkRead(path);
                }
                unfinished = (change?.Checkpoint ?? saved) is { Completed: false };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                tier.RequireFull();
                unfinished = true;
                error ??= ex is JsonException ? "json_parse_failed" : WrapperPaths.Error(ex);
            }
            seen?.Add(new(path, modified, unfinished, root.RootKey));
        }

        if (seen is not null)
        {
            tier.CompleteFull(started, context.NowUtc.UtcDateTime, seen, completedMilliseconds: MonotonicMilliseconds());
            var prefix = tasks + Path.DirectorySeparatorChar;
            bool Removed(string path) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !tier.TryGetListed(path, out _);
            foreach (var path in _sessions.Keys.Where(Removed).ToArray()) _sessions.Remove(path);
            _checkpoints.ForgetWhere(Removed);
        }
        return error;
    }

    private List<string> Enumerate(string tasks, CancellationToken token)
    {
        if (!IsDirectory(new DirectoryInfo(tasks).Attributes)) return [];
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        DirectoryEnumerationCount++;
        var paths = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(tasks, "*", options))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(dir, "ui_messages.json");
            if (string.IsNullOrWhiteSpace(Path.GetFileName(dir))) continue;
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                    paths.Add(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Let the per-file read report this task as unfinished without losing its siblings.
                paths.Add(path);
            }
        }
        return paths;
    }

    private sealed record Snapshot(TaskMetadata Metadata, HashSet<string>? BeyondPending);
    private sealed record Change(HarnessCheckpoint Checkpoint, Snapshot State, bool HasNewUsage);
    private readonly record struct TaskMetadata(long Length, long Ticks, string? Model, string? Provider);

    private void Remember(string path, Snapshot snapshot)
    {
        _sessions[path] = (snapshot, ++_use);
        if (_sessions.Count > MaxCachedTasks)
            _sessions.Remove(_sessions.MinBy(static pair => pair.Value.Use).Key);
    }

    private Change? ReadTask(StorageRootCandidate root, string directory, FileInfo file, HarnessCheckpoint? saved,
        List<HarnessUsageEvent> events, DateTimeOffset now, CancellationToken token)
    {
        var path = file.FullName;
        var length = file.Length;
        DateTimeOffset modified = file.LastWriteTimeUtc;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        if (stream.Length != length) throw new IOException();

        var previous = _sessions.TryGetValue(path, out var entry) ? entry.Value : null;
        if (previous is not null) Remember(path, previous);
        var identity = Identity(stream, length);
        var same = saved is not null && length == saved.ByteOffset && identity == saved.FileIdentity;
        if (same && saved?.LastWriteUtc == modified) return null;

        // ui_messages.json is an array snapshot. An append replaces the closing
        // bracket with a comma, so verify the old end with that one byte restored.
        var appended = saved is { ByteOffset: > 0 } && length > saved.ByteOffset
            && Identity(stream, saved.ByteOffset, restoreBracket: true) == saved.FileIdentity;
        stream.Position = 0;
        var records = new List<ClineApiRequestRecord>();
        var result = ParseUiMessages(stream, records.Add, token);
        if (!result.Succeeded) throw new JsonException();
        if (stream.Length != length || File.GetLastWriteTimeUtc(path) != file.LastWriteTimeUtc)
            throw new IOException();

        // A pending request may acquire usage in place. The digest of settled
        // records distinguishes this from a replacement of earlier turns.
        var first = 0;
        if (saved is { RecordsSeen: > 0 } && saved.RecordsSeen <= records.Count && length >= saved.ByteOffset
            && (same || appended || !saved.Completed)
            && saved.CursorToken == Cursor(records, (int)saved.RecordsSeen))
            first = (int)saved.RecordsSeen;

        var metadata = ReadMetadata(directory, previous?.Metadata ?? default);
        var taskId = Path.GetFileName(directory) ?? throw new IOException();
        var locator = HarnessFingerprints.HashLocator(path);
        var before = events.Count;
        var settled = first;
        HashSet<string>? beyond = null;
        for (var i = first; i < records.Count; i++)
        {
            var r = records[i];
            if (!r.HasUsage)
            {
                if (r.IsInvalidOrTruncated && i == settled) settled++;
                SkippedRequests++;
                continue;
            }

            // File mtime is useful as a fallback observation, but cannot identify
            // a turn: every later write to this file would give it a new key.
            var key = FormattableString.Invariant($"{HarnessId}:{root.InstanceSlot}:{taskId}:{r.Ordinal}:{r.KeyTime}");
            if (i == settled) settled++;
            else (beyond ??= new(StringComparer.Ordinal)).Add(key);
            if (previous?.BeyondPending?.Contains(key) == true) continue;

            var model = r.ModelRaw ?? metadata.Model;
            var counts = HarnessTokenBreakdown.FromInclusiveInputUsage(r.TokensIn ?? 0, r.CacheReads ?? 0,
                r.CacheWrites ?? 0, 0, r.TokensOut ?? 0);
            var exact = r.HasValidTimestamp && r.TokensIn.HasValue && r.TokensOut.HasValue
                && r.CacheReads.HasValue && r.CacheWrites.HasValue;
            events.Add(new HarnessUsageEvent
            {
                EventKey = key,
                HarnessId = HarnessId,
                HarnessSourceTier = SourceTier,
                BillingProviderId = BillingProviderIds.Resolve(r.ProviderRaw ?? metadata.Provider, model),
                BillingMode = BillingMode.ApiMetered,
                SessionId = taskId,
                TurnId = FormattableString.Invariant($"{taskId}:{r.Ordinal}"),
                ResponseId = r.RequestId,
                ObservedAt = r.HasValidTimestamp ? r.TimestampUtc : modified,
                ModelRaw = model,
                ModelNormalized = HarnessFingerprints.NormalizeModel(model),
                FreshInputTokens = counts.FreshInputTokens,
                CachedInputTokens = counts.CachedInputTokens,
                CacheWrite5mTokens = counts.CacheWrite5mTokens,
                OutputTokens = counts.OutputTokens,
                CostUsd = r.CostUsd,
                Exactness = exact ? HarnessExactness.Exact : HarnessExactness.Partial,
                PlatformEnv = root.PlatformEnv,
                SourceLocatorHash = locator,
                SourcePosition = FormattableString.Invariant($"api_req:{r.Ordinal}"),
                IngestedAt = now
            });
        }

        var checkpoint = new HarnessCheckpoint(HarnessId, path, length, length, modified, identity,
            Cursor(records, settled), settled, !result.HasPendingApiReq, now);
        return new(checkpoint, new(metadata, beyond), events.Count > before);
    }

    private static string Cursor(List<ClineApiRequestRecord> records, int count)
    {
        if (count == 0) return "count:0:last:0:";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[5 * sizeof(long)];
        for (var i = 0; i < count; i++)
        {
            var r = records[i];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, r.KeyTime);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], r.TokensIn ?? -1);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], r.TokensOut ?? -1);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[24..], r.CacheWrites ?? -1);
            BinaryPrimitives.WriteInt64LittleEndian(bytes[32..], r.CacheReads ?? -1);
            hash.AppendData(bytes);
        }
        var digest = Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 8));
        return FormattableString.Invariant($"count:{count}:last:{records[count - 1].KeyTime}:{digest}");
    }

    private static string Identity(Stream stream, long offset, bool restoreBracket = false)
    {
        Span<byte> sample = stackalloc byte[(int)Math.Min(offset, 256)];
        stream.Position = 0;
        stream.ReadExactly(sample);
        if (restoreBracket && offset == sample.Length) sample[^1] = (byte)']';
        var head = Convert.ToHexString(SHA256.HashData(sample));
        stream.Position = offset - sample.Length;
        stream.ReadExactly(sample);
        if (restoreBracket) sample[^1] = (byte)']';
        var tail = Convert.ToHexString(SHA256.HashData(sample));
        return FormattableString.Invariant($"v1:{head}:{tail}:{offset}");
    }

    private static TaskMetadata ReadMetadata(string directory, TaskMetadata cached)
    {
        try
        {
            var file = new FileInfo(Path.Combine(directory, "task_metadata.json"));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0
                || file.Length is <= 0 or > MaxTextBytes) return default;
            var length = (int)file.Length;
            var ticks = file.LastWriteTimeUtc.Ticks;
            if (length == cached.Length && ticks == cached.Ticks) return cached;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            if (stream.Length != length) return default;
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                stream.ReadExactly(buffer.AsSpan(0, length));
                var fields = ReadFields(buffer.AsSpan(0, length), metadata: true);
                return new(length, ticks, fields.ModelRaw, fields.ProviderRaw);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return default;
        }
    }

    internal readonly record struct ClineApiRequestRecord(
        int Ordinal, bool HasValidTimestamp, DateTimeOffset TimestampUtc, long? TokensIn, long? TokensOut,
        long? CacheWrites, long? CacheReads, decimal? CostUsd, string? ModelRaw, string? ProviderRaw,
        string? RequestId, bool IsInvalidOrTruncated)
    {
        public bool HasUsage => !IsInvalidOrTruncated
            && (TokensIn is > 0 || TokensOut is > 0 || CacheReads is > 0 || CacheWrites is > 0);
        public long KeyTime => HasValidTimestamp ? TimestampUtc.ToUnixTimeMilliseconds() : -1;
    }

    internal readonly record struct ClineUiMessagesParseResult(
        bool Succeeded, int TotalApiReqStartedCount, bool HasPendingApiReq, int SkippedInvalidApiReqCount);

    private enum Field { Other, Model, ModelId, ModelUsage, Provider, ApiProvider, RequestId, Input, Output, CacheWrites, CacheReads, Cost }

    private static ClineApiRequestRecord ReadFields(ReadOnlySpan<byte> json, bool metadata)
    {
        var reader = new Utf8JsonReader(json.StartsWith(Encoding.UTF8.Preamble) ? json[3..] : json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        long? input = null, output = null, writes = null, reads = null;
        decimal? cost = null;
        string? model = null, provider = null, apiProvider = null, requestId = null;
        string? modelId = null, usageModel = null, usageProvider = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var field = reader.ValueTextEquals("model"u8) ? Field.Model
                : reader.ValueTextEquals("provider"u8) ? Field.Provider
                : reader.ValueTextEquals("apiProvider"u8) ? Field.ApiProvider
                : metadata && (reader.ValueTextEquals("modelId"u8) || reader.ValueTextEquals("apiModelId"u8)) ? Field.ModelId
                : metadata && reader.ValueTextEquals("model_usage"u8) ? Field.ModelUsage
                : metadata ? Field.Other
                : reader.ValueTextEquals("requestId"u8) ? Field.RequestId
                : reader.ValueTextEquals("tokensIn"u8) ? Field.Input
                : reader.ValueTextEquals("tokensOut"u8) ? Field.Output
                : reader.ValueTextEquals("cacheWrites"u8) ? Field.CacheWrites
                : reader.ValueTextEquals("cacheReads"u8) ? Field.CacheReads
                : reader.ValueTextEquals("cost"u8) ? Field.Cost : Field.Other;
            if (!reader.Read()) throw new JsonException();
            if (field == Field.ModelUsage && reader.TokenType == JsonTokenType.StartArray)
            {
                (usageModel, usageProvider) = ReadModelHistory(ref reader);
            }
            else if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 512
                && field is Field.Model or Field.ModelId or Field.Provider or Field.ApiProvider or Field.RequestId)
            {
                var value = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(value)) continue;
                switch (field)
                {
                    case Field.Model: model = value; break;
                    case Field.ModelId: modelId = value; break;
                    case Field.Provider: provider = value; break;
                    case Field.ApiProvider: apiProvider = value; break;
                    case Field.RequestId: requestId = value; break;
                }
            }
            else if (reader.TokenType == JsonTokenType.Number && reader.TryGetDecimal(out var number) && number >= 0)
            {
                if (field == Field.Cost) cost = number;
                else if (number <= long.MaxValue && decimal.Truncate(number) == number)
                {
                    switch (field)
                    {
                        case Field.Input: input = (long)number; break;
                        case Field.Output: output = (long)number; break;
                        case Field.CacheWrites: writes = (long)number; break;
                        case Field.CacheReads: reads = (long)number; break;
                    }
                }
            }
            else reader.Skip();
        }
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) throw new JsonException();
        return new(0, false, default, input, output, writes, reads, cost, model ?? modelId ?? usageModel,
            provider ?? apiProvider ?? usageProvider, requestId, false);
    }

    private static (string? Model, string? Provider) ReadModelHistory(ref Utf8JsonReader reader)
    {
        string? usageModel = null, usageProvider = null;
        // Cline also stores per-model history. Use the last available fields
        // as a fallback for missing top-level metadata.
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
            string? candidateModel = null, candidateProvider = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var isModel = reader.ValueTextEquals("model_id"u8);
                var isProvider = reader.ValueTextEquals("model_provider_id"u8);
                if (!reader.Read()) throw new JsonException();
                if (reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 512)
                {
                    if (isModel) candidateModel = reader.GetString()?.Trim();
                    if (isProvider) candidateProvider = reader.GetString()?.Trim();
                }
                else reader.Skip();
            }
            if (!string.IsNullOrEmpty(candidateModel)) usageModel = candidateModel;
            if (!string.IsNullOrEmpty(candidateProvider)) usageProvider = candidateProvider;
        }
        return (usageModel, usageProvider);
    }

    public ValueTask DisposeAsync() => _checkpoints.DisposeAsync();

    internal static ClineUiMessagesParseResult ParseUiMessages(Stream stream, Action<ClineApiRequestRecord> onRecord,
        CancellationToken cancellationToken = default)
    {
        var block = ArrayPool<byte>.Shared.Rent(32 * 1024);
        var text = ArrayPool<byte>.Shared.Rent(MaxTextBytes);
        try
        {
            return new MessageReader(stream, block, text, onRecord, cancellationToken).Read();
        }
        catch (JsonException) { return default; }
        finally
        {
            ArrayPool<byte>.Shared.Return(block, clearArray: true);
            ArrayPool<byte>.Shared.Return(text, clearArray: true);
        }
    }

    // Utf8JsonReader owns the grammar and nesting. A single unterminated string
    // can exceed its input block. Only in that case do we scan to the matching
    // quote and feed the reader an empty string in its place.
    private sealed class MessageReader(Stream stream, byte[] block, byte[] text,
        Action<ClineApiRequestRecord> emit, CancellationToken token)
    {
        private enum Property { Other, Type, Say, Timestamp, Text }
        private Property _property;
        private bool _closed;
        private bool _message;
        private bool _typeAllowed;
        private bool? _api;
        private DateTimeOffset? _time;
        private int _textLength;
        private bool _longText;
        private int _ordinal;
        private bool _pending;
        private int _skipped;

        public ClineUiMessagesParseResult Read()
        {
            var state = new JsonReaderState();
            var buffered = stream.ReadAtLeast(block.AsSpan(), 3, throwOnEndOfStream: false);
            if (block.AsSpan(0, buffered).StartsWith(Encoding.UTF8.Preamble))
            {
                block.AsSpan(3, buffered - 3).CopyTo(block);
                buffered -= 3;
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = buffered == block.Length ? 0 : stream.Read(block, buffered, block.Length - buffered);
                var final = buffered < block.Length && read == 0;
                buffered += read;
                var reader = new Utf8JsonReader(block.AsSpan(0, buffered), final, state);
                while (reader.Read()) Accept(ref reader);
                if (final) return new(_closed, _ordinal, _pending, _skipped);
                state = reader.CurrentState;
                var used = (int)reader.BytesConsumed;
                buffered -= used;
                if (buffered == block.Length) buffered = SkipLongString();
                else if (buffered > 0) block.AsSpan(used, buffered).CopyTo(block);
            }
        }

        private bool NeedsText => _message && _property == Property.Text && _typeAllowed && _api != false;

        private void Accept(ref Utf8JsonReader reader)
        {
            var kind = reader.TokenType;
            if (reader.CurrentDepth == 0)
            {
                if (kind is not (JsonTokenType.StartArray or JsonTokenType.EndArray)) throw new JsonException();
                _closed = kind == JsonTokenType.EndArray;
                return;
            }
            if (reader.CurrentDepth == 1)
            {
                if (kind == JsonTokenType.StartObject)
                {
                    _message = _typeAllowed = true;
                    _api = null;
                    _time = null;
                    _textLength = -1;
                    _property = Property.Other;
                }
                else if (kind == JsonTokenType.EndObject)
                {
                    if (_message && _api == true && _typeAllowed) FinishRequest();
                    _message = false;
                }
                return;
            }

            if (!_message || reader.CurrentDepth != 2) return;
            if (kind == JsonTokenType.PropertyName)
            {
                _property = reader.ValueTextEquals("ts"u8) ? Property.Timestamp
                    : reader.ValueTextEquals("say"u8) ? Property.Say
                    : reader.ValueTextEquals("type"u8) ? Property.Type
                    : reader.ValueTextEquals("text"u8) ? Property.Text : Property.Other;
                return;
            }

            switch (_property)
            {
                case Property.Type:
                    _typeAllowed = kind == JsonTokenType.String && reader.ValueTextEquals("say"u8);
                    break;
                case Property.Say:
                    _api = kind == JsonTokenType.String && reader.ValueTextEquals("api_req_started"u8);
                    break;
                case Property.Timestamp:
                    if (kind == JsonTokenType.Number && reader.TryGetInt64(out var ms)
                        && ms is >= 0 and <= 253_402_300_799_999L)
                        _time = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                    else if (kind == JsonTokenType.String && reader.TryGetDateTimeOffset(out var time))
                        _time = time.ToUniversalTime();
                    else _time = null;
                    break;
                case Property.Text:
                    // text may precede say. Defer parsing captured bytes until
                    // the enclosing object confirms both discriminators.
                    if (!_longText)
                    {
                        try { _textLength = NeedsText && kind == JsonTokenType.String ? reader.CopyString(text.AsSpan()) : -1; }
                        catch (InvalidOperationException ex) { throw new JsonException("Invalid message string.", ex); }
                    }
                    _longText = false;
                    break;
            }
            _property = Property.Other;
        }

        private void FinishRequest()
        {
            ClineApiRequestRecord record;
            try
            {
                record = _textLength > 0 ? ReadFields(text.AsSpan(0, _textLength), metadata: false)
                    : new ClineApiRequestRecord { IsInvalidOrTruncated = true };
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                record = new ClineApiRequestRecord { IsInvalidOrTruncated = true };
            }
            if (record.IsInvalidOrTruncated) _skipped++;
            else if (!record.HasUsage) _pending = true;
            emit(record with
            {
                Ordinal = _ordinal++,
                TimestampUtc = _time.GetValueOrDefault(),
                HasValidTimestamp = _time.HasValue
            });
        }

        private int SkipLongString()
        {
            var position = 0;
            var end = block.Length;
            while (position < end && IsSpace(block[position])) position++;
            var comma = position < end && block[position] == ',';
            if (comma) position++;
            while (position < end && IsSpace(block[position])) position++;
            if (position == end)
            {
                if (comma) block[0] = (byte)',';
                return comma ? 1 : 0;
            }
            if (block[position++] != '"') throw new JsonException();

            var capture = NeedsText;
            var length = 0;
            while (true)
            {
                var value = Next();
                if (value == '"') break;
                if (value < 0x20) throw new JsonException();
                if (value == '\\')
                {
                    var escape = Next();
                    if (escape == 'u')
                    {
                        var code = Hex4();
                        if (!capture) continue;
                        Rune rune;
                        if (char.IsHighSurrogate(code))
                        {
                            if (Next() != '\\' || Next() != 'u' || !Rune.TryCreate(code, Hex4(), out rune))
                                throw new JsonException();
                        }
                        else if (!Rune.TryCreate(code, out rune)) throw new JsonException();
                        if (!rune.TryEncodeToUtf8(text.AsSpan(length, MaxTextBytes - length), out var bytes))
                            capture = false;
                        else length += bytes;
                        continue;
                    }
                    value = escape switch
                    {
                        (byte)'"' or (byte)'\\' or (byte)'/' => escape,
                        (byte)'b' => (byte)'\b',
                        (byte)'f' => (byte)'\f',
                        (byte)'n' => (byte)'\n',
                        (byte)'r' => (byte)'\r',
                        (byte)'t' => (byte)'\t',
                        _ => throw new JsonException()
                    };
                }
                if (capture && length == MaxTextBytes) capture = false;
                if (capture) text[length++] = value;
            }

            if (NeedsText)
            {
                _longText = true;
                _textLength = capture ? length : -1;
            }

            var prefix = comma ? 3 : 2;
            block.AsSpan(position, end - position).CopyTo(block.AsSpan(prefix));
            if (comma) block[0] = (byte)',';
            block[prefix - 2] = block[prefix - 1] = (byte)'"';
            return prefix + end - position;

            byte Next()
            {
                if (position == end)
                {
                    token.ThrowIfCancellationRequested();
                    // Leave room for the synthetic token even if the very first
                    // byte in the next block is the terminating quote.
                    position = 3;
                    end = position + stream.Read(block, position, block.Length - position);
                    if (end == position) throw new JsonException();
                }
                return block[position++];
            }

            char Hex4()
            {
                var code = 0;
                for (var i = 0; i < 4; i++)
                {
                    var b = Next();
                    if (!char.IsAsciiHexDigit((char)b)) throw new JsonException();
                    code = code * 16 + (b <= '9' ? b - '0' : (b | 32) - 'a' + 10);
                }
                return (char)code;
            }
        }

        private static bool IsSpace(byte value) => value is 9 or 10 or 13 or 32;
    }
}

// The two wrapper collectors share path validation, but only Cline/Roo reads
// task data through a WSL home. Cursor uses the home for discovery only.
internal static class WrapperPaths
{
    public static string? Local(string? candidate)
    {
        var path = candidate?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)
            || (path.Length >= 2 && (path[0] is '/' or '\\') && (path[1] is '/' or '\\'))) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    public static IEnumerable<WslDistroHome> Homes(HarnessDiscoveryContext context)
    {
        foreach (var home in context.WslHomes)
        {
            if (home.IsReachable && WslLocalHomeResolver.TryParseWslLocalPath(home.HomePath, out var distro,
                    out _, out var normalized) && distro.Equals(home.DistroName, StringComparison.OrdinalIgnoreCase))
                yield return home with { HomePath = normalized };
        }
    }

    public static string Error(Exception error) => error is UnauthorizedAccessException ? "access_denied" : "io_error";
}

// One buffer per collector. Cache the store's answer (including absence) separately
// from the LRU of parsed data so eviction cannot replay unflushed usage.
internal sealed class WrapperCheckpoints
{
    private readonly string _id;
    private readonly TimeSpan _interval;
    private readonly Dictionary<string, HarnessCheckpoint?> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HarnessCheckpoint> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private IHarnessUsageStore? _store;
    private DateTimeOffset _since;

    public WrapperCheckpoints(string id, TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero);
        _id = id;
        _interval = interval;
    }

    public HarnessCollectResult Empty(HarnessCollectContext context, string? error = null) =>
        new(_id, context.Probe.InstanceSlot, 0, 0, 0, 0, 0, 0, ErrorCode: error);

    public async ValueTask<HarnessCheckpoint?> LoadAsync(IHarnessUsageStore store, string path, CancellationToken token)
    {
        if (_dirty.TryGetValue(path, out var pending)) return pending;
        if (!_known.TryGetValue(path, out var saved))
            _known[path] = saved = await store.GetCheckpointAsync(_id, path, token).ConfigureAwait(false);
        return saved;
    }

    public void ForgetWhere(Func<string, bool> removed)
    {
        foreach (var path in _known.Keys.Where(removed).ToArray()) _known.Remove(path);
    }

    public static async Task<HarnessUsageWriteResult?> WriteAsync(IHarnessUsageStore store,
        List<HarnessUsageEvent> events, CancellationToken token) =>
        events.Count == 0 ? null : await store.UpsertUsageEventsAsync(events, token).ConfigureAwait(false);

    public void Stage(HarnessCollectContext context, HarnessCheckpoint checkpoint)
    {
        var path = checkpoint.SourcePath;
        if (_known.TryGetValue(path, out var old) && old is not null
            && (old with { UpdatedAt = checkpoint.UpdatedAt }) == checkpoint) return;
        if (_dirty.Count == 0) _since = context.NowUtc;
        _store = context.Store;
        _known[path] = _dirty[path] = checkpoint;
    }

    public async Task<HarnessCollectResult> FinishAsync(HarnessCollectContext context,
        List<HarnessUsageEvent> events, HarnessUsageWriteResult? written, string? error, CancellationToken token)
    {
        var flushed = 0;
        if (_dirty.Count > 0 && context.NowUtc - _since >= _interval)
        {
            await context.Store.UpsertCheckpointsAsync(_dirty.Values.ToArray(), token).ConfigureAwait(false);
            flushed = _dirty.Count;
            _dirty.Clear();
        }
        return new(_id, context.Probe.InstanceSlot, events.Count, written?.InsertedCount ?? 0,
            written?.SupersededCount ?? 0, written?.CorroborationOnlyCount ?? 0, written?.DuplicateCount ?? 0,
            flushed, events.Count == 0 ? null : events.Max(e => e.ObservedAt), error);
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not { } store || _dirty.Count == 0) return;
        var batch = _dirty.Values.ToArray();
        _dirty.Clear();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        var token = timeout.Token;
        try
        {
            // Microsoft.Data.Sqlite can block before returning the Task.
            await Task.Run(() => store.UpsertCheckpointsAsync(batch, token), token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A later scan can replay stable keys if the shutdown flush failed.
        }
    }
}
