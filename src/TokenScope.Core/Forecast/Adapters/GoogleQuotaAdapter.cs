using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

namespace TokenScope.Core.Forecast.Adapters;

/// <summary>
/// Stable physical home directory identity for one Antigravity provider instance under a T3 root:
/// <c>Slot</c> is <see cref="AntigravityObservationStore.SourceSlot"/> of the T3 home directory, and
/// <c>Folder</c> is the lowercase hex SHA-256 of the Antigravity instance ID (matching T3's
/// <c>userdata/providers/antigravity/&lt;sha256(instanceId)&gt;/antigravity-acp/brain</c> layout).
/// </summary>
internal readonly record struct AgInstanceHome(string Slot, string Folder)
{
    internal AgInstanceHome Normalize() =>
        new((Slot ?? string.Empty).Trim().ToLowerInvariant(),
            (Folder ?? string.Empty).Trim().ToLowerInvariant());

    internal bool IsValid =>
        !string.IsNullOrWhiteSpace(Slot) && !string.IsNullOrWhiteSpace(Folder);
}

internal sealed record GoogleQuotaReadResult(
    AgView View,
    DateTimeOffset? CallsThrough,
    IReadOnlyList<UnifiedPoolInput> Pools,
    IReadOnlyList<string> InstanceGroupAccounts);

/// <summary>
/// PR-2 Google / Antigravity quota provider adapter.
/// Translates Antigravity quota observations, native transcript steps, and fallback T3 overview turns
/// into causal, per-account <see cref="UnifiedPoolInput"/> streams for <see cref="UnifiedForecastEngine"/>:
/// <list type="bullet">
///   <item>Resolves multi-instance call attribution via SHA-256 directory homes (never plaintext instance IDs),
///   eliminating multi-instance blanking while keeping distinct or unconfirmed accounts strictly isolated.</item>
///   <item>Merges two instances into a shared account pool only when confirmed on the same account
///   (7-day reset timestamps within 120s AND last 3 adjacent readings within 1 quantization step).</item>
///   <item>Never marks polling gaps (<c>AgEdge.Kind == "gap"</c>) as <c>IsGapBefore</c> because transcripts
///   independently record calls across polling outages.</item>
///   <item>Excludes non-Gemini third-party models (e.g. Claude or GPT routed through Antigravity),
///   preserves raw readings for <see cref="CycleNormalizer"/> de-spiking/rollback handling, and sets
///   causal <c>AvailableAt</c> on every reading and call.</item>
/// </list>
/// </summary>
internal sealed class GoogleQuotaAdapter(
    AntigravityObservationStore store,
    ISnapshotRevisionTracker revisions,
    T3CodeAnalyticsService t3,
    IReadOnlyList<string>? t3Roots = null) : IQuotaProviderAdapter
{
    internal const int FiveHourWindowSeconds = 18_000;
    internal const int WeeklyWindowSeconds = 604_800;
    private const string GoogleProviderId = "google";
    private const string PlanId = "antigravity";
    private const string FiveHourPoolKey = "gemini-5h";
    private const string WeeklyPoolKey = "gemini-weekly";
    private const string FiveHourPoolLabel = "Gemini Models · 5h";
    private const string WeeklyPoolLabel = "Gemini Models · 7d";
    private static readonly string[] HighlightModels = ["gemini-4-neon"];

    private static readonly TimeSpan SameAccountResetTolerance = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan SameAccountPairWindow = AntigravityObservationStore.Freshness;
    private const int SameAccountMinMatchingReadings = 3;
    private static readonly TimeSpan CycleResetTolerance = TimeSpan.FromMinutes(15);

    public string ProviderId => GoogleProviderId;

    public Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(
        DateTimeOffset asOf,
        bool live,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ReadPoolsWithMapping(asOf, live, cancellationToken).Pools);

    internal Task<GoogleQuotaReadResult> ReadPoolsWithMappingAsync(
        DateTimeOffset asOf,
        bool live,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(ReadPoolsWithMapping(asOf, live, cancellationToken));

    private GoogleQuotaReadResult ReadPoolsWithMapping(
        DateTimeOffset asOf,
        bool live,
        CancellationToken cancellationToken)
    {
        _ = live;
        cancellationToken.ThrowIfCancellationRequested();

        // Read GoogleCallsThrough BEFORE ledger/turns so any concurrent first-read completion only
        // extends call coverage further rather than letting readings run ahead of calls.
        var callsThrough = t3.GoogleCallsThrough;
        var ledger = t3.AntigravityLedger;
        var turns = t3.OverviewTurns;

        var from = asOf > DateTimeOffset.MinValue.AddDays(30) ? asOf.AddDays(-30) : DateTimeOffset.MinValue;
        var to = asOf < DateTimeOffset.MaxValue ? asOf.AddTicks(1) : asOf;
        AgView view;
        using (var snapshot = store.OpenSnapshot(revisions))
        {
            view = snapshot.Project(asOf, from, to, null, cancellationToken, out _);
        }

        if (view.Instances.Length == 0 || HasReadFailure(view))
            return new GoogleQuotaReadResult(view, callsThrough, [], []);

        var roots = ResolveT3Roots(t3Roots);
        var standaloneGeminiRoot = t3Roots is null ? ResolveStandaloneGeminiBrainRoot() : null;
        var instanceHomes = DiscoverInstanceHomes(roots, store, turns, view);
        var conversationHomes = DiscoverConversationHomes(roots, standaloneGeminiRoot);

        var (pools, instanceGroupAccounts) = FromViewWithMapping(
            view,
            ledger,
            turns,
            callsThrough,
            asOf,
            instanceHomes,
            conversationHomes);
        return new GoogleQuotaReadResult(view, callsThrough, pools, instanceGroupAccounts);
    }

    internal static bool HasReadFailure(AgView view)
    {
        if (view.Reasons.Contains("read_failed", StringComparer.Ordinal))
            return true;

        for (int i = 0; i < view.Instances.Length; i++)
        {
            var inst = view.Instances[i];
            if (inst.Reasons.Contains("read_failed", StringComparer.Ordinal))
                return true;

            for (int p = 0; p < inst.Pools.Length; p++)
            {
                if (inst.Pools[p].Reasons.Contains("read_failed", StringComparer.Ordinal))
                    return true;
            }
        }

        return false;
    }

    internal static IReadOnlyList<UnifiedPoolInput> FromView(
        AgView view,
        AntigravityLedgerSnapshot ledger,
        OverviewT3 turns,
        DateTimeOffset? callsThrough,
        DateTimeOffset asOf) =>
        FromView(view, ledger, turns, callsThrough, asOf, instanceHomes: null, conversationHomes: null);

    internal static IReadOnlyList<UnifiedPoolInput> FromView(
        AgView view,
        AntigravityLedgerSnapshot ledger,
        OverviewT3 turns,
        DateTimeOffset? callsThrough,
        DateTimeOffset asOf,
        IReadOnlyDictionary<string, AgInstanceHome>? instanceHomes,
        IReadOnlyDictionary<string, AgInstanceHome>? conversationHomes) =>
        FromViewWithMapping(view, ledger, turns, callsThrough, asOf, instanceHomes, conversationHomes).Pools;

    internal static (IReadOnlyList<UnifiedPoolInput> Pools, string[] InstanceGroupAccounts) FromViewWithMapping(
        AgView view,
        AntigravityLedgerSnapshot ledger,
        OverviewT3 turns,
        DateTimeOffset? callsThrough,
        DateTimeOffset asOf,
        IReadOnlyDictionary<string, AgInstanceHome>? instanceHomes,
        IReadOnlyDictionary<string, AgInstanceHome>? conversationHomes)
    {
        if (view is null || view.Instances.Length == 0)
            return ([], []);

        var normInstanceHomes = NormalizeHomeMap(instanceHomes);
        var normConversationHomes = NormalizeHomeMap(conversationHomes);

        // 1. Extract per-instance causal Gemini readings (strictly <= asOf and <= callsThrough).
        var states = new InstanceState[view.Instances.Length];
        for (int i = 0; i < view.Instances.Length; i++)
        {
            var inst = view.Instances[i];
            var owner = !string.IsNullOrWhiteSpace(inst.Owner) ? inst.Owner : inst.InstanceKey;
            AgInstanceHome? home = normInstanceHomes.TryGetValue(owner, out var foundHome) ? foundHome : null;
            var r5h = ExtractWindowReadings(inst, owner, FiveHourWindowSeconds, callsThrough, asOf);
            var r7d = ExtractWindowReadings(inst, owner, WeeklyWindowSeconds, callsThrough, asOf);
            states[i] = new InstanceState(owner, home, r5h, r7d);
        }

        // 2. Confirm same-account instances (7-day reset within 120s AND last 3 adjacent readings within 1 step)
        //    and merge only confirmed pairs into shared account groups; unconfirmed/distinct stay isolated.
        var (groups, instanceToGroup) = BuildAccountGroups(states);

        // 3. Build group-level attribution tables (exact (Slot, Folder) for Rule 1; Folder for Rule 2).
        var groupByExactHome = new Dictionary<AgInstanceHome, int>();
        var ambiguousExactHomes = new HashSet<AgInstanceHome>();
        var groupByFolder = new Dictionary<string, int>(StringComparer.Ordinal);
        var ambiguousFolders = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < states.Length; i++)
        {
            if (states[i].Home is not { } home) continue;
            int g = instanceToGroup[i];

            if (!ambiguousExactHomes.Contains(home))
            {
                if (groupByExactHome.TryGetValue(home, out var prevG) && prevG != g)
                {
                    groupByExactHome.Remove(home);
                    ambiguousExactHomes.Add(home);
                }
                else
                {
                    groupByExactHome[home] = g;
                }
            }

            if (!ambiguousFolders.Contains(home.Folder))
            {
                if (groupByFolder.TryGetValue(home.Folder, out var prevF) && prevF != g)
                {
                    groupByFolder.Remove(home.Folder);
                    ambiguousFolders.Add(home.Folder);
                }
                else
                {
                    groupByFolder[home.Folder] = g;
                }
            }
        }

        // 4. Build causal conversation maps strictly from records at or before asOf (zero future leakage).
        var steps = ledger?.Steps ?? [];
        var overviewTurns = turns?.Turns ?? [];

        var coveredConversations = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < steps.Length; i++)
        {
            var s = steps[i];
            if (s.At <= asOf && s.TotalTokens > 0 && !string.IsNullOrWhiteSpace(s.ConversationId))
                coveredConversations.Add(s.ConversationId);
        }

        var turnInstanceBySession = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousTurnSessions = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < overviewTurns.Length; i++)
        {
            var t = overviewTurns[i];
            if (!string.Equals(t.Provider, GoogleProviderId, StringComparison.Ordinal)) continue;
            if (t.At is not { } turnAt || turnAt > asOf) continue;
            if (string.IsNullOrWhiteSpace(t.Session) || string.IsNullOrWhiteSpace(t.Instance)) continue;

            var session = t.Session;
            var instanceId = t.Instance.Trim();
            if (ambiguousTurnSessions.Contains(session)) continue;
            if (turnInstanceBySession.TryGetValue(session, out var existing)
                && !string.Equals(existing, instanceId, StringComparison.Ordinal))
            {
                turnInstanceBySession.Remove(session);
                ambiguousTurnSessions.Add(session);
            }
            else
            {
                turnInstanceBySession[session] = instanceId;
            }
        }

        // 5. Collect causal Gemini-only calls (native transcript steps + uncovered T3 turns).
        var rawCalls = CollectCausalGeminiCalls(steps, overviewTurns, coveredConversations, asOf);

        // 6. Attribute each Gemini call to an account group (Rule 1 -> Rule 2 -> Rule 3).
        for (int i = 0; i < rawCalls.Count; i++)
        {
            var call = rawCalls[i];
            int groupIndex = ResolveCallGroup(
                call,
                groups.Count,
                normConversationHomes,
                groupByExactHome,
                ambiguousExactHomes,
                turnInstanceBySession,
                groupByFolder,
                ambiguousFolders);

            if (groupIndex >= 0)
            {
                groups[groupIndex].RawCalls.Add(call);
            }
            else
            {
                // Unattributable across multiple distinct account groups: mark gap on all groups.
                var gapSpan = PointSpan(call.At);
                for (int g = 0; g < groups.Count; g++)
                    groups[g].Spans.Add(gapSpan);
            }
        }

        // 7. Materialize UnifiedCall rows (splitting total-only T3 turns by each group's 30-day mix)
        //    and assemble UnifiedPoolInput via UnifiedPoolBuilder.Build.
        var pools = new List<UnifiedPoolInput>(groups.Count * 2);
        var mixCutoff = asOf > DateTimeOffset.MinValue.AddDays(30) ? asOf.AddDays(-30) : DateTimeOffset.MinValue;

        for (int g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (group.Readings5h.Count == 0 && group.Readings7d.Count == 0)
                continue;

            MaterializeGroupCalls(group, mixCutoff, asOf);

            if (group.Readings5h.Count > 0)
            {
                var key5 = new UnifiedPoolKey(
                    GoogleProviderId,
                    group.AccountId,
                    PlanId,
                    FiveHourPoolKey,
                    FiveHourPoolLabel,
                    FiveHourWindowSeconds / 60);
                var built5 = UnifiedPoolBuilder.Build(key5, group.Readings5h, group.Calls, group.Spans, HighlightModels, asOf);
                if (built5.Readings.Count > 0)
                    pools.Add(built5);
            }

            if (group.Readings7d.Count > 0)
            {
                var key7 = new UnifiedPoolKey(
                    GoogleProviderId,
                    group.AccountId,
                    PlanId,
                    WeeklyPoolKey,
                    WeeklyPoolLabel,
                    WeeklyWindowSeconds / 60);
                var built7 = UnifiedPoolBuilder.Build(key7, group.Readings7d, group.Calls, group.Spans, HighlightModels, asOf);
                if (built7.Readings.Count > 0)
                    pools.Add(built7);
            }
        }

        var instanceGroupAccounts = new string[view.Instances.Length];
        for (int i = 0; i < view.Instances.Length; i++)
            instanceGroupAccounts[i] = groups[instanceToGroup[i]].AccountId;

        return (pools, instanceGroupAccounts);
    }

    /// <summary>
    /// Computes the Antigravity instance directory name under
    /// <c>&lt;T3Home&gt;/userdata/providers/antigravity/&lt;folder&gt;</c>:
    /// lowercase hex SHA-256 of the UTF-8 instance ID (never the plaintext instance ID).
    /// </summary>
    internal static string FolderOf(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        return Sha256HexLower(instanceId.Trim());
    }

    /// <summary>
    /// Computes the stable cross-restart <see cref="AgInstance.Owner"/> digest matching
    /// <see cref="AntigravityObservationStore"/> (<c>SHA-256("owner:{slot}:{instanceId}")</c>).
    /// </summary>
    internal static string OwnerOf(string sourceSlot, string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSlot);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        return Sha256HexLower($"owner:{sourceSlot.Trim().ToLowerInvariant()}:{instanceId.Trim()}");
    }

    internal static AgInstanceHome HomeOf(string sourceSlot, string instanceId) =>
        new AgInstanceHome(sourceSlot, FolderOf(instanceId)).Normalize();

    internal static bool IsGeminiModel(string? model) =>
        string.IsNullOrWhiteSpace(model)
        || model.Contains("gemini", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyDictionary<string, AgInstanceHome> DiscoverInstanceHomes(
        IEnumerable<string> t3Roots,
        AntigravityObservationStore? store = null,
        OverviewT3? turns = null,
        AgView? view = null)
    {
        var result = new Dictionary<string, AgInstanceHome>(StringComparer.Ordinal);
        if (t3Roots is null) return result;

        HashSet<string>? viewOwners = null;
        if (view is not null)
        {
            viewOwners = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inst in view.Instances)
            {
                if (!string.IsNullOrWhiteSpace(inst.Owner))
                    viewOwners.Add(inst.Owner);
            }
        }

        var turnInstanceIds = new HashSet<string>(StringComparer.Ordinal);
        if (turns?.Turns is { Length: > 0 } turnRows)
        {
            for (int i = 0; i < turnRows.Length; i++)
            {
                var t = turnRows[i];
                if (string.Equals(t.Provider, GoogleProviderId, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(t.Instance))
                {
                    turnInstanceIds.Add(t.Instance.Trim());
                }
            }
        }

        foreach (var rawRoot in t3Roots)
        {
            var root = TryNormalizePath(rawRoot);
            if (root is null) continue;

            var slot = TrySourceSlot(root);
            if (slot is null) continue;

            var instanceIds = new HashSet<string>(StringComparer.Ordinal);
            ReadInstanceIdsFromSettings(Path.Combine(root, "userdata", "settings.json"), instanceIds);
            if (store is not null)
                ReadInstanceIdsFromStore(store, slot, instanceIds);

            foreach (var id in instanceIds)
            {
                var owner = OwnerOf(slot, id);
                result[owner] = HomeOf(slot, id);
            }

            if (viewOwners is not null)
            {
                foreach (var turnId in turnInstanceIds)
                {
                    var candidateOwner = OwnerOf(slot, turnId);
                    if (viewOwners.Contains(candidateOwner) && !result.ContainsKey(candidateOwner))
                        result[candidateOwner] = HomeOf(slot, turnId);
                }
            }
        }

        return result;
    }

    internal static IReadOnlyDictionary<string, AgInstanceHome> DiscoverConversationHomes(
        IEnumerable<string> t3Roots,
        string? standaloneGeminiBrainRoot = null)
    {
        var homes = new Dictionary<string, AgInstanceHome>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);

        if (t3Roots is not null)
        {
            foreach (var rawRoot in t3Roots)
            {
                var root = TryNormalizePath(rawRoot);
                if (root is null) continue;

                var slot = TrySourceSlot(root);
                if (slot is null) continue;

                var providersDir = Path.Combine(root, "userdata", "providers", "antigravity");
                if (!Directory.Exists(providersDir)) continue;

                string[] folderDirs;
                try
                {
                    folderDirs = Directory.GetDirectories(providersDir);
                }
                catch (Exception e) when (IsFilesystemException(e))
                {
                    continue;
                }

                for (int f = 0; f < folderDirs.Length; f++)
                {
                    var folder = Path.GetFileName(folderDirs[f]).Trim().ToLowerInvariant();
                    if (folder.Length == 0) continue;

                    var brainDir = Path.Combine(folderDirs[f], "antigravity-acp", "brain");
                    if (!Directory.Exists(brainDir)) continue;

                    string[] convDirs;
                    try
                    {
                        convDirs = Directory.GetDirectories(brainDir);
                    }
                    catch (Exception e) when (IsFilesystemException(e))
                    {
                        continue;
                    }

                    var home = new AgInstanceHome(slot, folder);
                    for (int c = 0; c < convDirs.Length; c++)
                    {
                        var transcript = Path.Combine(convDirs[c], ".system_generated", "logs", "transcript.jsonl");
                        if (!File.Exists(transcript)) continue;

                        var convId = Path.GetFileName(convDirs[c]);
                        if (string.IsNullOrWhiteSpace(convId) || ambiguous.Contains(convId)) continue;

                        if (homes.TryGetValue(convId, out var existing))
                        {
                            if (existing != home)
                            {
                                homes.Remove(convId);
                                ambiguous.Add(convId);
                            }
                        }
                        else
                        {
                            homes[convId] = home;
                        }
                    }
                }
            }
        }

        // Conversations present in standalone ~/.gemini/antigravity/brain have no T3 instance home;
        // if the same conversation ID also appeared under a T3 instance folder, treat it as ambiguous.
        var standalone = TryNormalizePath(standaloneGeminiBrainRoot);
        if (standalone is not null && Directory.Exists(standalone))
        {
            try
            {
                foreach (var convDir in Directory.GetDirectories(standalone))
                {
                    var transcript = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                    if (!File.Exists(transcript)) continue;
                    var convId = Path.GetFileName(convDir);
                    if (!string.IsNullOrWhiteSpace(convId) && homes.Remove(convId))
                        ambiguous.Add(convId);
                }
            }
            catch (Exception e) when (IsFilesystemException(e))
            {
                // Ignore unreadable standalone brain directory.
            }
        }

        return homes;
    }

    private sealed record InstanceState(
        string Owner,
        AgInstanceHome? Home,
        List<UnifiedReading> Readings5h,
        List<UnifiedReading> Readings7d);

    private sealed class AccountGroup(string accountId)
    {
        public string AccountId { get; } = accountId;
        public List<UnifiedReading> Readings5h { get; } = [];
        public List<UnifiedReading> Readings7d { get; } = [];
        public List<RawGoogleCall> RawCalls { get; } = [];
        public List<UnifiedCall> Calls { get; } = [];
        public List<(DateTimeOffset From, DateTimeOffset To)> Spans { get; } = [];
    }

    private readonly record struct RawGoogleCall(
        DateTimeOffset At,
        string ModelId,
        string? ConversationId,
        string? TurnInstanceId,
        bool HasCompleteBreakdown,
        bool IsConflict,
        long FreshInput,
        long CachedInput,
        long OutputTokens,
        long TotalTokens);

    private static (List<AccountGroup> Groups, int[] InstanceToGroup) BuildAccountGroups(InstanceState[] states)
    {
        // Reset and percentage tolerances are not transitive. Admit an instance only if it
        // matches every member. Owner order fixes both the choice of group and its smallest ID.
        var orderedComponents = new List<List<int>>();
        foreach (int i in Enumerable.Range(0, states.Length).OrderBy(idx => states[idx].Owner, StringComparer.Ordinal))
        {
            var matches = orderedComponents.FirstOrDefault(members =>
                members.All(j => AreSameAccount(states[j].Readings7d, states[i].Readings7d)));
            if (matches is null) orderedComponents.Add([i]);
            else matches.Add(i);
        }

        var groups = new List<AccountGroup>(orderedComponents.Count);
        var instanceToGroup = new int[states.Length];

        for (int g = 0; g < orderedComponents.Count; g++)
        {
            var members = orderedComponents[g];
            var accountId = states[members[0]].Owner;
            var group = new AccountGroup(accountId);
            var combined5h = new List<UnifiedReading>();
            var combined7d = new List<UnifiedReading>();

            foreach (int idx in members)
            {
                instanceToGroup[idx] = g;
                foreach (var r in states[idx].Readings5h)
                    combined5h.Add(r.AccountId == accountId ? r : r with { AccountId = accountId });
                foreach (var r in states[idx].Readings7d)
                    combined7d.Add(r.AccountId == accountId ? r : r with { AccountId = accountId });
            }

            if (combined5h.Count > 0)
                group.Readings5h.AddRange(AssignCycleSteps(combined5h));
            if (combined7d.Count > 0)
                group.Readings7d.AddRange(AssignCycleSteps(combined7d));

            groups.Add(group);
        }

        return (groups, instanceToGroup);
    }

    /// <summary>
    /// Confirms two instances share the same Google account iff their 7-day Gemini pools both have
    /// at least 3 valid causal readings, their latest 7-day reset timestamps agree within 120 seconds,
    /// and their 3 most recent mutually-nearest paired readings (within the 17-minute freshness window)
    /// each agree within 1 quantization step (and 120s on reset when both present).
    /// </summary>
    internal static bool AreSameAccount(
        IReadOnlyList<UnifiedReading> weeklyA,
        IReadOnlyList<UnifiedReading> weeklyB)
    {
        var a = CollapseUniqueTimestampReadings(weeklyA);
        var b = CollapseUniqueTimestampReadings(weeklyB);
        if (a.Count < SameAccountMinMatchingReadings || b.Count < SameAccountMinMatchingReadings)
            return false;

        if (a[^1].ResetAt is not { } resetA || b[^1].ResetAt is not { } resetB)
            return false;
        if ((resetA - resetB).Duration() > SameAccountResetTolerance)
            return false;

        int matched = 0;
        int ia = a.Count - 1;
        int ib = b.Count - 1;
        while (ia >= 0 && ib >= 0 && matched < SameAccountMinMatchingReadings)
        {
            var gap = (a[ia].At - b[ib].At).Duration();
            if (ia > 0 && (a[ia - 1].At - b[ib].At).Duration() < gap)
            {
                ia--;
                continue;
            }
            if (ib > 0 && (a[ia].At - b[ib - 1].At).Duration() < gap)
            {
                ib--;
                continue;
            }

            if (gap <= SameAccountPairWindow)
            {
                var ra = a[ia];
                var rb = b[ib];
                if (ra.ResetAt is { } rta && rb.ResetAt is { } rtb
                    && (rta - rtb).Duration() > SameAccountResetTolerance)
                {
                    return false;
                }

                double tol = Math.Max(ra.Step, rb.Step) + 1e-6;
                if (Math.Abs(ra.UsedPercent - rb.UsedPercent) > tol)
                    return false;

                matched++;
                ia--;
                ib--;
            }
            else if (a[ia].At > b[ib].At)
            {
                ia--;
            }
            else
            {
                ib--;
            }
        }

        return matched >= SameAccountMinMatchingReadings;
    }

    private static List<UnifiedReading> CollapseUniqueTimestampReadings(IReadOnlyList<UnifiedReading> source)
    {
        if (source.Count == 0) return [];
        var sorted = source.OrderBy(r => r.At).ThenBy(r => r.Step).ToArray();
        var result = new List<UnifiedReading>(sorted.Length);
        int i = 0;
        while (i < sorted.Length)
        {
            var instant = sorted[i].At;
            int j = i + 1;
            while (j < sorted.Length && sorted[j].At == instant) j++;

            UnifiedReading? winner = null;
            bool conflict = false;
            for (int k = i; k < j; k++)
            {
                var r = sorted[k];
                if (!double.IsFinite(r.UsedPercent) || r.UsedPercent < 0.0) continue;
                var clamped = r.UsedPercent > 100.0 ? r with { UsedPercent = 100.0 } : r;
                if (winner is null)
                {
                    winner = clamped;
                    continue;
                }

                var prev = winner.Value;
                if (Math.Abs(prev.UsedPercent - clamped.UsedPercent) <= 1e-6)
                {
                    if (clamped.Step < prev.Step) winner = clamped;
                }
                else if (Math.Abs(clamped.Step - prev.Step) > 1e-9)
                {
                    if (clamped.Step < prev.Step) winner = clamped;
                }
                else
                {
                    conflict = true;
                }
            }

            if (winner is { } kept && !conflict)
                result.Add(kept);

            i = j;
        }

        return result;
    }

    private static List<UnifiedReading> ExtractWindowReadings(
        AgInstance instance,
        string accountId,
        int windowSeconds,
        DateTimeOffset? callsThrough,
        DateTimeOffset asOf)
    {
        var entries = new List<(AgPool Pool, List<AgPoint> Points, DateTimeOffset MinAt, DateTimeOffset MaxAt)>();

        foreach (var pool in instance.Pools)
        {
            if (pool.WindowSeconds != windowSeconds || !IsGeminiPool(pool))
                continue;

            var pts = CollectCausalPoolPoints(pool, callsThrough, asOf);
            if (pts.Count == 0) continue;

            DateTimeOffset minAt = pts[0].CheckedAt;
            DateTimeOffset maxAt = pts[0].CheckedAt;
            for (int i = 1; i < pts.Count; i++)
            {
                var t = pts[i].CheckedAt;
                if (t < minAt) minAt = t;
                if (t > maxAt) maxAt = t;
            }
            entries.Add((pool, pts, minAt, maxAt));
        }

        if (entries.Count == 0)
            return [];

        // Choose the latest active Gemini pool for this window length; tie-break in favor of
        // t3_cache_window_id (post-rename) for deterministic stitching.
        var primary = entries
            .OrderByDescending(e => e.MaxAt)
            .ThenByDescending(e => string.Equals(e.Pool.MappingSource, "t3_cache_window_id", StringComparison.Ordinal))
            .ThenBy(e => e.Pool.PoolName, StringComparer.Ordinal)
            .ThenBy(e => e.Pool.PoolKey, StringComparer.Ordinal)
            .First();

        var combined = new List<AgPoint>(primary.Points);

        // Stitch pre-rename history ("Gemini Models · 5-hour" / "Gemini Models · Weekly") strictly
        // before the renamed t3_cache_window_id pool's first causal observation.
        if (string.Equals(primary.Pool.MappingSource, "t3_cache_window_id", StringComparison.Ordinal))
        {
            var oldName = windowSeconds == FiveHourWindowSeconds
                ? "Gemini Models · 5-hour"
                : "Gemini Models · Weekly";
            foreach (var entry in entries)
            {
                if (ReferenceEquals(entry.Pool, primary.Pool)) continue;
                if (!string.Equals(entry.Pool.PoolName, oldName, StringComparison.Ordinal)) continue;
                foreach (var p in entry.Points)
                {
                    if (p.CheckedAt < primary.MinAt)
                        combined.Add(p);
                }
            }
        }

        // Convert to UnifiedReadings; do NOT de-spike, do NOT split rollbacks, and do NOT mark
        // polling gaps as IsGapBefore (transcripts record calls independently of quota polls).
        combined.Sort((a, b) => a.CheckedAt.CompareTo(b.CheckedAt));
        var raw = new List<UnifiedReading>(combined.Count);
        for (int i = 0; i < combined.Count; i++)
        {
            var p = combined[i];
            var used = p.UsedPercent!.Value;
            // Skip exact duplicate points introduced when Current overlaps History.
            if (raw.Count > 0
                && raw[^1].At == p.CheckedAt
                && Math.Abs(raw[^1].UsedPercent - used) <= 1e-9
                && raw[^1].ResetAt == p.ResetAt)
            {
                continue;
            }

            raw.Add(new UnifiedReading(
                At: p.CheckedAt,
                UsedPercent: used,
                ResetAt: p.ResetAt,
                Step: InferStep(used),
                Rounding: "round",
                PlanId: PlanId,
                AccountId: accountId,
                HasConflict: false,
                IsGapBefore: false,
                AvailableAt: p.CheckedAt));
        }

        return AssignCycleSteps(raw);
    }

    private static List<AgPoint> CollectCausalPoolPoints(
        AgPool pool,
        DateTimeOffset? callsThrough,
        DateTimeOffset asOf)
    {
        var points = new List<AgPoint>(pool.History.Length + 1);

        bool IsUsable(AgPoint? p) =>
            p is { UsedPercent: { } used }
            && !string.Equals(p.State, "conflict", StringComparison.Ordinal)
            && !string.Equals(p.State, "missing", StringComparison.Ordinal)
            && double.IsFinite(used)
            && used >= 0.0
            && p.CheckedAt <= asOf
            && (callsThrough is null || p.CheckedAt <= callsThrough.Value);

        for (int i = 0; i < pool.History.Length; i++)
        {
            if (IsUsable(pool.History[i]))
                points.Add(pool.History[i]);
        }

        if (IsUsable(pool.Current))
            points.Add(pool.Current!);

        if (points.Count == 0 && IsUsable(pool.Last))
            points.Add(pool.Last!);

        return points;
    }

    private static List<UnifiedReading> AssignCycleSteps(List<UnifiedReading> readings)
    {
        if (readings.Count == 0) return readings;
        readings.Sort((a, b) => a.At.CompareTo(b.At));

        var result = new List<UnifiedReading>(readings.Count);
        int start = 0;
        while (start < readings.Count)
        {
            int end = start + 1;
            double finestStep = InferStep(readings[start].UsedPercent);
            if (double.IsFinite(readings[start].Step) && readings[start].Step > 0.0 && readings[start].Step < finestStep)
                finestStep = readings[start].Step;

            while (end < readings.Count)
            {
                var prev = readings[end - 1];
                var curr = readings[end];
                bool resetChanged = prev.ResetAt.HasValue && curr.ResetAt.HasValue
                    && (curr.ResetAt.Value - prev.ResetAt.Value).Duration() > CycleResetTolerance;
                if (resetChanged) break;

                double step = InferStep(curr.UsedPercent);
                if (double.IsFinite(curr.Step) && curr.Step > 0.0 && curr.Step < step)
                    step = curr.Step;
                if (step < finestStep) finestStep = step;
                end++;
            }

            for (int k = start; k < end; k++)
                result.Add(readings[k] with { Step = finestStep });

            start = end;
        }

        return result;
    }

    private static double InferStep(double value)
    {
        if (!double.IsFinite(value)) return 1.0;
        double clamped = Math.Clamp(value, 0.0, 100.0);
        if (Math.Abs(clamped - Math.Round(clamped)) <= 1e-6) return 1.0;
        if (Math.Abs(clamped * 10.0 - Math.Round(clamped * 10.0)) <= 1e-5) return 0.1;
        return 0.01;
    }

    internal static bool IsGeminiPool(AgPool pool) =>
        string.Equals(pool.GroupName ?? pool.PoolName, "Gemini Models", StringComparison.OrdinalIgnoreCase)
        || (pool.GroupName is null && pool.PoolName.StartsWith("Gemini ", StringComparison.OrdinalIgnoreCase))
        || string.Equals(pool.MappingSource, "t3_cache_window_id", StringComparison.Ordinal);

    private static List<RawGoogleCall> CollectCausalGeminiCalls(
        AntigravityStepUsage[] steps,
        OverviewTurn[] turns,
        HashSet<string> coveredConversations,
        DateTimeOffset asOf)
    {
        var result = new List<RawGoogleCall>(steps.Length);

        for (int i = 0; i < steps.Length; i++)
        {
            var s = steps[i];
            if (s.At > asOf) continue;
            if (!IsGeminiModel(s.Model)) continue;

            long fresh = Math.Max(0L, s.FreshInput);
            long cached = Math.Max(0L, s.CachedInput);
            long output = Math.Max(0L, s.OutputTokens);
            long total = SafeSum(fresh, cached, output);
            if (total <= 0L) continue;

            result.Add(new RawGoogleCall(
                At: s.At,
                ModelId: GoogleGeminiRateCard.NormalizeModel(s.Model),
                ConversationId: string.IsNullOrWhiteSpace(s.ConversationId) ? null : s.ConversationId,
                TurnInstanceId: null,
                HasCompleteBreakdown: true,
                IsConflict: false,
                FreshInput: fresh,
                CachedInput: cached,
                OutputTokens: output,
                TotalTokens: total));
        }

        for (int i = 0; i < turns.Length; i++)
        {
            var t = turns[i];
            if (!string.Equals(t.Provider, GoogleProviderId, StringComparison.Ordinal)) continue;
            if (t.At is not { } turnAt || turnAt > asOf) continue;
            if (!string.IsNullOrWhiteSpace(t.Session) && coveredConversations.Contains(t.Session)) continue;
            if (!IsGeminiModel(t.Model)) continue;

            var session = string.IsNullOrWhiteSpace(t.Session) ? null : t.Session;
            var instanceId = string.IsNullOrWhiteSpace(t.Instance) ? null : t.Instance.Trim();
            var model = GoogleGeminiRateCard.NormalizeModel(t.Model);

            if (t.Conflict)
            {
                result.Add(new RawGoogleCall(
                    At: turnAt,
                    ModelId: model,
                    ConversationId: session,
                    TurnInstanceId: instanceId,
                    HasCompleteBreakdown: false,
                    IsConflict: true,
                    FreshInput: 0L,
                    CachedInput: 0L,
                    OutputTokens: 0L,
                    TotalTokens: 0L));
                continue;
            }

            if (t.Known is not { } known || known <= 0m) continue;

            bool hasBreakdown = t.FreshInput is >= 0m
                && t.CachedInput is >= 0m
                && t.OutputTokens is >= 0m
                && t.FreshInput.Value + t.CachedInput.Value + t.OutputTokens.Value > 0m;

            if (hasBreakdown)
            {
                long fresh = ClampLong(t.FreshInput!.Value);
                long cached = ClampLong(t.CachedInput!.Value);
                long output = ClampLong(t.OutputTokens!.Value);
                long total = SafeSum(fresh, cached, output);
                if (total <= 0L) continue;

                result.Add(new RawGoogleCall(
                    At: turnAt,
                    ModelId: model,
                    ConversationId: session,
                    TurnInstanceId: instanceId,
                    HasCompleteBreakdown: true,
                    IsConflict: false,
                    FreshInput: fresh,
                    CachedInput: cached,
                    OutputTokens: output,
                    TotalTokens: total));
            }
            else
            {
                long total = ClampLong(known);
                if (total <= 0L) continue;

                result.Add(new RawGoogleCall(
                    At: turnAt,
                    ModelId: model,
                    ConversationId: session,
                    TurnInstanceId: instanceId,
                    HasCompleteBreakdown: false,
                    IsConflict: false,
                    FreshInput: 0L,
                    CachedInput: 0L,
                    OutputTokens: 0L,
                    TotalTokens: total));
            }
        }

        return result;
    }

    private static int ResolveCallGroup(
        in RawGoogleCall call,
        int groupCount,
        Dictionary<string, AgInstanceHome> conversationHomes,
        Dictionary<AgInstanceHome, int> groupByExactHome,
        HashSet<AgInstanceHome> ambiguousExactHomes,
        Dictionary<string, string> turnInstanceBySession,
        Dictionary<string, int> groupByFolder,
        HashSet<string> ambiguousFolders)
    {
        // Rule 1: Conversation directory home (Slot, SHA-256 Folder) matches an instance's home.
        if (call.ConversationId is not null
            && conversationHomes.TryGetValue(call.ConversationId, out var convHome)
            && !ambiguousExactHomes.Contains(convHome)
            && groupByExactHome.TryGetValue(convHome, out var byHomeGroup))
        {
            return byHomeGroup;
        }

        // Rule 2: Fall back to T3 turn's Instance -> SHA-256 FolderOf(Instance) vs instance Home.Folder.
        string? t3InstanceId = call.TurnInstanceId;
        if (t3InstanceId is null
            && call.ConversationId is not null
            && turnInstanceBySession.TryGetValue(call.ConversationId, out var sessionInstanceId))
        {
            t3InstanceId = sessionInstanceId;
        }

        if (!string.IsNullOrWhiteSpace(t3InstanceId))
        {
            var folder = FolderOf(t3InstanceId);
            if (!ambiguousFolders.Contains(folder) && groupByFolder.TryGetValue(folder, out var byFolderGroup))
                return byFolderGroup;
        }

        // Rule 3: Single account group owns remaining calls; multiple distinct groups mark a gap.
        return groupCount == 1 ? 0 : -1;
    }

    private static void MaterializeGroupCalls(
        AccountGroup group,
        DateTimeOffset mixCutoff,
        DateTimeOffset asOf)
    {
        if (group.RawCalls.Count == 0) return;

        decimal recentFresh = 0m, recentCached = 0m, recentOutput = 0m;
        decimal allFresh = 0m, allCached = 0m, allOutput = 0m;

        for (int i = 0; i < group.RawCalls.Count; i++)
        {
            var c = group.RawCalls[i];
            if (!c.HasCompleteBreakdown || c.IsConflict) continue;
            allFresh += c.FreshInput;
            allCached += c.CachedInput;
            allOutput += c.OutputTokens;
            if (c.At >= mixCutoff && c.At <= asOf)
            {
                recentFresh += c.FreshInput;
                recentCached += c.CachedInput;
                recentOutput += c.OutputTokens;
            }
        }

        decimal refFresh = recentFresh + recentCached + recentOutput > 0m ? recentFresh : allFresh;
        decimal refCached = recentFresh + recentCached + recentOutput > 0m ? recentCached : allCached;
        decimal refOutput = recentFresh + recentCached + recentOutput > 0m ? recentOutput : allOutput;
        bool hasReferenceMix = refFresh + refCached + refOutput > 0m;

        for (int i = 0; i < group.RawCalls.Count; i++)
        {
            var c = group.RawCalls[i];
            if (c.IsConflict)
            {
                group.Spans.Add(PointSpan(c.At));
                continue;
            }

            if (c.HasCompleteBreakdown)
            {
                group.Calls.Add(new UnifiedCall(
                    At: c.At,
                    Provider: GoogleProviderId,
                    ModelId: c.ModelId,
                    Tier: "standard",
                    FreshInput: c.FreshInput,
                    CachedInput: c.CachedInput,
                    CacheWrite5m: 0L,
                    CacheWrite1h: 0L,
                    OutputTokens: c.OutputTokens,
                    WebSearchRequests: 0L,
                    AvailableAt: c.At));
            }
            else if (hasReferenceMix)
            {
                var (fresh, cached, output) = SplitTotalByShares(c.TotalTokens, refFresh, refCached, refOutput);
                group.Calls.Add(new UnifiedCall(
                    At: c.At,
                    Provider: GoogleProviderId,
                    ModelId: c.ModelId,
                    Tier: "standard",
                    FreshInput: fresh,
                    CachedInput: cached,
                    CacheWrite5m: 0L,
                    CacheWrite1h: 0L,
                    OutputTokens: output,
                    WebSearchRequests: 0L,
                    AvailableAt: c.At));
            }
            else
            {
                // Total-only T3 turn with zero complete-breakdown reference calls: mark gap.
                group.Spans.Add(PointSpan(c.At));
            }
        }
    }

    /// <summary>
    /// Allocates <paramref name="total"/> across Fresh / Cached / Output proportionally to the reference
    /// totals using Hamilton's largest-remainder method so <c>Fresh + Cached + Output == total</c> exactly
    /// and zero-share components stay zero.
    /// </summary>
    internal static (long Fresh, long Cached, long Output) SplitTotalByShares(
        long total,
        decimal refFresh,
        decimal refCached,
        decimal refOutput)
    {
        decimal refSum = refFresh + refCached + refOutput;
        if (total <= 0L || refSum <= 0m) return (0L, 0L, 0L);

        decimal exactF = total * (refFresh / refSum);
        decimal exactC = total * (refCached / refSum);
        decimal exactO = total * (refOutput / refSum);

        long f = (long)Math.Floor(exactF);
        long c = (long)Math.Floor(exactC);
        long o = (long)Math.Floor(exactO);
        long rem = total - f - c - o;

        decimal remF = refFresh > 0m ? exactF - f : -1m;
        decimal remC = refCached > 0m ? exactC - c : -1m;
        decimal remO = refOutput > 0m ? exactO - o : -1m;

        while (rem > 0)
        {
            if (remC >= remF && remC >= remO && refCached > 0m)
            {
                c++;
                remC = -1m;
            }
            else if (remF >= remO && refFresh > 0m)
            {
                f++;
                remF = -1m;
            }
            else if (refOutput > 0m)
            {
                o++;
                remO = -1m;
            }
            else if (refCached > 0m)
            {
                c++;
            }
            else if (refFresh > 0m)
            {
                f++;
            }
            else
            {
                o++;
            }
            rem--;
        }

        while (rem < 0)
        {
            if (c >= f && c >= o && c > 0L) c--;
            else if (f >= o && f > 0L) f--;
            else if (o > 0L) o--;
            else break;
            rem++;
        }

        return (f, c, o);
    }

    private static (DateTimeOffset From, DateTimeOffset To) PointSpan(DateTimeOffset at) =>
        (at > DateTimeOffset.MinValue ? at.AddTicks(-1) : at, at);

    private static Dictionary<string, AgInstanceHome> NormalizeHomeMap(
        IReadOnlyDictionary<string, AgInstanceHome>? raw)
    {
        var map = new Dictionary<string, AgInstanceHome>(StringComparer.Ordinal);
        if (raw is null) return map;
        foreach (var (key, value) in raw)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var norm = value.Normalize();
            if (norm.IsValid)
                map[key] = norm;
        }
        return map;
    }

    private static List<string> ResolveT3Roots(IReadOnlyList<string>? explicitRoots)
    {
        var candidates = new List<string>();
        if (explicitRoots is not null)
        {
            candidates.AddRange(explicitRoots);
        }
        else
        {
            var configured = Environment.GetEnvironmentVariable("T3CODE_HOME");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                candidates.Add(configured.Trim());
            }
            else
            {
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (profile.Length > 0) candidates.Add(Path.Combine(profile, ".t3"));
                if (local.Length > 0) candidates.Add(Path.Combine(local, "T3-School", "t3"));
            }
        }

        var result = new List<string>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var normalized = TryNormalizePath(candidate);
            if (normalized is not null && !result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                result.Add(normalized);
        }
        return result;
    }

    private static string? ResolveStandaloneGeminiBrainRoot()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length == 0) return null;
        return TryNormalizePath(Path.Combine(profile, ".gemini", "antigravity", "brain"));
    }

    private static void ReadInstanceIdsFromSettings(string settingsPath, HashSet<string> ids)
    {
        if (!File.Exists(settingsPath)) return;
        try
        {
            using var stream = new FileStream(settingsPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!doc.RootElement.TryGetProperty("providerInstances", out var providers)
                || providers.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var entry in providers.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                if (!entry.Value.TryGetProperty("driver", out var driverProp)
                    || driverProp.ValueKind != JsonValueKind.String
                    || !string.Equals(driverProp.GetString(), "antigravity", StringComparison.Ordinal))
                {
                    continue;
                }

                var id = entry.Name.Trim();
                if (id.Length > 0) ids.Add(id);
            }
        }
        catch (Exception e) when (IsFilesystemException(e) || e is JsonException)
        {
            // Ignore unreadable or malformed settings; DB and turn discovery still apply.
        }
    }

    private static void ReadInstanceIdsFromStore(AntigravityObservationStore store, string slot, HashSet<string> ids)
    {
        var dbPath = store.DatabasePath(slot);
        if (!File.Exists(dbPath)) return;
        try
        {
            using var db = store.Open(slot, SqliteOpenMode.ReadOnly);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT instance_id FROM ag_pool_binding WHERE source_slot = $slot;";
            cmd.Parameters.AddWithValue("$slot", slot);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                var id = reader.GetString(0).Trim();
                if (id.Length > 0) ids.Add(id);
            }
        }
        catch (Exception e) when (AntigravityObservationStore.IsStorageFailure(e))
        {
            // Best-effort discovery from observation DB.
        }
    }

    private static string? TrySourceSlot(string normalizedRoot)
    {
        try
        {
            return AntigravityObservationStore.SourceSlot(normalizedRoot);
        }
        catch (Exception e) when (IsFilesystemException(e))
        {
            return null;
        }
    }

    private static string? TryNormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch (Exception e) when (IsFilesystemException(e))
        {
            return null;
        }
    }

    private static bool IsFilesystemException(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static long ClampLong(decimal value)
    {
        if (value <= 0m) return 0L;
        if (value >= long.MaxValue) return long.MaxValue;
        return (long)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static long SafeSum(long a, long b, long c)
    {
        decimal sum = (decimal)a + b + c;
        return sum >= long.MaxValue ? long.MaxValue : (long)sum;
    }

    private static string Sha256HexLower(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
