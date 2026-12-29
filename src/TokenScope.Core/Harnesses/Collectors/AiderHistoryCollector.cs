using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TokenScope.Core.Harnesses.Collectors;

public sealed class AiderHistoryCollectorOptions
{
    public IReadOnlyList<string>? ProjectRootOverrides { get; init; }
    public bool ColdFileTiering { get; set; } = true;
    public Func<long> MonotonicMilliseconds { get; init; } = static () => Environment.TickCount64;
    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
    public TimeSpan FullScanInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HotWindow { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan CheckpointFlushInterval { get; init; } = TimeSpan.FromSeconds(30);
}

public sealed class AiderHistoryCollector : IHarnessCollector
{
    private const string HistoryName = ".aider.chat.history.md";
    private const string ChatHeader = "# aider chat started at ";
    private static readonly Regex Summary = new(
        @"^(?:>\s*)?(?:#+\s*)?Tokens:\s*(?<sent>[0-9][0-9.,]*)\s*(?<sentUnit>[km]?)\s+sent," +
        @"\s*(?<recv>[0-9][0-9.,]*)\s*(?<recvUnit>[km]?)\s+received" +
        @"(?:,\s*(?<cw>[0-9][0-9.,]*)\s*(?<cwUnit>[km]?)\s+cache write)?" +
        @"(?:,\s*(?<ch>[0-9][0-9.,]*)\s*(?<chUnit>[km]?)\s+cache hit)?" +
        @"(?:\.\s*Cost:\s*\$(?<cost>[0-9]+(?:\.[0-9]+)?))?\.?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly AiderHistoryCollectorOptions _options;
    private readonly LocalUsageTail _tail;

    public AiderHistoryCollector(AiderHistoryCollectorOptions? options = null)
    {
        _options = options ?? new();
        _tail = new(HarnessId, false, _options.FullScanInterval, _options.HotWindow,
            _options.CheckpointFlushInterval, _options.MonotonicMilliseconds, _options.UtcNow);
    }

    public string HarnessId => HarnessIds.Aider;
    public string DisplayName => "Aider";
    public HarnessSourceTier SourceTier => HarnessSourceTier.FallbackEstimate;
    public bool SupportsWsl => true;
    internal long LastBytesRead => _tail.LastBytesRead;
    internal int CachedSessionCount => _tail.CachedSessionCount;
    internal int LastFullRounds => _tail.LastFullRounds;
    internal long SkippedSummaries { get; private set; }
    internal void Name(string path) => _tail.Name(path);

    private IEnumerable<LocalUsageSource> Sources(HarnessDiscoveryContext context)
    {
        var roots = _options.ProjectRootOverrides ?? context.KnownProjectRoots;
        foreach (var root in LocalUsageSource.Candidates(context, roots))
            yield return root with { FilePath = WslLocalHomeResolver.CombinePath(root.FilePath, HistoryName) };
    }

    public ValueTask<HarnessProbeResult> ProbeAsync(
        HarnessDiscoveryContext context, CancellationToken cancellationToken = default) =>
        LocalUsageSource.Probe(HarnessId, context, Sources(context), directory: false, cancellationToken);

    public Task<HarnessCollectResult> CollectOnceAsync(
        HarnessCollectContext context, CancellationToken cancellationToken = default) =>
        _tail.CollectAsync(context, Sources(context.Discovery), _options.ColdFileTiering,
            ParseHistoryAppend, cancellationToken);

    private async Task<LocalTailResult> ParseHistoryAppend(
        FileStream stream, LocalUsageSource source, DateTime lastWriteUtc, HarnessCheckpoint? previous,
        List<HarnessUsageEvent> events, CancellationToken cancellationToken)
    {
        var workspace = Path.GetDirectoryName(source.FilePath)!;
        var workspaceHash = HarnessFingerprints.ComputeSha256Hex(workspace.ToLowerInvariant())[..16];
        var locatorHash = HarnessFingerprints.HashLocator(source.FilePath);
        var start = stream.Position;
        var end = stream.Length;
        var lineStart = start;
        var state = new ChatState(previous?.CursorToken);
        // Only metadata can fit in a summary line. Skip long code and prompt lines without decoding them.
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var line = ArrayPool<byte>.Shared.Rent(4096);
        var used = 0;
        var oversized = false;
        try
        {
            while (stream.Position < end)
            {
                var block = stream.Position;
                var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(end - block, buffer.Length)),
                    cancellationToken).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException();
                for (var index = 0; index < count;)
                {
                    var newline = Array.IndexOf(buffer, (byte)'\n', index, count - index);
                    var length = (newline < 0 ? count : newline) - index;
                    if (used + length > line.Length) oversized = true;
                    if (!oversized)
                    {
                        Buffer.BlockCopy(buffer, index, line, used, length);
                        used += length;
                    }
                    if (newline < 0) break;
                    var lineEnd = block + newline + 1;
                    if (!oversized && used > 0)
                    {
                        var text = Encoding.UTF8.GetString(line, 0, used).TrimStart('\uFEFF').Trim();
                        if (!state.Update(text) && text.Contains("Tokens:", StringComparison.OrdinalIgnoreCase))
                        {
                            if (TryParseSummaryLine(text, out var tokens, out var cost))
                            {
                                events.Add(new HarnessUsageEvent
                                {
                                    EventKey = $"aider:{workspaceHash}:{lineEnd}:{HarnessFingerprints.ComputeSha256Hex(text)[..16]}",
                                    HarnessId = HarnessId,
                                    HarnessSourceTier = SourceTier,
                                    SessionId = $"aider:{workspaceHash}",
                                    TurnId = $"offset:{lineEnd}",
                                    ObservedAt = state.StartedAt ?? new DateTimeOffset(lastWriteUtc),
                                    ModelRaw = state.Model,
                                    ModelNormalized = HarnessFingerprints.NormalizeModel(state.Model),
                                    BillingProviderId = BillingProviderIds.Resolve(null, state.Model),
                                    BillingMode = BillingMode.Unknown,
                                    FreshInputTokens = tokens.FreshInputTokens,
                                    CachedInputTokens = tokens.CachedInputTokens,
                                    CacheWrite5mTokens = tokens.CacheWrite5mTokens,
                                    OutputTokens = tokens.OutputTokens,
                                    CostUsd = cost,
                                    Exactness = HarnessExactness.Estimated,
                                    PlatformEnv = source.Platform,
                                    SourceLocatorHash = locatorHash,
                                    SourcePosition = $"bytes:{lineStart}-{lineEnd}"
                                });
                            }
                            else SkippedSummaries++;
                        }
                    }
                    index = newline + 1;
                    used = 0;
                    oversized = false;
                    lineStart = lineEnd;
                }
            }
            return new(lineStart, state.Cursor, stream.Position - start);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(line, clearArray: true);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private sealed class ChatState
    {
        internal string? Model { get; private set; }
        internal DateTimeOffset? StartedAt { get; private set; }

        // Keep the chat time with the model so an append after restart stays in its original UTC bucket.
        internal string Cursor => StartedAt is { } time
            ? FormattableString.Invariant($"model:{Model}\nstarted:{time:O}") : $"model:{Model}";

        internal ChatState(string? cursor)
        {
            if (cursor is null || !cursor.StartsWith("model:", StringComparison.Ordinal)) return;
            var parts = cursor[6..].Split("\nstarted:", 2, StringSplitOptions.None);
            if (parts[0].Length != 0) Model = parts[0];
            if (parts.Length == 2 && DateTimeOffset.TryParseExact(parts[1], "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var time)) StartedAt = time;
        }

        internal bool Update(string line)
        {
            if (line.StartsWith(ChatHeader, StringComparison.OrdinalIgnoreCase))
            {
                if (DateTimeOffset.TryParseExact(line[ChatHeader.Length..], "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var time)) StartedAt = time;
                return true;
            }

            var text = line.TrimStart('>', ' ');
            if (text.StartsWith("#### /model ", StringComparison.OrdinalIgnoreCase)) text = text[12..];
            else if (text.StartsWith("Model:", StringComparison.OrdinalIgnoreCase)) text = text[6..];
            else return false;

            var model = text.Trim();
            var end = model.AsSpan().IndexOfAny(' ', '\t');
            if (end >= 0) model = model[..end];
            if (model.Length is > 0 and <= 256) Model = model;
            return true;
        }
    }

    internal static bool TryParseSummaryLine(string line, out HarnessTokenBreakdown tokens, out decimal? cost)
    {
        tokens = default;
        cost = null;
        var match = Summary.Match(line);
        if (!match.Success || !Quantity(match, "sent", out var sent) || !Quantity(match, "recv", out var received)
            || !Quantity(match, "cw", out var write) || !Quantity(match, "ch", out var hit)) return false;
        if (match.Groups["cost"].Success)
        {
            if (!decimal.TryParse(match.Groups["cost"].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var amount)) return false;
            cost = amount;
        }
        tokens = HarnessTokenBreakdown.FromInclusiveInputUsage(sent, hit, write, 0, received);
        return true;
    }

    private static bool Quantity(Match match, string name, out long count)
    {
        count = 0;
        if (!match.Groups[name].Success) return true;
        var scale = match.Groups[name + "Unit"].Value switch
        {
            "k" or "K" => 1_000,
            "m" or "M" => 1_000_000,
            _ => 1
        };
        if (!decimal.TryParse(match.Groups[name].Value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var value) || value > (decimal)long.MaxValue / scale) return false;
        count = (long)decimal.Round(value * scale, 0, MidpointRounding.AwayFromZero);
        return true;
    }

    public ValueTask DisposeAsync() => _tail.DisposeAsync();
}
