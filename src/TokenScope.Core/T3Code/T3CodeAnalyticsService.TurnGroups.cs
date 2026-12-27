using TokenScope.Core.Analytics;

namespace TokenScope.Core.T3Code;

public sealed partial class T3CodeAnalyticsService
{
    /// <summary>
    /// The overview's turns. T3 may have recorded one native turn under several of its own, and those are
    /// shown as one. Only groups that lost or gained a turn are put together again; every other turn keeps
    /// its object and its place, so whoever reads the result can tell what changed by comparing references.
    /// </summary>
    private sealed class TurnGroups
    {
        private sealed class Group
        {
            // In the order they were read.
            public readonly List<Turn> Turns = [];
            public OverviewTurn[] Shown = [];
        }

        private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
        private Turn[] _turns = [];

        /// <summary>By identity and time. Another array only when a turn in it changed.</summary>
        public OverviewTurn[] Shown { get; private set; } = [];

        public void Update(IEnumerable<Turn> read)
        {
            var turns = read.Where(turn => turn.Provider == "opencode" || SupplierOf(turn.Provider) != "other").ToArray();
            var touched = new HashSet<string>(StringComparer.Ordinal);
            if (OverviewChange.Between(_turns, turns) is var (gone, come))
            {
                foreach (var turn in gone)
                {
                    var identity = OverviewIdentity(turn);
                    var of = _groups[identity].Turns;
                    of.RemoveAt(of.FindIndex(held => ReferenceEquals(held, turn)));
                    touched.Add(identity);
                }
                foreach (var turn in come) Add(turn);
                foreach (var identity in touched)
                    if (_groups[identity].Turns is { Count: > 1 } of)
                    {
                        var ordered = of.OrderBy(held => Array.FindIndex(turns, turn => ReferenceEquals(turn, held))).ToArray();
                        of.Clear();
                        of.AddRange(ordered);
                    }
            }
            else
            {
                foreach (var (identity, group) in _groups)
                {
                    group.Turns.Clear();
                    touched.Add(identity);
                }
                foreach (var turn in turns) Add(turn);
            }
            _turns = turns;

            var removed = new HashSet<OverviewTurn>(ReferenceEqualityComparer.Instance);
            var added = new List<OverviewTurn>();
            foreach (var identity in touched)
            {
                var group = _groups[identity];
                var shown = Show(identity, group.Turns);
                if (!shown.SequenceEqual(group.Shown))
                {
                    removed.UnionWith(group.Shown);
                    added.AddRange(shown);
                    group.Shown = shown;
                }
                if (group.Turns.Count == 0) _groups.Remove(identity);
            }
            if (removed.Count + added.Count == 0) return;
            // Groups never share a place: all turns of an identity were taken out together.
            var next = new List<OverviewTurn>(Shown.Length + added.Count);
            var kept = 0;
            foreach (var turn in added.OrderBy(turn => turn, ByPlace))
            {
                while (kept < Shown.Length && (removed.Contains(Shown[kept]) || ByPlace.Compare(Shown[kept], turn) < 0)) Keep();
                next.Add(turn);
            }
            while (kept < Shown.Length) Keep();
            Shown = [.. next];

            void Keep()
            {
                if (!removed.Contains(Shown[kept])) next.Add(Shown[kept]);
                kept++;
            }

            void Add(Turn turn)
            {
                var identity = OverviewIdentity(turn);
                if (!_groups.TryGetValue(identity, out var group)) _groups.Add(identity, group = new());
                group.Turns.Add(turn);
                touched.Add(identity);
            }
        }

        private static readonly IComparer<OverviewTurn> ByPlace = Comparer<OverviewTurn>.Create((a, b) =>
            string.CompareOrdinal(a.Identity, b.Identity) is not 0 and var identity ? identity : Nullable.Compare(a.At, b.At));

        // A missing projection key cannot collapse distinct rows. Native keys
        // are normalized exactly as in the positive Codex ledger lookup.
        private static OverviewTurn[] Show(string identity, List<Turn> group)
        {
            if (group.Count == 0) return [];
            IEnumerable<OverviewTurn> shown;
            if (identity.Length == 0) shown = group.Select(turn => Project(turn, "", false)).OrderBy(turn => turn.At);
            else
            {
                var conflict = group.Select(turn => turn.InstanceId).Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal).Skip(1).Any()
                    || group.Where(turn => turn.Usage.Status == "complete").Select(turn => (turn.Usage.Input, turn.Usage.Output))
                        .Distinct().Skip(1).Any();
                shown = [Project(MergeNativeTurn(group), identity, conflict)];
            }
            return shown.Where(turn => turn.Provider != "other" || DeepSeekUsage.Channel(turn.Instance) != "unknown").ToArray();
        }
    }
}
