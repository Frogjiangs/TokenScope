using TokenScope.Core.Domain;

namespace TokenScope.Core.ClaudeCode;

/// <summary>
/// A reset that an account's own channel has shown, and the time it speaks
/// for. A confirmed early reset ends the clock before it: from then on that
/// clock is no reason to refuse a reading.
/// </summary>
internal sealed class ClaudeClockReference(DateTimeOffset at, DateTimeOffset reset, DateTimeOffset from)
{
    public DateTimeOffset At { get; } = at;
    public DateTimeOffset Reset { get; } = reset;
    public DateTimeOffset From { get; } = from;
    public DateTimeOffset Until { get; set; } = DateTimeOffset.MaxValue;
    public bool Covers(DateTimeOffset time) => From <= time && time < Until;
}

public sealed partial class ClaudeQuotaSignalStore
{
    /// <summary>A reading of an account's own channel that did not fit its clock when it was observed.</summary>
    private sealed record WaitingReading(Signal Signal, string Account, string Org, string Why);

    /// <summary>
    /// Follows the quota clocks of every account through its own channels (the
    /// events of its instances, the usage its config directories cached) in the
    /// order of observation, and says from when until when a reset counts.
    /// <para>
    /// A reset time that contradicts the account's clock is either an early
    /// reset with a new schedule or a reading of somebody else. What speaks for
    /// the reset: the same answer carries another window of this account; the
    /// login is known before and after; every new window in the answer began
    /// after the last reading on its old clock, and less is used. All of that
    /// counts at once when a file has everything back near zero, else with the
    /// next reading. Without it readings have to agree for ten minutes. An
    /// answer has one owner, so its new windows count together or not at all,
    /// and what is doubtful about one of them is doubtful about the others.
    /// Usage that could be that of another account with this reset time stays
    /// out, and a reset is withdrawn when the clock before it goes on.
    /// </para>
    /// Everything is derived from the stored facts on each pass, so a restart,
    /// a power loss or a change of version gives the same verdicts.
    /// </summary>
    private sealed class QuotaClocks
    {
        // Two lines about one request are one piece of evidence.
        private static readonly TimeSpan Apart = TimeSpan.FromSeconds(1);
        // For a moment after a reset an answer may still be from before it.
        private static readonly TimeSpan Lag = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan Forget = TimeSpan.FromHours(1);
        private static readonly TimeSpan Tolerance = ClaudeQuotaSignalReader.ResetTolerance;
        private static readonly TimeSpan Horizon = ClaudeQuotaSignalReader.WeeklyPhaseHorizon;
        private const double Fresh = 5d;

        public Dictionary<string, WaitingReading> Held { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Account, string Org, string Scope), List<ClaudeClockReference>> _series = [];
        private readonly Dictionary<(string Account, string Org), Login> _logins = [];

        private sealed class Login(string account, string org)
        {
            public readonly string Account = account, Org = org;
            public readonly Track FiveHour = new(false), Weekly = new(true);
            /// <summary>The five-hour window that one answer showed beside the week of this account.</summary>
            public DateTimeOffset? BesideWeek;
            public Track? Of(string scope) => scope == ClaudeQuotaScopes.FiveHour ? FiveHour
                : ClaudeQuotaSignalReader.IsWeekly(scope) ? Weekly : null;
        }

        /// <summary>The five-hour window of a login, or its weekly windows: they share one phase.</summary>
        private sealed class Track(bool weekly)
        {
            public readonly bool Weekly = weekly;
            public readonly TimeSpan Window = weekly ? TimeSpan.FromDays(7) : TimeSpan.FromHours(5);
            // Claude rounds down, so a window seems to begin before its first request: up to ten minutes in all
            // 50 five-hour windows seen until 12-22. Weekly resets were only seen on full hours, rounded either way.
            public readonly TimeSpan Rounding = weekly ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10);
            // Clocks that held a while ago still identify the readings of that time.
            public readonly List<(DateTimeOffset From, DateTimeOffset Reset)> Clocks = [];
            public DateTimeOffset At;
            public Era Now = new();
            public NewClock? Open, Applied;
            public int Refuted;
            public DateTimeOffset RefutedAt;

            public DateTimeOffset? Clock => Clocks.Count == 0 ? null : Clocks[^1].Reset;
            public bool Same(DateTimeOffset a, DateTimeOffset b) => Weekly
                ? ClaudeQuotaSignalReader.PhaseDistance(a, b) <= Tolerance : (a - b).Duration() <= Tolerance;
            public bool Agrees(DateTimeOffset reset) => Clock is { } clock && Same(clock, reset);
        }

        /// <summary>What is known since the last early reset of a track.</summary>
        private sealed class Era
        {
            public DateTimeOffset Since = DateTimeOffset.MinValue;
            public readonly Dictionary<string, ClaudeClockReference> Latest = new(StringComparer.Ordinal);
            public readonly Dictionary<(string, DateTimeOffset), ClaudeClockReference> Seen = [];
            public readonly Dictionary<string, double> Used = new(StringComparer.Ordinal);
        }

        /// <summary>A new schedule: open while it lacks evidence, applied until the old clock cannot return.</summary>
        private sealed class NewClock(DateTimeOffset first, DateTimeOffset replaces)
        {
            public readonly DateTimeOffset First = first, Replaces = replaces;
            public readonly List<(Signal Signal, SignalWindow[] Windows)> Readings = [];
            public DateTimeOffset At, End, ReturnAt;
            public double? Used;
            public int Times, Proven, Returns;
            // Quick: counted before readings had agreed for a while, and no answer has shown it beside another own window.
            public bool Began, Less, Whole, Quick, ReturnProven;
            public Era? Before;
        }

        public void Observe(Signal s, string account, string org, Func<Signal, bool> proves)
        {
            if (!_logins.TryGetValue((account, org), out var own))
                _logins[(account, org)] = own = new(account, org);
            List<SignalWindow>? off = null;
            var isEvent = ClaudeQuotaSignalReader.IsReferenceSource(s.Source);
            foreach (var w in s.Windows)
            {
                if (w.Reset is not { } reset || own.Of(w.Scope) is not { } track) continue;
                // Only files have shown this clock so far. They name their login and an event does not, so it has to fit them.
                if (isEvent && !track.Now.Latest.ContainsKey(w.Scope) && track.Clock is { } clock
                    && ClaudeQuotaSignalReader.Incompatible(w.Scope, s.At, reset, track.At, clock))
                    Refer(own, track, w.Scope, track.At, clock);
                if (Ended(track, reset, s.At)
                    || track.Now.Latest.GetValueOrDefault(w.Scope) is { } prior
                        && ClaudeQuotaSignalReader.Incompatible(w.Scope, s.At, reset, prior.At, prior.Reset))
                    (off ??= []).Add(w);
            }
            if (off is null)
            {
                Accept(own, s);
                return;
            }

            var proven = proves(s);
            var groups = off.GroupBy(w => own.Of(w.Scope)!).ToArray();
            var back = groups.Where(g => g.Any(w => Ended(g.Key, w.Reset!.Value, s.At))).ToArray();
            if (back.Length > 0)
            {
                Hold(s, own, ClaudeQuotaSignalReader.EndedByReset);
                var needed = IsOwn(own, s) ? 1 : 2;
                if (back.Count(g => GoesOn(g.Key, s, proven, needed)) == groups.Length) Accept(own, s);
                return;
            }

            var mine = IsOwn(own, s);
            if (!mine && IsElsewhere(own, s))
            {
                Hold(s, own, ClaudeQuotaSignalReader.ConflictsWithOtherAccount);
                return;
            }

            foreach (var group in groups)
            {
                var track = group.Key;
                var windows = group.ToArray();
                if (track.Open is not { } open || !Continues(track, open, s.At, windows[0].Reset!.Value))
                    track.Open = open = new NewClock(s.At, track.Clock ?? track.Now.Latest[windows[0].Scope].Reset);
                Add(own, track, open, s, proven, windows);
            }
            var opened = groups.Select(g => g.Key.Open!).ToArray();
            // Whoever has one of these windows has the others too, also in the readings that show only one of them.
            if (!opened.All(o => o.Began))
                foreach (var open in opened) open.Began = false;
            var distrust = groups.Max(g => Distrust(g.Key, s.At));
            // Less of one window is enough: the other may have been fresh before the reset too.
            var began = distrust == 0 && opened[0].Began && opened.Any(o => o.Less);
            Hold(s, own, began ? ClaudeQuotaSignalReader.ResetUnconfirmed : ClaudeQuotaSignalReader.ResetUnexplained);
            var agreed = opened.Any(o => o.Times >= 3 && o.Proven >= 2 && o.At - o.First >= Patience * (1 << Math.Min(distrust, 8)));
            Track[] tracks = [own.FiveHour, own.Weekly];
            if (!mine && !agreed && !(began && opened.Any(o => o.Proven > 0 && (o.Whole || o.Times >= 2))))
            {
                // The owner of a window that was believed quickly also has one that nothing explains: it is not this account.
                if (!opened[0].Began)
                    foreach (var track in tracks)
                        if (track.Applied is { Quick: true } && s.Windows.Any(w => w.Reset is { } reset && own.Of(w.Scope) == track && track.Agrees(reset)))
                            Withdraw(track, s.At);
                return;
            }
            foreach (var group in groups) Apply(own, group.Key, quick: !agreed);
            // The other windows of the answers that count by now.
            foreach (var track in tracks)
                if (track.Open is { } open && (agreed || open.Began) && open.Readings.Any(r => IsOwn(own, r.Signal, settled: false)))
                    Apply(own, track, quick: !agreed);
            Accept(own, s);
        }

        private void Hold(Signal s, Login own, string why) => Held[s.Key] = new(s, own.Account, own.Org, why);

        private static bool Ended(Track track, DateTimeOffset reset, DateTimeOffset at) =>
            track.Applied is { } applied && !track.Agrees(reset) && track.Same(applied.Replaces, reset)
            && (track.Weekly ? at - applied.First <= Horizon : at < applied.Replaces);

        /// <summary>The clock that a reset had ended goes on, as readings of the account say: there was no reset.</summary>
        private bool GoesOn(Track track, Signal s, bool proven, int needed)
        {
            var applied = track.Applied!;
            if (s.At - applied.First <= Lag) return false;
            if (s.At - applied.ReturnAt >= Apart) applied.Returns++;
            applied.ReturnAt = s.At;
            applied.ReturnProven |= proven;
            if (applied.Returns < needed || !applied.ReturnProven) return false;
            Withdraw(track, s.At);
            return true;
        }

        private static void Withdraw(Track track, DateTimeOffset at)
        {
            var applied = track.Applied!;
            foreach (var reference in track.Now.Seen.Values) reference.Until = DateTimeOffset.MinValue;
            track.Now = applied.Before!;
            foreach (var reference in track.Now.Seen.Values) reference.Until = DateTimeOffset.MaxValue;
            track.Clocks.RemoveAll(c => c.From >= applied.First);
            track.Applied = null;
            Refute(track, at);
        }

        private static void Refute(Track track, DateTimeOffset at)
        {
            track.Refuted = Distrust(track, at) + 1;
            track.RefutedAt = at;
            track.Open = null;
        }

        private static int Distrust(Track track, DateTimeOffset at) =>
            track.Refuted > 0 && at - track.RefutedAt <= Horizon ? track.Refuted : 0;

        private static bool Continues(Track track, NewClock open, DateTimeOffset at, DateTimeOffset reset) =>
            track.Same(open.End, reset)
            || QuotaPeriods.Same(open.At, open.End, open.Used, at, reset, track.Window, Tolerance);

        private static void Add(Login own, Track track, NewClock open, Signal s, bool proven, SignalWindow[] windows)
        {
            if (open.Times == 0)
            {
                // Within one period usage only grows, and a new period begins after the last reading of the old one.
                var known = windows.Where(w => w.Percent != null && track.Now.Used.ContainsKey(w.Scope)).ToArray();
                open.Less = known.Length > 0 && known.All(w => w.Percent <= track.Now.Used[w.Scope])
                    && (known.Any(w => w.Percent <= track.Now.Used[w.Scope] - 1) || known.All(w => w.Percent <= 1));
                var begin = windows[0].Reset!.Value - track.Window;
                open.Began = begin >= track.At - track.Rounding && begin <= s.At + (track.Weekly ? track.Rounding : Tolerance);
                // One file names its login twice and has nothing left over from before.
                open.Whole = open.Less && s.Source == ClaudeQuotaSources.ClaudeConfigCache
                    && known.Any(w => track.Now.Used[w.Scope] - w.Percent >= Fresh)
                    && s.Windows.All(w => w.Reset is not { } reset || own.Of(w.Scope) is not { } t || t.Agrees(reset) || w.Percent is null or <= Fresh);
            }
            if (open.Times == 0 || s.At - open.At >= Apart) open.Times++;
            if (proven) open.Proven++;
            open.Readings.Add((s, windows));
            (open.At, open.End, open.Used) = (s.At, windows[0].Reset!.Value, windows.Max(w => w.Percent));
        }

        private void Apply(Login own, Track track, bool quick)
        {
            var reset = track.Open!;
            reset.Before = track.Now;
            reset.Quick = quick;
            foreach (var reference in track.Now.Seen.Values) reference.Until = reset.First;
            track.Now = new Era { Since = reset.First };
            foreach (var (signal, windows) in reset.Readings)
            {
                foreach (var w in windows)
                {
                    Refer(own, track, w.Scope, signal.At, w.Reset!.Value);
                    if (w.Percent is { } used) track.Now.Used[w.Scope] = used;
                }
            }
            track.Clocks.Add((reset.First, reset.End));
            track.At = reset.At;
            track.Applied = reset;
            track.Open = null;
        }

        private void Refer(Login own, Track track, string scope, DateTimeOffset at, DateTimeOffset reset)
        {
            if (track.Now.Seen.ContainsKey((scope, reset))) return;
            var reference = new ClaudeClockReference(at, reset, track.Now.Since);
            if (!_series.TryGetValue((own.Account, own.Org, scope), out var series))
                _series[(own.Account, own.Org, scope)] = series = [];
            series.Add(reference);
            track.Now.Seen[(scope, reset)] = track.Now.Latest[scope] = reference;
        }

        private void Accept(Login own, Signal s)
        {
            var isEvent = ClaudeQuotaSignalReader.IsReferenceSource(s.Source);
            foreach (var w in s.Windows)
            {
                if (w.Reset is not { } reset || own.Of(w.Scope) is not { } track) continue;
                // Where events watch some weekly windows, the others do not move the phase.
                var decides = track.Now.Latest.Count == 0 || track.Now.Latest.ContainsKey(w.Scope);
                if (track.Open is { } open)
                {
                    if (track.Agrees(reset))
                    {
                        if (s.At - open.First > Lag) Refute(track, s.At);
                        track.Open = null;
                    }
                    // The old window has run out meanwhile, so nothing contradicts the new one any more.
                    else if (decides && Continues(track, open, s.At, reset)) Apply(own, track, quick: false);
                    else if (decides) track.Open = null;
                }
                if (track.Agrees(reset))
                {
                    track.At = s.At;
                    // Readings of somebody else that take turns with those of the account keep the new clock going too: only a
                    // longer time without the old one says that its last return was a late answer.
                    if (track.Applied is { } applied && s.At - applied.ReturnAt > Forget) applied.Returns = 0;
                }
                else if (decides)
                {
                    if (track.Clock is { } clock)
                    {
                        // Files alone have no guard. The clock before stays true for its time.
                        if (Distrust(track, s.At) > 0 || ClaudeQuotaSignalReader.Incompatible(w.Scope, s.At, reset, track.At, clock))
                            track.Now.Since = s.At;
                    }
                    track.Clocks.Add((s.At, reset));
                    track.At = s.At;
                }
                if (w.Percent is { } used) track.Now.Used[w.Scope] = used;
                if (isEvent) Refer(own, track, w.Scope, s.At, reset);
            }
            if (s.Windows.Find(w => w.Scope == ClaudeQuotaScopes.FiveHour)?.Reset is not { } five || !own.FiveHour.Agrees(five)
                || !s.Windows.Exists(w => w.Reset is { } reset && ClaudeQuotaSignalReader.IsWeekly(w.Scope) && own.Weekly.Agrees(reset))) return;
            own.BesideWeek = five;
            if (own.FiveHour.Applied is { } short5) short5.Quick = false;
            if (own.Weekly.Applied is { } week) week.Quick = false;
        }

        /// <summary>
        /// The windows of one answer belong to one account, and the weekly reset is assigned to the account. A
        /// five-hour window starts whenever somebody begins to work, so it says whose answer this is only after
        /// it was seen beside the week (<paramref name="settled"/>).
        /// </summary>
        private bool IsOwn(Login own, Signal s, bool settled = true) => s.Windows.Any(w =>
            w.Reset is { } reset && own.Of(w.Scope) is { } track && track.Agrees(reset)
            && (track.Weekly || !settled || own.BesideWeek is { } known && track.Same(known, reset))
            && !Others(own, w.Scope).Any(t => t.Agrees(reset)));

        /// <summary>The whole answer could be that of another account: its reset times, and usage that it can have by now.</summary>
        private bool IsElsewhere(Login own, Signal s) =>
            _logins.Values.Any(other => other != own && Fits(own, other, s));

        private static bool Fits(Login own, Login other, Signal s)
        {
            var match = false;
            foreach (var w in s.Windows)
            {
                if (w.Reset is not { } reset || other.Of(w.Scope) is not { Clock: { } clock } track) continue;
                if (!track.Agrees(reset))
                {
                    // Its week, or its five-hour window that still runs, ends at another time.
                    if (track.Weekly || s.At < clock) return false;
                    continue;
                }
                // All accounts were reset at once: this schedule is as new there as it is here, so sharing it
                // says nothing. A schedule that the other one had while this one still went on is its own.
                if (track.Weekly && track.Clocks.Count > 1 && track.Clocks[^1].From > own.Weekly.At) return false;
                if ((clock - reset).Duration() <= Tolerance && w.Percent is { } percent
                    && track.Now.Used.TryGetValue(w.Scope, out var used))
                {
                    var growth = Math.Max(0, (s.At - track.At).TotalMinutes) * (track.Weekly ? 1 : 5);
                    if (percent < used - 1 || percent > used + 1 + growth) return false;
                }
                match |= !own.Of(w.Scope)!.Agrees(reset);
            }
            return match;
        }

        private IEnumerable<Track> Others(Login own, string scope) =>
            _logins.Values.Where(login => login != own).Select(login => login.Of(scope)!);

        /// <summary>One window of a reading against the resets that counted for its account at that time.</summary>
        public string Check(Signal s, SignalWindow w, string account, string org)
        {
            if (w.Reset is not { } reset) return ClaudeQuotaSignalReader.NoReference;
            var weekly = ClaudeQuotaSignalReader.IsWeekly(w.Scope);
            bool agrees = false, differs = false;
            var own = _series.GetValueOrDefault((account, org, w.Scope));
            for (var i = own?.Count - 1 ?? -1; i >= 0; i--)
            {
                var known = own![i];
                if (!known.Covers(s.At)) continue;
                if ((known.Reset - reset).Duration() <= Tolerance) return ClaudeQuotaSignalReader.MatchesAccountSeries;
                if (!weekly) differs |= ClaudeQuotaSignalReader.Incompatible(w.Scope, s.At, reset, known.At, known.Reset);
                else if ((known.At - s.At).Duration() > Horizon) continue;
                else if (ClaudeQuotaSignalReader.PhaseDistance(known.Reset, reset) <= Tolerance) agrees = true;
                else differs = true;
            }
            if (weekly) return differs && !agrees ? ClaudeQuotaSignalReader.WeeklyPhaseConflict : ClaudeQuotaSignalReader.NoReference;
            if (w.Scope != ClaudeQuotaScopes.FiveHour) return ClaudeQuotaSignalReader.NoReference;
            differs |= _series.Any(x => x.Key.Scope == w.Scope && (x.Key.Account != account || x.Key.Org != org)
                    && x.Value.Exists(r => (r.Reset - reset).Duration() <= Tolerance))
                // Two accounts may begin to work within the same three minutes. The default
                // directory is no channel of its own, so its week proves nothing.
                && !(s.Instance != "home" && HasOwnWeek(s, account, org));
            return differs ? ClaudeQuotaSignalReader.ConflictsWithOtherAccount : ClaudeQuotaSignalReader.NoReference;
        }

        /// <summary>The account's own events or files showed a window of this scope that ran at that time.</summary>
        public bool Runs(string account, string org, string scope, DateTimeOffset at) =>
            _series.GetValueOrDefault((account, org, scope))?.Exists(r => r.Covers(at) && r.At <= at && at < r.Reset) == true;

        /// <summary>The weekly reset of this answer is the one the account had at that time, and nobody else's.</summary>
        private bool HasOwnWeek(Signal s, string account, string org)
        {
            if (!_logins.TryGetValue((account, org), out var own) || own.Weekly.Clocks is not { Count: > 0 } clocks) return false;
            var then = clocks.FindLast(c => c.From <= s.At);
            if (then == default) then = clocks[0];
            return s.Windows.Any(w => w.Reset is { } reset && ClaudeQuotaSignalReader.IsWeekly(w.Scope)
                && own.Weekly.Same(then.Reset, reset)
                && !Others(own, w.Scope).Any(t => t.Clocks.Any(c => t.Same(c.Reset, reset))));
        }
    }
}
