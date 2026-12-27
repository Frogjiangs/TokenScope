using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;

namespace TokenScope.Core.T3Code;

public sealed partial class T3CodeAnalyticsService
{
    private ClaudeCodeStore? _claudeLedger;
    private Func<ClaudeCodeCollectorStatus>? _claudeStatus;

    internal void AttachClaudeLedger(ClaudeCodeStore store, Func<ClaudeCodeCollectorStatus> status)
    {
        _claudeLedger = store;
        _claudeStatus = status;
    }

    private sealed record ClaudeTurns(SourceRead[] Reads, ClaudeT3TurnRef[] Turns);
    private ClaudeTurns? _claudeTurns;

    /// <summary>
    /// The turns <see cref="T3ClaudeTurnReader"/> reads, from what is followed here, and the same list for as long as
    /// nothing in it has changed. Null when that does not say enough: a source could not be read, or the requested
    /// model of a turn was left out.
    /// </summary>
    internal async Task<IReadOnlyList<ClaudeT3TurnRef>?> ReadClaudeTurnsAsync(CancellationToken cancellationToken)
    {
        var reads = new List<SourceRead>();
        foreach (var location in ResolveLocations().Where(static location => Directory.Exists(location.Root)))
            reads.Add(await ReadSourceAsync(location, cancellationToken, includeRequested: false));
        if (reads.Count == 0 || reads.Any(static read => !read.Readable)) return null;
        if (Volatile.Read(ref _claudeTurns) is { } known && known.Reads.SequenceEqual(reads)) return known.Turns;

        // As in the reader: evidence is taken from every copy of a turn, usage from the most complete and then the latest.
        var turns = new Dictionary<string, (Turn Turn, bool Native, bool DeepSeek, bool Requested)>(StringComparer.Ordinal);
        foreach (var read in reads)
            foreach (var turn in read.Turns)
            {
                if (turn.Provider != "claudeAgent") continue;
                var native = turn.ObservedModels.Any(static model => !string.IsNullOrWhiteSpace(model));
                // With a blank model the requested one counts, but was not read.
                if (!native && turn.ObservedModels.Count > 0 && !read.IncludesRequestedModels) return null;
                var deepSeek = turn.ObservedModels.Any(DeepSeekUsage.IsModel);
                var requested = DeepSeekUsage.Channel(turn.InstanceId) != "unknown" && turn.RequestedModels.Any(DeepSeekUsage.IsModel);
                turns[turn.Identity] = turns.TryGetValue(turn.Identity, out var prior)
                    ? (Rank(turn) > Rank(prior.Turn) || Rank(turn) == Rank(prior.Turn) && Nullable.Compare(turn.At, prior.Turn.At) > 0
                        ? turn : prior.Turn, prior.Native || native, prior.DeepSeek || deepSeek, prior.Requested || requested)
                    : (turn, native, deepSeek, requested);
            }
        var result = turns.Values.Where(static turn => !(turn.Native ? turn.DeepSeek : turn.Requested))
            .Select(static turn => new ClaudeT3TurnRef(turn.Turn.NativeSessionId, turn.Turn.NativeTurnId, turn.Turn.At,
                T3ClaudeTurnReader.Total(turn.Turn.Usage.Input, turn.Turn.Usage.Output))
            {
                UsageIsPartial = turn.Turn.Usage.Status == "partial"
            }).ToArray();
        Volatile.Write(ref _claudeTurns, new([.. reads], result));
        return result;

        static int Rank(Turn turn) => turn.Usage.Status switch { "complete" => 2, "partial" => 1, _ => 0 };
    }

    private async Task<T3CodeOverview> WithClaudeOverlapAsync(
        T3CodeOverview overview, Turn[] projectionTurns, bool sourcesComplete, CancellationToken cancellationToken)
    {
        // Use the already deduplicated projection, before any native usage
        // recovery, so tokens taken from the native ledger cannot be T3-only.
        // Retain turns before the window: they bound the first matched span.
        var turns = sourcesComplete
            ? projectionTurns.Where(turn => SupplierOf(turn) == "anthropic")
                .Select(static turn => new ClaudeT3TurnRef(
                    turn.NativeSessionId, turn.NativeTurnId, turn.At,
                    T3ClaudeTurnReader.Total(turn.Usage.Input, turn.Usage.Output))
                {
                    // A partial main-agent total is not proof of a complete
                    // Claude message span, even when both counters are present.
                    UsageIsPartial = turn.Usage.Status != "complete"
                })
                .ToArray()
            : null;
        var status = _claudeStatus?.Invoke();
        var tokens = status?.TranscriptScanPending == true ? ClaudeT3Overlap.ReplayPending
            : await ClaudeT3Overlap.ReadAsync(
                _claudeLedger, turns, overview.StartsAt, overview.EndsAt, cancellationToken);
        var overlap = overview.Overlap ?? new T3CodeOverlap(
            overview.StartsAt, overview.EndsAt, overview.TimeZone, overview.UsageScope,
            overview.Supplier == "anthropic"
                ? new T3CodeUnavailable("not_applicable", "当前为 Anthropic 来源。")
                : new T3CodeUnavailable("observations_missing", "未接入 Codex 逐响应主账。"));

        var coverage = overview.Coverage;
        if (status is not null)
        {
            var claude = ClaudeCodeAnalyticsService.Coverage(status);
            coverage = coverage with
            {
                UnreadFiles = (coverage.UnreadFiles ?? new SourceCoverageUnreadFiles(null, null)) with
                {
                    ClaudeRootsMissing = claude.UnreadFiles.ClaudeRootsMissing
                },
                Sources = (coverage.Sources ?? []).Concat(claude.Sources.Select(
                    static source => new SourceCoverageEntry(source.Source, source.Status, source.Detail))).ToArray()
            };
        }
        return overview with
        {
            Coverage = coverage,
            Overlap = overlap with { TimeZone = overview.TimeZone, ClaudeTokens = tokens }
        };
    }
}
