using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed partial class TelemetryRepository
{
    public const int MaximumQuotaHistoryDays = 366;
    public const int MaximumQuotaHistoryPointsPerWindow = 1_500;
    private static readonly TimeSpan MaximumHistoryInterval = TimeSpan.FromMinutes(60);
    private const double MaximumStableOfficialDifference = 2;
    private const double MaximumTransientSameCycleDip = 3;
    private const double MinimumConflictingCycleDrop = 20;
    private static readonly TimeSpan MaximumOfficialBridge =
        TimeSpan.FromMinutes(60);
    private static readonly TimeSpan MaximumTransientDipDuration =
        TimeSpan.FromMinutes(60);
    private static readonly TimeSpan ResetTargetTolerance =
        TimeSpan.FromMinutes(5);

    public Task<QuotaHistorySnapshot> GetQuotaHistoryAsync(
        int days = 90,
        CancellationToken cancellationToken = default) =>
        GetQuotaHistoryAsync(days, DateTimeOffset.UtcNow, cancellationToken);

    public Task<QuotaHistorySnapshot> GetQuotaHistoryWithAccountsAsync(int days, CancellationToken token) =>
        GetQuotaHistoryWithAccountsAsync(days, DateTimeOffset.UtcNow, token);

    internal Task<QuotaHistorySnapshot> GetQuotaHistoryWithAccountsAsync(int days, DateTimeOffset windowEnd,
        CancellationToken token) =>
        ReadQuotaHistoryAsync(days, windowEnd, includeAccounts: true, token);

    internal Task<QuotaHistorySnapshot> GetQuotaHistoryAsync(int days, DateTimeOffset windowEnd,
        CancellationToken cancellationToken) =>
        ReadQuotaHistoryAsync(days, windowEnd, includeAccounts: false, cancellationToken);

    private async Task<QuotaHistorySnapshot> ReadQuotaHistoryAsync(int days, DateTimeOffset windowEnd,
        bool includeAccounts, CancellationToken cancellationToken)
    {
        days = Math.Clamp(days, 1, MaximumQuotaHistoryDays);
        var windowStart = windowEnd.AddDays(-days);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var owners = includeAccounts ? new QuotaHistoryOwners() : null;
        var assembly = new QuotaHistoryAssembly(owners);
        if (days <= MaximumFollowedQuotaDays
            && await ReadQuotaBookAsync(connection, transaction, days, windowEnd, cancellationToken) is { } book)
            AddQuotaBook(assembly, book, windowStart, windowEnd);
        else
            await ReadQuotaHistoryRowsAsync(connection, transaction, assembly, windowStart, windowEnd, cancellationToken);
        var (raw, localBoundaries) = assembly.Complete();
        if (owners is not null) await owners.ResolveAsync(connection, transaction, windowStart, windowEnd, cancellationToken);

        var curated = SuppressTransientLocalQuotaDrops(raw);
        curated = SuppressTransientConflictingQuotaCycleIslands(curated, owners);
        curated = SuppressTransientSameCycleQuotaDips(curated, owners);
        var resets = new List<QuotaResetEvent>();
        var points = curated
            .GroupBy(static point => point, QuotaHistorySegments.Instance)
            .SelectMany(window => DownsampleQuotaHistoryWindow(window, resets, owners))
            .OrderBy(static point => point.ObservedAt)
            .ThenBy(static point => point.WindowName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new QuotaHistorySnapshot(
            windowEnd,
            windowStart,
            windowEnd,
            points,
            resets.OrderBy(static reset => reset.ObservedAt).ToArray())
        {
            LocalBoundaries = localBoundaries.OrderBy(static b => b.ObservedAt).ToArray(),
            AccountRuns = owners?.VisibleRuns(points)
        };
    }

    // One row per admitted reading. The kept blocks also need the exact sort key and the minute it was ranked in.
    // A kept block can be used by either caller. Only the immutable poll check belongs in it.
    private static string QuotaHistoryRowsSql(bool keyed, bool checkPolls) =>
        $"""
        WITH ranked_minutes AS (
            SELECT
                observed_at,
                window_name,
                used_percent,
                resets_at,
                source,
                provenance,
                series_key,
                break_before,
                window_minutes,
                plan_type,
                account_scope_hash,
                event_key,
                {(checkPolls ? """
                source = 'codex_app_server_v2' AND session_id IS NULL
                    AND COALESCE(fetched_at, observed_at) = observed_at AS poll,
                CASE WHEN event_key GLOB 'quota-v12:*' THEN material_fingerprint END AS fingerprint,
                """ : "")}
                ROW_NUMBER() OVER (
                    PARTITION BY
                        COALESCE(series_key, 'legacy_pre_v12'),
                        LOWER(window_name),
                        strftime('%Y-%m-%dT%H:%M', observed_at)
                    ORDER BY
                        CASE LOWER(TRIM(source))
                            WHEN 'codex_app_server_v2' THEN 0
                            ELSE 1
                        END,
                        COALESCE(fetched_at, observed_at) DESC,
                        observed_at DESC,
                        event_key DESC
                ) AS minute_rank
            FROM ({BuildQuotaSeriesRowsSql()})
            WHERE provider = 'codex'
              AND quality_epoch = $quality_epoch
              AND observed_at >= $window_start
              AND observed_at < $window_end
              AND used_percent >= 0
              AND used_percent <= 100
        )
        SELECT
            observed_at,
            window_name,
            used_percent,
            resets_at,
            source,
            provenance,
            series_key,
            break_before,
            window_minutes,
            plan_type,
            account_scope_hash,
            minute_rank{(keyed ? ", LOWER(window_name), strftime('%Y-%m-%dT%H:%M', observed_at)" : "")}
            {(checkPolls ? ", CASE WHEN poll THEN event_key END, fingerprint" : "")}
        FROM ranked_minutes
        ORDER BY
            LOWER(window_name),
            observed_at,
            source, minute_rank, event_key;
        """;

    private static async Task ReadQuotaHistoryRowsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QuotaHistoryAssembly assembly,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = QuotaHistoryRowsSql(keyed: false, checkPolls: assembly.CheckPolls);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$window_start", windowStart.UtcDateTime.ToString("O"));
        AddParameter(command, "$window_end", windowEnd.UtcDateTime.ToString("O"));
        var kinds = new QuotaHistoryKinds();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var at = Time(0);
            DateTimeOffset? reset = reader.IsDBNull(3) ? null : Time(3);
            var kind = kinds.Read(reader, at, reset, assembly.CheckPolls ? 12 : null);
            assembly.Add(new(at, reader.GetDouble(2), reset, kind, null), display: reader.GetInt32(11) == 1);
        }

        DateTimeOffset Time(int column) =>
            SqliteReadText.TryUtc(reader, column, out var at) ? at : DateTimeOffset.Parse(reader.GetString(column));
    }

    // What readings of one kind have in common: a history of tens of thousands has a handful of them.
    private sealed record QuotaHistoryKind(string WindowName, string? RecordedSource, string? RecordedProvenance,
        string? SeriesKey, bool BreakBefore, int? Minutes, string? RecordedPlan, string? Scope, bool IsPoll)
    {
        public string Source { get; } = RecordedSource ?? QuotaSources.CodexLocalJsonl;
        public ProvenanceGrade Provenance { get; } =
            Enum.TryParse<ProvenanceGrade>(RecordedProvenance, out var provenance) ? provenance : ProvenanceGrade.StaleOrUnknown;
        public string? Plan { get; } = string.IsNullOrWhiteSpace(RecordedPlan) ? null : RecordedPlan.Trim();
    }

    private sealed class QuotaHistoryKinds
    {
        private readonly Dictionary<QuotaHistoryKind, QuotaHistoryKind> _kinds = [];
        public SqliteReadText Text { get; } = new();

        public QuotaHistoryKind Read(SqliteDataReader reader, DateTimeOffset at, DateTimeOffset? reset, int? pollColumn)
        {
            string? Value(int column) => reader.IsDBNull(column) ? null : Text.Read(reader, column);
            var window = Text.Read(reader, 1);
            var isPoll = pollColumn is int key && !reader.IsDBNull(key) && reset.HasValue
                && window is "primary" or "secondary" && MatchesQuotaPoll(window, reset, at, reader.GetString(key),
                    reader.IsDBNull(key + 1) ? null : reader.GetString(key + 1));
            var kind = new QuotaHistoryKind(window, Value(4), Value(5), Value(6), reader.GetInt32(7) != 0,
                reader.IsDBNull(8) ? null : reader.GetInt32(8), Value(9), Value(10), isPoll);
            if (_kinds.TryGetValue(kind, out var known)) return known;
            _kinds.Add(kind, kind);
            return kind;
        }
    }

    private readonly record struct QuotaHistoryRow(DateTimeOffset ObservedAt, double UsedPercent,
        DateTimeOffset? ResetsAt, QuotaHistoryKind Kind, QuotaHistoryPoint? Shown)
    {
        public QuotaHistoryPoint ToPoint() => Shown ?? new(ObservedAt, Kind.WindowName, UsedPercent,
            Math.Clamp(100d - UsedPercent, 0, 100), ResetsAt, Kind.Source, Kind.Provenance)
        {
            SeriesKey = Kind.SeriesKey, BreakBefore = Kind.BreakBefore, WindowMinutes = Kind.Minutes
        };
    }

    // Takes the rows in query order. Shared by a full read and the kept blocks, so both show the same history.
    private sealed class QuotaHistoryAssembly(QuotaHistoryOwners? owners)
    {
        public bool CheckPolls => owners is not null;
        private readonly List<QuotaHistoryPoint> _raw = [];
        private readonly List<QuotaLocalBoundary> _boundaries = [];
        private HistoryInstant? _previous, _pending, _instant;

        public void Add(in QuotaHistoryRow row, bool display)
        {
            owners?.Observe(row);
            if (_instant is null || !_instant.Includes(row))
            {
                // Finish the next instant before testing a reversal. Row
                // order within an instant cannot establish a transition.
                if (_pending is not null)
                    AppendLocalBoundary(_previous, _pending, _instant, _raw, _boundaries);
                var free = _previous;
                _previous = _pending;
                _pending = _instant;
                (_instant = free ?? new HistoryInstant()).Begin(row);
            }
            var point = display ? row.ToPoint() : null;
            _instant.Observe(row, point is null ? null : _raw.Count);
            if (point is not null) _raw.Add(point);
        }

        public (List<QuotaHistoryPoint> Points, List<QuotaLocalBoundary> Boundaries) Complete()
        {
            if (_pending is not null)
                AppendLocalBoundary(_previous, _pending, _instant, _raw, _boundaries);
            if (_instant is not null)
                AppendLocalBoundary(_pending, _instant, null, _raw, _boundaries);
            return (_raw, _boundaries);
        }
    }

    // All admitted Codex observations at one time and window, before
    // per-series minute selection. Only a real JSONL reading can anchor a
    // local boundary; a simultaneous poll can contradict it, never supply it.
    private sealed class HistoryInstant
    {
        private QuotaHistoryRow _first;
        private string? _plan;
        private string? _scope;
        private bool _conflict;
        private int? _localIndex;
        private QuotaHistoryRow? _local;
        public int? Minutes { get; private set; }
        public QuotaHistoryRow? Local => _conflict ? null : _local;

        public void Begin(in QuotaHistoryRow first)
        {
            _first = first;
            _plan = _scope = null;
            _conflict = false;
            _localIndex = Minutes = null;
            _local = null;
        }

        public bool Includes(in QuotaHistoryRow row) =>
            _first.ObservedAt == row.ObservedAt
            && string.Equals(_first.Kind.WindowName, row.Kind.WindowName, StringComparison.OrdinalIgnoreCase);

        private static bool Disagree(string? a, string? b) =>
            a is not null && b is not null && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        public void Observe(in QuotaHistoryRow row, int? displayIndex)
        {
            var kind = row.Kind;
            _conflict |= _first.ResetsAt != row.ResetsAt || _first.UsedPercent != row.UsedPercent
                || Minutes.HasValue && kind.Minutes.HasValue && Minutes != kind.Minutes
                || Disagree(_plan, kind.Plan) || Disagree(_scope, kind.Scope);
            Minutes ??= kind.Minutes;
            _plan ??= kind.Plan;
            _scope ??= kind.Scope;
            if (kind.RecordedSource == QuotaSources.CodexLocalJsonl && kind.SeriesKey is null
                && kind.Scope is null && kind.Minutes > 0 && kind.Provenance == ProvenanceGrade.OfficialLive
                && (_local is null || displayIndex.HasValue))
            {
                _local = row;
                _localIndex = displayIndex;
            }
        }

        // Known scopes are vetoes only: never label an unscoped observation
        // with the identity, series, or break flag of another source.
        public bool CompatibleWith(HistoryInstant other) =>
            Minutes == other.Minutes && !Disagree(_plan, other._plan) && !Disagree(_scope, other._scope);

        public void PinLocal(List<QuotaHistoryPoint> points, bool breakBefore)
        {
            if (_localIndex is null)
            {
                _localIndex = points.Count;
                points.Add(_local!.Value.ToPoint());
            }
            if (breakBefore) points[_localIndex.Value] = _local!.Value.ToPoint() with { BreakBefore = true };
        }
    }

    // Inspect consecutive accepted observations before minute selection. A
    // boundary can fall inside a single minute; keep both actual endpoints.
    // Never infer an account, a reading at the scheduled time, or missing cycles.
    private static void AppendLocalBoundary(HistoryInstant? before, HistoryInstant current,
        HistoryInstant? next, List<QuotaHistoryPoint> points, List<QuotaLocalBoundary> boundaries)
    {
        if (before?.Local is { } prior && current.Local is { Kind.BreakBefore: false } point
            && prior.Kind.WindowName == point.Kind.WindowName && before.CompatibleWith(current)
            && before.Minutes is int minutes && prior.ResetsAt is { } oldTarget && point.ResetsAt is { } newTarget
            && prior.ObservedAt < oldTarget && oldTarget <= point.ObservedAt
            && point.ObservedAt < newTarget && point.UsedPercent < prior.UsedPercent
            && newTarget - oldTarget > ResetTargetTolerance
            && Math.Abs((newTarget - oldTarget).TotalMinutes - minutes)
                <= ResetTargetTolerance.TotalMinutes
            && (point.ObservedAt - prior.ObservedAt).TotalMinutes < minutes
            && !(next?.Local is { } following && following.Kind.WindowName == point.Kind.WindowName
                 && newTarget - following.ResetsAt > ResetTargetTolerance))
        {
            before.PinLocal(points, breakBefore: false);
            current.PinLocal(points, breakBefore: true);
            boundaries.Add(new(point.ObservedAt, prior.ObservedAt, point.Kind.WindowName,
                prior.UsedPercent, point.UsedPercent, oldTarget, newTarget));
        }
    }

    private static IReadOnlyList<QuotaHistoryPoint> SuppressTransientLocalQuotaDrops(
        IReadOnlyList<QuotaHistoryPoint> points)
    {
        var result = new List<QuotaHistoryPoint>(points.Count);

        foreach (var window in points
            .GroupBy(static point => point, QuotaHistorySegments.Instance))
        {
            var ordered = window.OrderBy(static point => point.ObservedAt).ToArray();
            var previousOfficial = new QuotaHistoryPoint?[ordered.Length];
            QuotaHistoryPoint? nearestOfficial = null;
            for (var index = 0; index < ordered.Length; index++)
            {
                previousOfficial[index] = nearestOfficial;
                if (IsAppServerQuotaPoint(ordered[index]))
                {
                    nearestOfficial = ordered[index];
                }
            }

            var nextOfficial = new QuotaHistoryPoint?[ordered.Length];
            nearestOfficial = null;
            for (var index = ordered.Length - 1; index >= 0; index--)
            {
                nextOfficial[index] = nearestOfficial;
                if (IsAppServerQuotaPoint(ordered[index]))
                {
                    nearestOfficial = ordered[index];
                }
            }

            for (var index = 0; index < ordered.Length; index++)
            {
                var current = ordered[index];
                if (string.Equals(
                        current.Source,
                        QuotaSources.CodexLocalJsonl,
                        StringComparison.OrdinalIgnoreCase))
                {
                    var previous = previousOfficial[index];
                    var next = nextOfficial[index];
                    if (IsPrematureConflictingLocalCycle(previous, current)
                        || (previous is not null
                        && next is not null
                        && next.ObservedAt - previous.ObservedAt
                            <= MaximumOfficialBridge
                        && previous.UsedPercent > 0
                        && next.UsedPercent > 0
                        && Math.Abs(previous.UsedPercent - next.UsedPercent)
                            <= MaximumStableOfficialDifference
                        && current.UsedPercent
                            < Math.Min(
                                previous.UsedPercent,
                                next.UsedPercent)
                                - MaximumStableOfficialDifference))
                    {
                        continue;
                    }
                }

                result.Add(current);
            }
        }

        return result;
    }

    private static bool IsPrematureConflictingLocalCycle(
        QuotaHistoryPoint? previousOfficial,
        QuotaHistoryPoint current)
    {
        if (previousOfficial is null
            || previousOfficial.ResetsAt is null
            || current.ResetsAt is null
            || previousOfficial.UsedPercent <= 0
            || current.UsedPercent
                >= previousOfficial.UsedPercent - MaximumStableOfficialDifference)
        {
            return false;
        }

        var officialAge = current.ObservedAt - previousOfficial.ObservedAt;
        if (officialAge < TimeSpan.Zero || officialAge > MaximumOfficialBridge)
        {
            return false;
        }

        // Until the reset time announced by the authoritative App Server has
        // actually arrived, a local event that suddenly claims another cycle
        // cannot be the same account window. This is causal: it prevents a
        // false live spike without waiting for a future official sample, while
        // still allowing a real reset at its announced time.
        return previousOfficial.ResetsAt.Value - current.ObservedAt
                   > ResetTargetTolerance
               && (previousOfficial.ResetsAt.Value - current.ResetsAt.Value)
                   .Duration() > ResetTargetTolerance;
    }

    private static IReadOnlyList<QuotaHistoryPoint> SuppressTransientSameCycleQuotaDips(
        IReadOnlyList<QuotaHistoryPoint> points, QuotaHistoryOwners? owners)
    {
        var result = new List<QuotaHistoryPoint>(points.Count);
        foreach (var window in points
            .GroupBy(static point => point, QuotaHistorySegments.Instance))
        {
            var ordered = window.OrderBy(static point => point.ObservedAt).ToArray();
            if (ordered.Length == 0)
            {
                continue;
            }

            var curatedWindow = new List<QuotaHistoryPoint>(ordered.Length)
            {
                ordered[0]
            };
            for (var index = 1; index < ordered.Length;)
            {
                var anchor = curatedWindow[^1];
                var current = ordered[index];
                var dip = anchor.UsedPercent - current.UsedPercent;
                if (dip is > 0 and <= MaximumTransientSameCycleDip
                    && IsSameQuotaCycle(anchor, current))
                {
                    var recoveryIndex = FindSameCycleQuotaRecovery(
                        ordered,
                        index,
                        anchor);
                    if (recoveryIndex is not null && owners?.CrossesLogin(anchor, ordered, index, recoveryIndex.Value) != true)
                    {
                        index = recoveryIndex.Value;
                        continue;
                    }
                }

                curatedWindow.Add(current);
                index++;
            }

            result.AddRange(curatedWindow);
        }

        return result;
    }

    private static IReadOnlyList<QuotaHistoryPoint>
        SuppressTransientConflictingQuotaCycleIslands(
            IReadOnlyList<QuotaHistoryPoint> points, QuotaHistoryOwners? owners)
    {
        var result = new List<QuotaHistoryPoint>(points.Count);
        foreach (var window in points
            .GroupBy(static point => point, QuotaHistorySegments.Instance))
        {
            var ordered = window.OrderBy(static point => point.ObservedAt).ToArray();
            var curatedWindow = new List<QuotaHistoryPoint>(ordered.Length);
            for (var index = 0; index < ordered.Length; index++)
            {
                var current = ordered[index];
                if (curatedWindow.Count == 0)
                {
                    curatedWindow.Add(current);
                    continue;
                }

                var anchor = curatedWindow[^1];
                var recoveryIndex = FindConflictingCycleRecovery(
                    ordered,
                    index,
                    anchor);
                if (recoveryIndex is not null && owners?.CrossesLogin(anchor, ordered, index, recoveryIndex.Value) != true)
                {
                    index = recoveryIndex.Value - 1;
                    continue;
                }

                curatedWindow.Add(current);
            }

            result.AddRange(curatedWindow);
        }

        return result;
    }

    private static int? FindConflictingCycleRecovery(
        IReadOnlyList<QuotaHistoryPoint> ordered,
        int startIndex,
        QuotaHistoryPoint anchor)
    {
        var first = ordered[startIndex];
        if (anchor.ResetsAt is null
            || first.ResetsAt is null
            || anchor.ResetsAt.Value - first.ObservedAt <= ResetTargetTolerance
            || IsSameQuotaCycle(anchor, first)
            || anchor.UsedPercent - first.UsedPercent
                < MinimumConflictingCycleDrop)
        {
            return null;
        }

        for (var index = startIndex + 1; index < ordered.Count; index++)
        {
            var candidate = ordered[index];
            if (candidate.ObservedAt - anchor.ObservedAt > MaximumOfficialBridge)
            {
                return null;
            }

            if (IsSameQuotaCycle(anchor, candidate))
            {
                return candidate.UsedPercent
                           >= anchor.UsedPercent - MaximumStableOfficialDifference
                    ? index
                    : null;
            }

            if (candidate.ResetsAt is null
                || anchor.UsedPercent - candidate.UsedPercent
                    < MinimumConflictingCycleDrop)
            {
                return null;
            }
        }

        return null;
    }

    private static int? FindSameCycleQuotaRecovery(
        IReadOnlyList<QuotaHistoryPoint> ordered,
        int startIndex,
        QuotaHistoryPoint anchor)
    {
        for (var index = startIndex; index < ordered.Count; index++)
        {
            var candidate = ordered[index];
            if (candidate.ObservedAt - anchor.ObservedAt
                    > MaximumTransientDipDuration
                || !IsSameQuotaCycle(anchor, candidate)
                || anchor.UsedPercent - candidate.UsedPercent
                    > MaximumTransientSameCycleDip)
            {
                return null;
            }

            if (candidate.UsedPercent >= anchor.UsedPercent)
            {
                return index;
            }
        }

        return null;
    }

    private static bool IsSameQuotaCycle(
        QuotaHistoryPoint left,
        QuotaHistoryPoint right) =>
        left.ResetsAt is not null
        && right.ResetsAt is not null
        && (left.ResetsAt.Value - right.ResetsAt.Value).Duration()
            <= ResetTargetTolerance;

    private static bool IsAppServerQuotaPoint(QuotaHistoryPoint point) =>
        string.Equals(
            point.Source,
            QuotaSources.CodexAppServerV2,
            StringComparison.OrdinalIgnoreCase);

    private static QuotaResetEvent CreateQuotaResetEvent(QuotaHistoryPoint before, QuotaHistoryPoint after, bool includeAccounts) =>
        new(after.ObservedAt, after.WindowName, before.UsedPercent, after.UsedPercent)
        {
            SeriesKey = after.SeriesKey,
            BeforeObservedAt = includeAccounts ? before.ObservedAt.ToUniversalTime() : null
        };

    private static IEnumerable<QuotaHistoryPoint> DownsampleQuotaHistoryWindow(
        IGrouping<QuotaHistoryPoint, QuotaHistoryPoint> window, List<QuotaResetEvent> resets, QuotaHistoryOwners? owners)
    {
        var ordered = window.OrderBy(static point => point.ObservedAt).ToArray();
        // Counted before readings are left out, and only for a verified account: what was recorded without one has
        // its own local boundaries.
        var marks = QuotaResets.Mark([.. ordered.Select(static p => (p.ObservedAt, (double?)p.UsedPercent, p.ResetsAt))]);
        owners?.AttributeResets(ordered, marks);
        for (var i = 1; i < ordered.Length; i++)
            if (marks[i] && ordered[i].SeriesKey is not null)
                resets.Add(CreateQuotaResetEvent(ordered[i - 1], ordered[i], owners is not null));
        if (ordered.Length <= MaximumQuotaHistoryPointsPerWindow)
        {
            return ordered;
        }

        // Measure continuity on consecutive readings. A display stride can skip an entire hour.
        var runStart = new int[ordered.Length];
        var anchors = new HashSet<int> { 0, ordered.Length - 1 };
        for (var i = 1; i < ordered.Length; i++)
        {
            runStart[i] = ordered[i].BreakBefore || ordered[i].ObservedAt - ordered[i - 1].ObservedAt > MaximumHistoryInterval
                ? i : runStart[i - 1];
            if (!ordered[i].BreakBefore && !marks[i]) continue;
            anchors.Add(i - 1);
            anchors.Add(i);
        }

        // Only the next retained index tells us whether this is the last visible point in its run.
        IEnumerable<QuotaHistoryPoint> Sample(int[] kept) => kept.Select((i, k) => ordered[i] with
        {
            SampledSince = ordered[runStart[i]].ObservedAt,
            HasLaterInRun = k + 1 < kept.Length && runStart[kept[k + 1]] == runStart[i],
            LocalReset = ordered[i].SeriesKey is null && marks[i]
        });

        if (anchors.Count > MaximumQuotaHistoryPointsPerWindow || (anchors.Count == 2 && runStart[^1] == 0))
        {
            // Retain the established stride for ordinary series. Even if
            // anchors alone exceed the cap, the separate event list is complete.
            var dense = anchors.Count > MaximumQuotaHistoryPointsPerWindow ? anchors.Order().ToArray() : null;
            var stride = (double)((dense?.Length ?? ordered.Length) - 1) / (MaximumQuotaHistoryPointsPerWindow - 1);
            return Sample(Enumerable.Range(0, MaximumQuotaHistoryPointsPerWindow)
                .Select(i => (int)Math.Round(i * stride)).Select(i => dense?[i] ?? i)
                .DistinctBy(i => ordered[i].ObservedAt).ToArray());
        }

        // Keep both sides of gaps after reserving resets and explicit breaks, before ordinary readings.
        var interior = Enumerable.Range(1, ordered.Length - 2);
        if (runStart[^1] != 0)
            Fill(interior.Where(i => runStart[i] == i || runStart[i + 1] == i + 1));
        Fill(interior);
        return Sample(anchors.Order().ToArray());

        void Fill(IEnumerable<int> candidates)
        {
            var slots = MaximumQuotaHistoryPointsPerWindow - anchors.Count;
            if (slots == 0) return;
            var available = candidates.Where(i => !anchors.Contains(i)).ToArray();
            var count = Math.Min(available.Length, slots);
            for (var i = 0; i < count; i++)
                anchors.Add(available[(int)((i + .5) * available.Length / count)]);
        }
    }

    // Readings of one window and one series.
    private sealed class QuotaHistorySegments : IEqualityComparer<QuotaHistoryPoint>
    {
        public static readonly QuotaHistorySegments Instance = new();

        private static string Series(QuotaHistoryPoint point) => point.SeriesKey ?? "legacy_pre_v12";

        public bool Equals(QuotaHistoryPoint? a, QuotaHistoryPoint? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null
            && string.Equals(a.WindowName, b.WindowName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Series(a), Series(b), StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(QuotaHistoryPoint point) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(point.WindowName),
            StringComparer.OrdinalIgnoreCase.GetHashCode(Series(point)));
    }
}
