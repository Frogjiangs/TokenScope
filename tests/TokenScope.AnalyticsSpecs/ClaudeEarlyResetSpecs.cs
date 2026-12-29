using TokenScope.Core.ClaudeCode;
using static ClaudeQuotaWorld;

/// <summary>
/// The provider may reset an account early and give it a new schedule. The
/// new readings have to become the current ones at once or with the next one,
/// while the readings of somebody else stay out as before.
/// </summary>
internal static class ClaudeEarlyResetSpecs
{
    private const string Week = ClaudeQuotaScopes.WeeklyAll, Five = ClaudeQuotaScopes.FiveHour;
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    // The week of A ends on Thursday 03:00 and that of B on Wednesday 17:00.
    private static readonly DateTimeOffset WeekA = new(2026, 12, 17, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WeekB = new(2026, 12, 16, 17, 0, 0, TimeSpan.Zero);

    private static Answer Weekly(double percent, DateTimeOffset reset, double scoped = 0) =>
        new(null, new(percent, reset), new(scoped, reset));

    /// <summary>B has only weekly windows, so nothing else in the answer can vouch for the new schedule.</summary>
    public static async Task NewScheduleCountsAtOnceAsync()
    {
        await using var world = await CreateAsync();
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        await world.FileAsync("t3:two", B, T0, Weekly(61.2, WeekB, 30));
        var old = await world.FileAsync("t3:two", B, T0.AddMinutes(3), Weekly(61.4, WeekB, 30));
        await world.ResolveAsync(T0.AddMinutes(3));
        Expect(world.Shown(B, Week) is { Percent: 61.4 }, "The reading before the reset is not shown.");

        var moved = T0.AddMinutes(20).AddDays(7);
        var first = await world.FileAsync("t3:two", B, T0.AddMinutes(21), Weekly(0, moved));
        await world.ResolveAsync(T0.AddMinutes(21));
        Expect(world.Counts(first, B) && world.Shown(B, Week) is { Percent: 0 } now && now.ResetsAt == moved,
            $"The first reading after an early reset is not the current one ({world.Refusal(first)}, {world.Check(first)}).");
        var next = await world.EventAsync("two", T0.AddMinutes(22), "seven_day", 1, moved);
        await world.ResolveAsync(T0.AddMinutes(22));
        Expect(world.Counts(next, B) && world.Counts(old, B), "The next event, or a reading from before the reset, was refused.");
        Expect(world.Waiting(B, Week) is null, "Nothing waits any more, but the page says so.");
    }

    /// <summary>The five-hour window starts again early. The week in the same answer is the account's own.</summary>
    public static async Task FiveHourResetIsVouchedForByTheWeekAsync()
    {
        await using var world = await CreateAsync();
        var window = T0.AddHours(3);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 71, window);
        await world.ResolveAsync(T0.AddMinutes(1));

        // Two events cannot say whose login the instance has by now; the page has to say that something waits.
        var again = T0.AddMinutes(10).AddHours(5);
        var first = await world.EventAsync("one", T0.AddMinutes(10), "five_hour", 1, again);
        await world.ResolveAsync(T0.AddMinutes(10));
        Expect(world.Shown(A, Five) is { Percent: 71 } && world.Refusal(first) == "phase_conflict", "One event without a proven login was believed.");
        Expect(world.Waiting(A, Five) is { } waiting && waiting.GetProperty("Percent").GetDouble() == 1
            && waiting.GetProperty("Reason").GetString() == "reset_unconfirmed"
            && waiting.GetProperty("Detail").GetString() is { Length: > 0 }, "The page keeps the old number and does not say why.");
        var file = await world.FileAsync("t3:one", A, T0.AddMinutes(11), new(new(1.4, again), new(40.2, WeekA)));
        await world.ResolveAsync(T0.AddMinutes(11));
        Expect(world.Counts(file, A) && world.Counts(first, A) && world.Shown(A, Five) is { Percent: 1.4 },
            $"The week in the same answer did not vouch for the new window ({world.Check(file)}).");
        Expect(world.Waiting(A, Five) is null && world.Check(first) == "reset_confirmed", "A confirmed reading still waits.");
    }

    /// <summary>Events alone: the second one confirms as soon as a file shows that the login is still the same.</summary>
    public static async Task TheNextEventConfirmsAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(61.2, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        var moved = T0.AddMinutes(20).AddDays(7);
        var first = await world.EventAsync("two", T0.AddMinutes(21), "seven_day", 0, moved);
        var second = await world.EventAsync("two", T0.AddMinutes(22), "seven_day", 1, moved);
        await world.ResolveAsync(T0.AddMinutes(22));
        Expect(!world.Counts(second, B), "Two events of an instance whose login is not known any more were believed.");
        // This file has no usage of the week: it only names the login.
        await world.FileAsync("t3:two", B, T0.AddMinutes(23), new(null, null));
        await world.ResolveAsync(T0.AddMinutes(23));
        Expect(world.Counts(first, B) && world.Counts(second, B) && world.Shown(B, Week) is { Percent: 1 },
            "Two agreeing events with a proven login did not confirm the reset.");
    }

    /// <summary>
    /// The computer was off during the reset, so usage is not near zero any more. The new week began after the last
    /// reading of the old one and less of it is used: the next reading decides.
    /// </summary>
    public static async Task ResetSeenLateAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(61.2, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        var moved = T0.AddHours(5).AddDays(7);
        var at = T0.AddHours(20);
        var first = await world.FileAsync("t3:two", B, at, Weekly(22, moved));
        await world.ResolveAsync(at);
        Expect(world.Shown(B, Week) is { Percent: 61.2, ReadPercent: 61 } && world.Waiting(B, Week) is { } waiting
            && waiting.GetProperty("Reason").GetString() == "reset_unconfirmed", "One reading far from zero was believed, or nothing says that it waits.");
        var second = await world.FileAsync("t3:two", B, at.AddMinutes(3), Weekly(22.3, moved));
        await world.ResolveAsync(at.AddMinutes(3));
        Expect(world.Counts(first, B) && world.Counts(second, B) && world.Shown(B, Week) is { Percent: 22.3 },
            $"The next reading did not confirm a reset that was seen late ({world.Check(second)}).");
    }

    /// <summary>A new schedule and more usage than before: nothing says that a period began. Readings have to agree for ten minutes.</summary>
    public static async Task ScheduleWithoutADropAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(11.2, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 11, WeekB);
        var moved = T0.AddDays(4);
        var at = T0.AddHours(20);
        var keys = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            keys.Add(await world.FileAsync("t3:two", B, at.AddMinutes(3 * i), Weekly(22 + i * 0.3, moved)));
            await world.ResolveAsync(at.AddMinutes(3 * i));
            if (i == 1)
                Expect(world.Shown(B, Week) is { Percent: 11.2, ReadPercent: 11 } && world.Waiting(B, Week) is { } waiting
                    && waiting.GetProperty("Reason").GetString() == "reset_unexplained" && waiting.GetProperty("Count").GetInt32() == 2,
                    "Two readings without a drop were believed, or the page does not say what waits.");
        }
        Expect(keys.All(key => world.Counts(key, B)) && world.Shown(B, Week) is { Percent: 23.2 },
            $"Readings that agreed for twelve minutes are still refused ({world.Check(keys[^1])}).");
    }

    /// <summary>What the guard is for: usage of another account under this name, in a file or in an event.</summary>
    public static async Task SomebodyElsesReadingsStayOutAsync()
    {
        await using var world = await CreateAsync();
        var window = T0.AddHours(3);
        var hers = T0.AddMinutes(-30).AddHours(5);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 70, window);
        await world.EventAsync("one", T0.AddMinutes(1.5), "seven_day", 40, WeekA);
        await world.FileAsync("t3:two", B, T0, new(new(2, hers), new(3, WeekB)));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 3, WeekB);
        await world.EventAsync("two", T0.AddMinutes(1), "five_hour", 2, hers);
        var foreign = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            var at = T0.AddMinutes(3 + 2 * i);
            foreign.Add(i % 3 == 0 ? await world.EventAsync("one", at, "five_hour", 2 + i / 6, hers)
                : i % 3 == 1 ? await world.EventAsync("one", at, "seven_day", 3 + i / 6, WeekB)
                : await world.FileAsync("t3:one", A, at, new(new(2 + i / 6, hers), new(3 + i / 6, WeekB))));
            await world.ResolveAsync(at);
            Expect(foreign.All(key => !world.Counts(key, A)) && world.Shown(A, Five) is { Percent: 70 } && world.Shown(A, Week) is { Percent: 40 },
                $"Usage of B was shown for A after {i + 1} readings.");
        }
        Expect(world.Waiting(A, Week) is { } waiting && waiting.GetProperty("Reason").GetString() == "conflicts_with_other_account",
            "The page does not say that the newer readings look like another account.");
        var home = await world.FileAsync("home", A, T0.AddMinutes(30), new(new(3, hers), new(41, WeekA)));
        var own = await world.EventAsync("one", T0.AddMinutes(31), "five_hour", 72, window);
        await world.ResolveAsync(T0.AddMinutes(31));
        Expect(!world.Counts(home, A) && world.Counts(own, A) && world.Shown(A, Five) is { Percent: 72 },
            "The default directory became a source of its own, or the account's own event was refused.");
    }

    /// <summary>A login that nobody knows shows up between the account's own readings.</summary>
    public static async Task UnknownLoginBetweenOwnReadingsAsync()
    {
        await using var world = await CreateAsync();
        var unknown = T0.AddDays(5);
        await world.FileAsync("t3:two", B, T0, Weekly(61, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        var foreign = new List<string>();
        var own = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var at = T0.AddMinutes(4 + 4 * i);
            foreign.Add(await world.FileAsync("t3:two", B, at, Weekly(17 + i * 0.1, unknown)));
            own.Add(await world.FileAsync("t3:two", B, at.AddMinutes(2), Weekly(61 + i * 0.1, WeekB)));
            await world.ResolveAsync(at.AddMinutes(2));
        }
        Expect(!foreign.Any(key => world.Counts(key, B)) && own.All(key => world.Counts(key, B)),
            "Readings between which the account's own clock goes on became the account's.");
    }

    /// <summary>An answer has one owner. A five-hour window that began just now, beside a week that is not this account's, is no reset.</summary>
    public static async Task AnAnswerHasOneOwnerAsync()
    {
        await using var world = await CreateAsync();
        var window = T0.AddHours(3);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 70, window);
        await world.EventAsync("one", T0.AddMinutes(1.5), "seven_day", 40, WeekA);
        // Everything is near zero in one string and only the five-hour window in the other. Neither week began just now.
        foreach (var (week, at) in new[] { (30.0, 5), (0.4, 20) })
        {
            for (var i = 0; i < 3; i++)
            {
                var now = T0.AddMinutes(at + 3 * i);
                var foreign = await world.FileAsync("t3:one", A, now, new(new(2 + i, T0.AddMinutes(at).AddHours(5)), new(week, T0.AddDays(5).AddHours(at))));
                await world.ResolveAsync(now);
                Expect(!world.Counts(foreign, A) && world.Shown(A, Five) is { Percent: 70 } && world.Shown(A, Week) is { Percent: 40 },
                    $"Half of somebody's answer became a reset of this account after {i + 1} readings.");
                Expect(world.Waiting(A, Five) is { } waiting && waiting.GetProperty("Reason").GetString() == "reset_unexplained",
                    "The page does not say that the new reset time does not look like a reset.");
            }
            await world.FileAsync("t3:one", A, T0.AddMinutes(at + 9), new(new(70, window), new(40, WeekA)));
        }
    }

    /// <summary>
    /// A file shows whose five-hour window it is: that of somebody with another week. Events that show only this
    /// window look like a reset of the account, but they are the same person's, whether they come after the file or before.
    /// </summary>
    public static async Task ADoubtGoesForTheWholeAnswerAsync()
    {
        foreach (var file in new[] { 0, 3 })
        {
            await using var world = await CreateAsync();
            var window = T0.AddHours(3);
            await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
            await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 70, window);
            await world.EventAsync("one", T0.AddMinutes(1.5), "seven_day", 40, WeekA);
            var (begun, week) = (T0.AddMinutes(10).AddHours(5), T0.AddDays(5));
            var foreign = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                var at = T0.AddMinutes(11 + i);
                foreign.Add(i == file ? await world.FileAsync("t3:one", A, at, new(new(30 + i, begun), new(33, week)))
                    : i == 4 ? await world.EventAsync("one", at, "seven_day", 33, week)
                    : await world.EventAsync("one", at, "five_hour", 30 + i, begun));
                await world.ResolveAsync(at);
                Expect(!foreign.Any(key => world.Counts(key, A)) && world.Shown(A, Five) is { Percent: 70 } && world.Shown(A, Week) is { Percent: 40 },
                    $"A five-hour window of somebody with another week became this account's after {i + 1} readings (file {file}).");
            }
            var own = await world.FileAsync("t3:one", A, T0.AddMinutes(17), new(new(71, window), new(40.2, WeekA)));
            await world.ResolveAsync(T0.AddMinutes(17));
            Expect(world.Counts(own, A) && world.Shown(A, Five) is { Percent: 71 } && world.Shown(A, Week) is { Percent: 40.2 },
                $"The account's own file was refused afterwards ({world.Check(own)}).");
        }
    }

    /// <summary>Everything is reset while the five-hour window was fresh anyway: more of it can be used now than before.</summary>
    public static async Task FreshFiveHourWindowBeforeTheResetAsync()
    {
        await using var world = await CreateAsync();
        var window = T0.AddMinutes(-10).AddHours(5);
        await world.FileAsync("t3:one", A, T0, new(new(0.5, window), new(60, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 0, window);
        await world.EventAsync("one", T0.AddMinutes(1.5), "seven_day", 60, WeekA);
        var moved = T0.AddMinutes(10).AddDays(7);
        var first = await world.FileAsync("t3:one", A, T0.AddMinutes(14), new(new(1.2, T0.AddMinutes(10).AddHours(5)), new(0.2, moved)));
        await world.ResolveAsync(T0.AddMinutes(14));
        Expect(world.Counts(first, A) && world.Shown(A, Five) is { Percent: 1.2 } && world.Shown(A, Week) is { Percent: 0.2 },
            $"A reset of both windows waits because the shorter one was fresh before ({world.Check(first)}).");
    }

    /// <summary>A wrong guess ends as soon as the clock before it goes on, and its readings leave again.</summary>
    public static async Task WrongResetIsWithdrawnAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(61, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        // The first use of a subscription that nobody knows yet looks exactly like a reset.
        var unknown = T0.AddMinutes(4).AddDays(7);
        var foreign = await world.FileAsync("t3:two", B, T0.AddMinutes(5), Weekly(0.4, unknown));
        await world.ResolveAsync(T0.AddMinutes(5));
        var guessed = world.Counts(foreign, B);
        var own = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            own.Add(await world.FileAsync("t3:two", B, T0.AddMinutes(8 + 3 * i), Weekly(61.5 + i, WeekB)));
            await world.ResolveAsync(T0.AddMinutes(8 + 3 * i));
        }
        Expect(guessed && own.All(key => world.Counts(key, B)) && !world.Counts(foreign, B) && world.Shown(B, Week) is { Percent: 63.5 },
            $"The account's own clock went on, but the reading of somebody else still counts as its reset (guessed: {guessed}).");
        var again = await world.FileAsync("t3:two", B, T0.AddMinutes(20), Weekly(0.5, unknown));
        var more = await world.FileAsync("t3:two", B, T0.AddMinutes(23), Weekly(0.6, unknown));
        await world.ResolveAsync(T0.AddMinutes(23));
        Expect(!world.Counts(again, B) && !world.Counts(more, B), "The clock that was wrong once was believed as quickly as before.");
    }

    /// <summary>
    /// Somebody else's readings take turns with those of the account. The first one looks like a reset; the second
    /// return of the account's own clock ends that for good, although the other one goes on as well.
    /// </summary>
    public static async Task TwoOwnersTakeTurnsAsync()
    {
        foreach (var five in new[] { false, true })
        {
            await using var world = await CreateAsync();
            var login = five ? A : B;
            var week = five ? WeekA : WeekB;
            Answer Own(double used) => new(five ? new(70, T0.AddHours(3)) : null, new(used, week));
            Answer Else(double used) => new(five ? new(used, T0.AddHours(5)) : null, new(used, T0.AddMinutes(6).AddDays(7)));
            await world.FileAsync("t3:" + login.Instance, login, T0, Own(40));
            await world.EventAsync(login.Instance, T0.AddMinutes(3), "seven_day", 40, week);
            var foreign = new List<string>();
            for (var i = 0; i < 8; i++)
            {
                foreign.Add(await world.FileAsync("t3:" + login.Instance, login, T0.AddMinutes(7 + 4.6 * i), Else(.4 + i * .1)));
                await world.ResolveAsync(T0.AddMinutes(7 + 4.6 * i));
                Expect(i < 2 || world.Shown(login, Week) is { Percent: >= 40 }, $"Somebody else's usage is shown again after {i} returns of the account's own clock.");
                var own = await world.FileAsync("t3:" + login.Instance, login, T0.AddMinutes(9.3 + 4.6 * i), Own(41 + i));
                await world.ResolveAsync(T0.AddMinutes(9.3 + 4.6 * i));
                Expect(i == 0 || world.Counts(own, login) && world.Shown(login, Week)?.Percent == 41 + i && !foreign.Any(key => world.Counts(key, login)),
                    $"The account's own clock came back {i + 1} times and is still refused ({world.Check(own)}).");
            }
        }
    }

    /// <summary>The week in a file says whose it is, so one file with the old five-hour window ends a wrong guess about that window.</summary>
    public static async Task OneOwnFileEndsAWrongGuessAsync()
    {
        await using var world = await CreateAsync();
        var window = T0.AddHours(3);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 70, window);
        await world.EventAsync("one", T0.AddMinutes(1.5), "seven_day", 40, WeekA);
        var guess = T0.AddMinutes(10).AddHours(5);
        var foreign = await world.EventAsync("one", T0.AddMinutes(11), "five_hour", 1, guess);
        await world.EventAsync("one", T0.AddMinutes(12), "five_hour", 2, guess);
        // This file only names the login, which proves whose instance it is and not whose window.
        await world.FileAsync("t3:one", A, T0.AddMinutes(13), new(null, null));
        await world.ResolveAsync(T0.AddMinutes(13));
        var guessed = world.Counts(foreign, A);
        var own = await world.FileAsync("t3:one", A, T0.AddMinutes(16), new(new(71, window), new(40.1, WeekA)));
        await world.ResolveAsync(T0.AddMinutes(16));
        Expect(guessed && world.Counts(own, A) && !world.Counts(foreign, A) && world.Shown(A, Five) is { Percent: 71 },
            $"The account's own file did not end the wrong guess (guessed: {guessed}).");
    }

    /// <summary>All accounts are reset together, so both have the same new schedule. The other one may work on or do nothing.</summary>
    public static async Task TwoAccountsWithTheSameNewScheduleAsync()
    {
        foreach (var pace in new[] { 4, 0 })
        {
            await using var world = await CreateAsync();
            foreach (var (login, week) in new[] { (A, WeekA), (B, WeekB) })
            {
                await world.FileAsync("t3:" + login.Instance, login, T0, Weekly(50, week));
                await world.EventAsync(login.Instance, T0.AddMinutes(1), "seven_day", 50, week);
            }
            var moved = T0.AddMinutes(30).AddDays(7);
            for (var i = 0; i < 6; i++)
            {
                await world.FileAsync("t3:two", B, T0.AddMinutes(31 + 4 * i), Weekly(pace * i, moved.AddSeconds(40)));
                await world.EventAsync("two", T0.AddMinutes(32 + 4 * i), "seven_day", pace * i, moved.AddSeconds(40));
            }
            for (var i = 0; i < 3; i++)
            {
                var key = await world.FileAsync("t3:one", A, T0.AddMinutes(55 + 2 * i), Weekly(1 + i * 0.2, moved));
                await world.ResolveAsync(T0.AddMinutes(55 + 2 * i));
                Expect(world.Counts(key, A) && world.Shown(A, Week) is { } shown && shown.Percent == 1 + i * 0.2 && shown.ResetsAt == moved,
                    $"An account was refused its own schedule because another one has the same ({world.Check(key)}, pace {pace}).");
            }
            Expect(world.Shown(B, Week)?.Percent == 5 * pace, "The other account lost its reading.");
        }
    }

    /// <summary>One account is reset and the other goes on. What shows up there of the first one is not a reset of the other.</summary>
    public static async Task ResetOfAnotherAccountAsync()
    {
        await using var world = await CreateAsync();
        foreach (var (login, week) in new[] { (A, WeekA), (B, WeekB) })
        {
            await world.FileAsync("t3:" + login.Instance, login, T0, Weekly(50, week));
            await world.EventAsync(login.Instance, T0.AddMinutes(1), "seven_day", 50, week);
        }
        var moved = T0.AddMinutes(20).AddDays(7);
        await world.FileAsync("t3:two", B, T0.AddMinutes(21), Weekly(0, moved));
        await world.FileAsync("t3:one", A, T0.AddMinutes(30), Weekly(50.4, WeekA));
        await world.EventAsync("two", T0.AddMinutes(31), "seven_day", 1, moved);
        for (var i = 0; i < 6; i++)
        {
            var at = T0.AddMinutes(33 + 3 * i);
            var foreign = await world.FileAsync("t3:one", A, at, Weekly(1.2 + i * 0.1, moved));
            await world.ResolveAsync(at);
            Expect(!world.Counts(foreign, A) && world.Shown(A, Week) is { Percent: 50.4 } && world.Check(foreign) == "conflicts_with_other_account",
                $"The reset of B was taken for one of A after {i + 1} readings ({world.Check(foreign)}).");
        }
    }

    /// <summary>Both began to work within three minutes. The week in the file says whose window it is.</summary>
    public static async Task TwoAccountsBeginTogetherAsync()
    {
        await using var world = await CreateAsync();
        var mine = T0.AddHours(5);
        await world.FileAsync("t3:one", A, T0.AddHours(-9), new(new(20, T0.AddHours(-6)), new(40, WeekA)));
        await world.FileAsync("t3:two", B, T0.AddHours(-9), new(new(20, T0.AddHours(-6)), new(40, WeekB)));
        var file = await world.FileAsync("t3:one", A, T0.AddMinutes(1), new(new(1, mine), new(40, WeekA)));
        await world.EventAsync("two", T0.AddMinutes(2), "five_hour", 1, mine.AddSeconds(70));
        await world.ResolveAsync(T0.AddMinutes(2));
        Expect(world.Counts(file, A) && world.Shown(A, Five) is { Percent: 1 }, "A window was refused because another account began at the same time.");
        var home = await world.FileAsync("home", B, T0.AddMinutes(3), new(new(1, mine), new(41, WeekB)));
        await world.ResolveAsync(T0.AddMinutes(3));
        Expect(world.Refusal(home) is null || !world.Counts(home, A), "The default directory was given to the wrong account.");
    }

    /// <summary>A log that is read late brings readings from before the reset, and one server is slow for a minute.</summary>
    public static async Task OldReadingsDoNotReturnAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(61, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        var moved = T0.AddMinutes(20).AddDays(7);
        var fresh = await world.FileAsync("t3:two", B, T0.AddMinutes(20.5), Weekly(0, moved));
        var slow = await world.EventAsync("two", T0.AddMinutes(21), "seven_day", 61, WeekB);
        await world.ResolveAsync(T0.AddMinutes(21));
        Expect(world.Counts(fresh, B) && !world.Counts(slow, B) && world.Shown(B, Week) is { Percent: 0 },
            "An answer from before the reset replaced the one after it.");
        Expect(world.Waiting(B, Week) is null, "The page announces an old answer as news.");
        var late = await world.EventAsync("two", T0.AddMinutes(12), "seven_day", 61, WeekB);
        await world.ResolveAsync(T0.AddMinutes(30));
        Expect(world.Counts(late, B) && world.Shown(B, Week) is { Percent: 0 }, "An old line that was read late was lost, or took over.");
    }

    /// <summary>The login of a directory changes. Until a file names the new one, its events must not reset the old one.</summary>
    public static async Task EventsAfterALoginChangeAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(61, WeekB));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        var unknown = T0.AddDays(6);
        var keys = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            keys.Add(await world.EventAsync("two", T0.AddMinutes(10 + 2 * i), "seven_day", 1, unknown));
            await world.ResolveAsync(T0.AddMinutes(10 + 2 * i));
            Expect(!keys.Any(key => world.Counts(key, B)) && world.Shown(B, Week) is { Percent: 61 },
                "Events after a change of login reset the login before it.");
        }
        await world.FileAsync("t3:two", A, T0.AddMinutes(30), Weekly(1.2, unknown));
        await world.ResolveAsync(T0.AddMinutes(30));
        Expect(keys.All(key => world.Refusal(key) == "unlinked_instance") && world.Shown(A, Week) is { Percent: 1.2 },
            "The gap before the new login was named is not a gap.");
    }

    /// <summary>
    /// Only files have shown the week of an account so far. They name their login and an event does not: one that
    /// contradicts them waits like any other. It used to be believed at once, and then refused the account's own files.
    /// </summary>
    public static async Task AnEventHasToFitTheFilesAsync()
    {
        await using var world = await CreateAsync();
        var window = T0.AddHours(3);
        await world.FileAsync("t3:one", A, T0, new(new(70, window), new(40, WeekA)));
        await world.EventAsync("one", T0.AddMinutes(1), "five_hour", 70, window);
        await world.FileAsync("t3:two", B, T0, Weekly(61, WeekB));
        var foreign = new List<string>();
        for (var i = 1; i <= 4; i++)
        {
            foreign.Add(await world.EventAsync("one", T0.AddMinutes(3 * i), "seven_day", i > 2 ? 61 : 76, i > 2 ? WeekB : T0.AddDays(5)));
            await world.ResolveAsync(T0.AddMinutes(3 * i));
            Expect(world.Shown(A, Week) is { } week && week.Percent == 40 + i - 1 && world.Waiting(A, Week) is not null,
                $"A weekly event of somebody else replaced what the files of this account say, or nothing names it ({world.Check(foreign[^1])}).");
            var own = await world.FileAsync("t3:one", A, T0.AddMinutes(3 * i + 1), new(new(70 + i, window), new(40 + i, WeekA)));
            await world.ResolveAsync(T0.AddMinutes(3 * i + 1));
            Expect(world.Counts(own, A) && !foreign.Any(key => world.Counts(key, A)) && world.Shown(A, Five)?.Percent == 70 + i
                && world.Shown(A, Week)?.Percent == 40 + i, $"The account's own file was refused because of an event ({world.Check(own)}).");
        }
        // A reset still takes the next reading and no more.
        var moved = T0.AddMinutes(20).AddDays(7);
        var first = await world.EventAsync("two", T0.AddMinutes(21), "seven_day", 0, moved);
        await world.ResolveAsync(T0.AddMinutes(21));
        Expect(world.Shown(B, Week) is { Percent: 61 } && world.Waiting(B, Week) is { } waiting
            && waiting.GetProperty("Reason").GetString() == "reset_unconfirmed", "One event without a proven login was believed.");
        var second = await world.FileAsync("t3:two", B, T0.AddMinutes(23), Weekly(8, moved));
        await world.ResolveAsync(T0.AddMinutes(23));
        Expect(world.Counts(first, B) && world.Counts(second, B) && world.Shown(B, Week) is { Percent: 8 },
            $"The next reading did not confirm the reset ({world.Check(second)}).");
    }

    /// <summary>
    /// The rule before had refused these for good. The new verdict is added behind the old one and no reading is
    /// touched; a restart, and a database built again in another order, come to the same verdicts.
    /// </summary>
    public static async Task StoredReadingsRecoverAsync()
    {
        await using var world = await CreateAsync();
        await world.FileAsync("t3:two", B, T0, Weekly(61, WeekB, 12));
        await world.EventAsync("two", T0.AddMinutes(1), "seven_day", 61, WeekB);
        await world.ResolveAsync(T0.AddMinutes(1));
        var moved = T0.AddMinutes(20).AddDays(7);
        var refused = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            refused.Add(await world.EventAsync("two", T0.AddMinutes(21 + 3 * i), "seven_day", i, moved));
            refused.Add(await world.FileAsync("t3:two", B, T0.AddMinutes(22 + 3 * i), Weekly(i + 0.3, moved)));
        }
        const string Facts = """
            SELECT (SELECT group_concat(quote(observation_key)||quote(observed_at)||quote(account_hash)) FROM (SELECT * FROM cc_quota_observations ORDER BY observation_key))
                || (SELECT group_concat(quote(reading_key)||quote(used_percent)||quote(resets_at)) FROM (SELECT * FROM cc_quota_readings ORDER BY reading_key));
            """;
        var facts = await world.ScalarAsync(Facts);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={world.Database};Pooling=False"))
        {
            // What an older TokenScope had written about them.
            await connection.OpenAsync();
            foreach (var key in refused)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO claude_signal_decisions(event_key,basis,reason,series_check,rule_version,recorded_at)
                    VALUES ($key,'none','phase_conflict','weekly_phase_conflict','quota-signal-association-v2','2026-12-15T13:00:00.000Z');
                    INSERT INTO claude_observation_quarantine VALUES ($key,'phase_conflict','quota-signal-association-v2','2026-12-15T13:00:00.000Z');
                    """;
                command.Parameters.AddWithValue("$key", key);
                await command.ExecuteNonQueryAsync();
            }
        }
        await world.RestartAsync(T0.AddHours(2));
        Expect(refused.All(key => world.Counts(key, B)) && world.Shown(B, Week) is { Percent: 3.3 },
            $"Stored readings of the new schedule are still refused ({world.Check(refused[0])}).");
        Expect(await world.ScalarAsync(Facts) == facts, "A stored reading was changed.");
        Expect(await world.ScalarAsync("SELECT count(*) FROM claude_signal_decisions WHERE reason='phase_conflict';") == "8"
            && await world.ScalarAsync("SELECT count(*) FROM claude_signal_decisions WHERE reason IS NULL;") == "10",
            "The verdict before was rewritten, or the new one was not added behind it.");
        var verdicts = world.Verdicts();
        var rows = await world.ScalarAsync("SELECT count(*) FROM claude_signal_decisions;");
        await world.RestartAsync(T0.AddHours(3));
        Expect(Same(verdicts, world.Verdicts()) && await world.ScalarAsync("SELECT count(*) FROM claude_signal_decisions;") == rows,
            "A restart changed a verdict or wrote one again.");
        await world.RestartAsync(T0.AddHours(3), emptyDatabase: true);
        Expect(Same(verdicts, world.Verdicts()), "The verdicts depend on the order in which the sources were read.");
    }

    /// <summary>The file already followed the new schedule when the first weekly event of the account came.</summary>
    public static async Task FirstEventKeepsWhatWasTrueBeforeTheResetAsync()
    {
        await using var world = await CreateAsync();
        var before = await world.FileAsync("t3:one", A, T0, new(null, new(50, WeekA)));
        var moved = T0.AddHours(1).AddDays(7);
        await world.FileAsync("t3:one", A, T0.AddHours(1.1), new(null, new(1, moved)));
        await world.EventAsync("one", T0.AddHours(30), "seven_day", 40, moved);
        await world.ResolveAsync(T0.AddHours(30));
        Expect(world.Counts(before, A), "A reading from before the reset was refused because of the schedule after it.");
    }

    internal static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(x => b.GetValueOrDefault(x.Key) == x.Value);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
