using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;

namespace TokenScope.Core.Analytics;

/// <summary>An account a read found signed in. Its owner is the same name after a start or at another place, its scope key is not.</summary>
internal sealed record QuotaOwner(string Provider, string? Slot, string Owner, string? ScopeKey);

/// <summary>What one read found at these providers. One that could not be read is among them, and nothing of it below.</summary>
internal sealed record QuotaReading(string[] Providers, QuotaFigure[] Figures, QuotaOwner[] Owners);

/// <summary>
/// The one list of quota figures. The pages, the small windows and the tray read it, and every read of the sources goes
/// into it. A number stays with its time until the same pool has been read again, or until its account has gone.
/// </summary>
internal sealed class QuotaFigureBook
{
    internal const string FileName = "quota-last.json";
    private const int Format = 1;
    private const long WriteEveryMilliseconds = 3_600_000;

    private sealed record Kept(QuotaFigure Figure, string? Owner, DateTimeOffset? SeenAt, string? WindowName);
    private sealed record KeptFile(int Format, Kept[] Figures);

    private readonly object _gate = new();
    private readonly ISnapshotRevisionTracker _tracker;
    private readonly OverviewAccountHeld? _held;
    private readonly QuotaHistoryMembers _history = new();
    private readonly string? _file;
    private QuotaFigure[]? _figures;
    private QuotaFigure[]? _written;
    private long? _writtenAt;
    private long _scope;
    private readonly List<(string Key, long ReadIn)> _carriedClaude = [];

    internal QuotaFigureBook(ISnapshotRevisionTracker tracker, OverviewAccountHeld? held, string? file = null)
    {
        (_tracker, _held, _file, _scope) = (tracker, held, file, tracker.Capture().ScopeEpoch);
        _figures = Load(file);
    }

    internal static SnapshotSource SourceOf(string provider) => provider switch
    {
        "openai" => SnapshotSource.Codex, "anthropic" => SnapshotSource.Claude, "google" => SnapshotSource.Ag, _ => SnapshotSource.None
    };

    internal string ClaudeHistoryReference(string owner) => _history.Reference("anthropic", owner);

    internal object HistoryMembers(QuotaReading? forPacket = null)
    {
        lock (_gate)
        {
            Follow(checkHistory: true);
            return _history.Snapshot(forPacket);
        }
    }

    /// <summary>What is known now, or null while nothing ever was. The same array as long as nothing changes.</summary>
    internal QuotaFigure[]? Peek(DateTimeOffset now)
    {
        lock (_gate)
        {
            Follow();
            if (_figures is not { } figures) return null;
            QuotaFigure[]? changed = null;
            for (var i = 0; i < figures.Length; i++)
                if (figures[i].At(now) is var figure && !ReferenceEquals(figure, figures[i])) (changed ??= [.. figures])[i] = figure;
            return _figures = changed ?? figures;
        }
    }

    /// <summary>Puts in what a read that began at <paramref name="at"/> has found. True if anything is different now.</summary>
    internal bool Take(SnapshotFence fence, QuotaReading read, DateTimeOffset at, DateTimeOffset now)
    {
        lock (_gate)
        {
            // An account has changed since. What was read may be of the one that is gone.
            if (_tracker.Capture() is var current && (current.BootId, current.ScopeEpoch) != (fence.BootId, fence.ScopeEpoch)) return false;
            if (current.ScopeEpoch != _scope || (_carriedClaude.Count != 0 || _history.Pending) && read.Providers.Contains("anthropic"))
                Follow(current);
            // Providers includes failed reads. Only a returned scope proves this projection
            // read the labels. A successful empty projection withdraws the old slots in Follow.
            if (_carriedClaude.Count != 0 && read.Owners.Any(o => o.Provider == "anthropic")) _carriedClaude.Clear();
            _history.Take(read.Owners, fence.ScopeEpoch);
            var before = (_figures ?? []).ToLookup(f => read.Providers.Contains(f.Provider));
            var known = before[true].Where(f => !Replaced(f)).ToList();
            List<QuotaFigure> next = [];
            foreach (var found in read.Figures)
            {
                var figure = found with { ReadIn = fence.ScopeEpoch };
                var last = known.FirstOrDefault(f => SamePool(f, figure));
                if (last is not null) known.Remove(last);
                next.Add(last is null ? figure : Follows(last, figure, now));
            }
            foreach (var last in known)
            {
                // The source answers and no longer names this window: once its round is over there is nothing left to wait for.
                if (last.ResetsAt <= now && read.Figures.Any(f => f.Hold is null && f.Provider == last.Provider && f.Owner == last.Owner)) continue;
                var owner = Owners(last).FirstOrDefault(o => o.Owner == last.Owner);
                // Of an account that was there before the start nothing is known yet.
                var figure = last.LastRun && owner is null || last.SeenAt > at || last.Hold == "inactive" ? last : last with { Hold = "lost" };
                if (owner is not null) figure = figure with { ScopeKey = owner.ScopeKey, ReadIn = fence.ScopeEpoch, LastRun = false };
                if (figure.Provider == "google" || next.All(f => f.Id != figure.Id)) next.Add(figure);
            }
            var all = QuotaFigures.Ordered(Named([.. before[false], .. next], _figures ?? []).Select(f => f.At(now)));
            if (_figures is null && all.Length == 0 || _figures is { } shown && shown.SequenceEqual(all)) return false;
            _figures = all;
            return true;
        }

        IEnumerable<QuotaOwner> Owners(QuotaFigure figure) => read.Owners.Where(o => o.Provider == figure.Provider
            && (o.Provider != "anthropic" || o.Slot == figure.Slot));
        bool Replaced(QuotaFigure figure) => (figure.LastRun || figure.Provider == "anthropic")
            && Owners(figure).Any() && Owners(figure).All(o => o.Owner != figure.Owner);
    }

    // OpenAI has one account at a time, and not every reading of it says which.
    private static bool SamePool(QuotaFigure a, QuotaFigure b) => a.Provider == b.Provider && Pool(a.Id) == Pool(b.Id)
        && (a.Owner == b.Owner || a.Provider == "openai" && (a.Owner is null || b.Owner is null));

    private static QuotaFigure Follows(QuotaFigure last, QuotaFigure found, DateTimeOffset now)
    {
        var (id, owner) = (found.Id, found.Owner ?? last.Owner);
        // The source has gone through its readings again and takes the last one back: it was somebody else's.
        if (last.Verdicts > 0 && found.Verdicts > last.Verdicts && found.SeenAt < last.SeenAt) return found with { TakenBack = last.SeenAt };
        if (last.Verdicts > 0 && found.SeenAt == last.SeenAt) found = found with { Verdicts = last.Verdicts };
        if (last.TakenBack > found.SeenAt) found = found with { TakenBack = last.TakenBack };
        if (found.Hold == "unconfirmed" && GoesOn(last.Named, found)) found = found with { Hold = null };
        found = found with { Named = found.Named ?? last.Named };
        // A read that took longer, or a source that is behind, knows nothing newer.
        if (last.SeenAt > found.SeenAt && last.SeenAt <= now)
            return last with { Id = id, Owner = owner, ScopeKey = found.ScopeKey, ReadIn = found.ReadIn,
                Hold = last.LastRun ? found.Hold : last.Hold, LastRun = false };
        if (found.Hold is null or "inactive" && found.Left.HasValue) return found with { Owner = owner };
        var number = last.Left.HasValue && !(found.Left.HasValue && found.ReadAt > last.ReadAt) ? last : found;
        return found with { Owner = owner, Source = number.Source, Left = number.Left, ReadAt = number.ReadAt, StaleAt = number.StaleAt,
            ResetsAt = number.ResetsAt, Hold = found.Hold ?? "lost", SeenAt = found.SeenAt ?? last.SeenAt };
    }

    // While Codex works, every few seconds a reading comes without an account, or before the program knows it. It is of the
    // same one if it goes on from a reading that said whose it is: another account is in another round.
    private static bool GoesOn((DateTimeOffset At, double Left, DateTimeOffset? ResetsAt)? named, QuotaFigure found) => named is { } from
        && (found.ReadAt - from.At)?.Duration() <= QuotaForecastV2Service.ReadingLifetime && Math.Abs(from.Left - found.Left ?? double.NaN) <= 1
        && (found.ResetsAt - from.ResetsAt)?.Duration() <= TimeSpan.FromMinutes(2);

    // An account that has gone takes its figures with it, before anything is read again. All others stay as they are.
    private void Follow(bool checkHistory = false)
    {
        var current = _tracker.Capture();
        if (current.ScopeEpoch != _scope || checkHistory && _history.Pending)
        {
            Follow(current);
            return;
        }
        // While a projection is outstanding, the tray and the page usually ask about
        // the same logins. Rebuild the list only when one is no longer confirmed.
        foreach (var (key, readIn) in _carriedClaude)
            if (_held?.Invoke("anthropic", key, current.BootId, readIn) != true)
            {
                Follow(current);
                return;
            }
    }

    private void Follow(SnapshotFence current)
    {
        var changed = current.ScopeEpoch == _scope ? SnapshotSource.None : _tracker.ScopeChangedSince(_scope);
        _scope = current.ScopeEpoch;
        if (_carriedClaude.Count != 0) changed |= SnapshotSource.Claude;
        _carriedClaude.Clear();
        // A login may have several figures and a history. Ask once under the key and epoch they were read in.
        Dictionary<(string Provider, string Key, long ReadIn), bool?> known = [];
        bool? Held(string provider, string key, long readIn)
        {
            if (!known.TryGetValue((provider, key, readIn), out var answer))
            {
                known[(provider, key, readIn)] = answer = _held?.Invoke(provider, key, current.BootId, readIn);
                // A previously valid slot can still be using the labels from the last scope.
                if (provider == "anthropic" && answer == true) _carriedClaude.Add((key, readIn));
            }
            return answer;
        }

        if (_held is not null) _history.Follow(changed, Held);
        if (_figures is null || changed == SnapshotSource.None) return;
        var left = _figures.Where(f => f.LastRun || (changed & SourceOf(f.Provider)) == 0
            || f.ScopeKey is { } key && Held(f.Provider, key, f.ReadIn) == true).ToArray();
        if (left.Length < _figures.Length) _figures = QuotaFigures.Ordered(Named(left, _figures));
    }

    // The first Google account is "google", the next one "google-2". Each keeps its name when another one comes; when one
    // goes, those behind it move up, because the cards of the page show the first.
    private static IEnumerable<QuotaFigure> Named(QuotaFigure[] figures, QuotaFigure[] before)
    {
        static IEnumerable<string?> Owners(QuotaFigure[] of) => of.Where(f => f.Provider == "google")
            .OrderBy(f => Account(f.Id).Length).ThenBy(f => Account(f.Id), StringComparer.Ordinal).Select(f => f.Owner);
        var there = Owners(figures).ToHashSet();
        var order = Owners(before).Concat(Owners(figures)).Where(there.Contains).Distinct().ToList();
        return figures.Select(f => f.Provider != "google" ? f
            : f with { Id = (order.IndexOf(f.Owner) is > 0 and var n ? $"google-{n + 1}" : "google") + Pool(f.Id) });
    }

    private static string Account(string id) => id[..id.IndexOf('.')];
    private static string Pool(string id) => id[id.IndexOf('.')..];

    /// <summary>Writes what is known for the next start: when the program ends, and at most once an hour.</summary>
    internal void Keep(bool ending)
    {
        if (_file is null) return;
        lock (_gate)
        {
            Follow();
            // What has not been confirmed since the last start is either on the disk already or of an account that has gone.
            var figures = (_figures ?? []).Where(f => !f.LastRun && f.Left.HasValue && f.Hold != "inactive").ToArray();
            if (figures.Length == 0 || _written?.SequenceEqual(figures) == true
                || !ending && _writtenAt is { } before && Environment.TickCount64 - before < WriteEveryMilliseconds) return;
            _writtenAt = Environment.TickCount64;
            try
            {
                var next = _file + ".tmp";
                File.WriteAllText(next, JsonSerializer.Serialize(new KeptFile(Format, [.. figures.Select(f => new Kept(f, f.Owner, f.SeenAt, f.WindowName))])));
                File.Move(next, _file, overwrite: true);
                _written = figures;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next start then begins without them.
            }
        }
    }

    private static QuotaFigure[]? Load(string? file)
    {
        try
        {
            if (file is null || JsonSerializer.Deserialize<KeptFile>(File.ReadAllText(file)) is not { Format: Format, Figures: { } kept }
                || kept.Any(k => k is not { Figure: { Id: { } id, Provider: not null, Slot: not null, Source: not null } } || !id.Contains('.'))) return null;
            return QuotaFigures.Ordered(kept.Select(k => k.Figure with { Hold = "unconfirmed", Owner = k.Owner, SeenAt = k.SeenAt, WindowName = k.WindowName, LastRun = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
