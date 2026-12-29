using System.Text.Json;
using System.Net.Http.Json;
using TokenScope.Core.Analytics;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

if (args is ["--joint-json"] or ["--joint-json", _]) return JointJson.Run(args);
if (args is ["--openai-meter-rounds", var firstSeed, var seeds]) return OpenAiMeterRoundSpecs.Run(firstSeed, seeds);

if (args is ["--ag-hero-cal"])
{
    await AntigravityHeroCalibrationSpecs.RunAllAsync();
    Console.WriteLine("AG_HERO_CAL_SPECS=PASS");
    return 0;
}

if (args is ["--t3-native-archive-probe"])
{
    await T3CodeNativeEvidenceSpecs.ProbeArchiveAsync();
    return 0;
}

if (args is ["--t3-antigravity-probe"])
{
    var limits = await new TokenScope.Core.T3Code.T3CodeAnalyticsService().GetAntigravityLimitsAsync();
    Console.WriteLine(JsonSerializer.Serialize(limits, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    return 0;
}

if (args is ["--quota-joint-replay", var input, var asOf, var prefix, .. var clocks])
{
    await QuotaJointReplay.RunAsync(input, asOf, prefix, clocks.SingleOrDefault() ?? "verified");
    return 0;
}

if (args is ["--quota-v3-evidence", var root])
{
    QuotaForecastReplay.Run(root);
    return 0;
}

if (args is ["--quota-archive-probe", var generation, var directory, var phase])
{
    await QuotaCalibrationSpecs.ArchiveProbe(int.Parse(generation), directory, phase);
    return 0;
}

if (args is ["--quota-journal-replay", var replayDatabase, var instant, var destination])
{
    await QuotaForecastV2Specs.ReplayAsync(replayDatabase, instant, destination, journal: true);
    return 0;
}

if (args is ["--quota-v2-replay", var database, var utc, var output])
{
    await QuotaForecastV2Specs.ReplayAsync(database, utc, output);
    return 0;
}

if (args.Contains("--t3-native-live-probe", StringComparer.Ordinal))
{
    await T3CodeNativeEvidenceSpecs.ProbeLiveAsync();
    return 0;
}

if (args.Contains("--claude-quota-live-probe", StringComparer.Ordinal))
{
    var probeArgs = args.SkipWhile(argument => argument != "--claude-quota-live-probe").Skip(1).ToArray();
    await ClaudeQuotaSignalSpecs.ProbeLiveAsync(probeArgs.FirstOrDefault(), probeArgs.ElementAtOrDefault(1));
    return 0;
}

// The specs of the offers bring their own. No other one may depend on the day on which it runs.
OfficialOffers.Table = [];
var specs = new List<(string Name, Func<Task> Run)>
{
    ("joint quota preserves mixed quantizers, censoring and settlement brackets", JointEstimatorSpecs.Readings),
    ("joint quota recovers exact zero faces for uncertain concurrent prices", JointEstimatorSpecs.ZeroFaces),
    ("joint quota tests joint direction and strictly positive window scales", JointEstimatorSpecs.Windows),
    ("joint quota compares compressed and full projections", JointEstimatorSpecs.Compression),
    ("joint quota scales to ledger-sized uncertain streams", JointEstimatorSpecs.Scale),
    ("joint quota keeps combinations narrow and ratios scoped to compatible windows", JointEstimatorSpecs.Portfolios),
    ("joint quota compares two complete exposure systems for a level or relative change", JointEstimatorSpecs.Changes),
    ("joint quota simplex distinguishes degeneracy, infeasibility and rays", JointEstimatorSpecs.SimplexCases),
    ("T3 client view preserves historical models without native-ledger or account spill",
        T3CodeSpecs.ApiKeepsHistoricalModelsAndNativeLedgersAsync),
    ("T3 supplier scopes keep same-named models separate and preserve exact rolling boundaries",
        T3CodeSpecs.SupplierScopesConserveUsageAsync),
    ("T3 Antigravity route authenticates and reads configured windows without the turn database",
        T3AntigravitySpecs.RouteAsync),
    ("T3 Antigravity distinguishes zero, missing, invalid, stale and expired readings",
        T3AntigravitySpecs.WindowsAsync),
    ("T3 Antigravity keeps last-known values scoped to a continuous root and instance",
        T3AntigravitySpecs.IsolationAsync),
    ("T3 Antigravity transcript ledger cold-file tiering keeps full and hot rounds equivalent",
        AntigravityLedgerTieringSpecs.RunAsync),
    ("Google r46 P4: Antigravity transcript ledger incremental tail-read and streaming decode avoid LOH spikes",
        GoogleP4AndNoHideSpecs.TranscriptIncrementalTailAndStreamingAsync),
    ("Google r46 B3: Antigravity observation store keeps verified Gemini group mapping across failures and restarts",
        GoogleP4AndNoHideSpecs.ProbeFailureAndSkewKeepGeminiGroupMappingAsync),
    ("Google r46 B4: Antigravity limits honor clock skew tolerance and preserve non-5h/7d windows",
        GoogleP4AndNoHideSpecs.ClockToleranceAndNonStandardWindowsPreserveValuesAsync),
    ("Google r46 #13: Antigravity overview merges renamed weekly and session pools while preserving retired pools",
        GoogleP4AndNoHideSpecs.RenamedWeeklyAndSessionPoolsMergeWithoutDroppingRetiredPoolsAsync),
    ("Google r46 fix2 #1: P0 valid long JSON with whitespace between property name and colon does not hang",
        GoogleP4AndNoHideSpecs.P0LongJsonWhitespaceBetweenPropertyAndColonDoesNotHangAsync),
    ("Google r46 fix2 #2: mid-file rewrite followed by growth never reuses stale cached transcript counts",
        GoogleP4AndNoHideSpecs.MidFileRewriteFollowedByGrowthNeverReusesStaleCountsAsync),
    ("Google r46 fix2 #3: upgrading an r45 observation DB keeps same-name different-duration windows separate",
        GoogleP4AndNoHideSpecs.LegacyR45DatabaseUpgradeSeparatesSameNameDifferentDurationsAsync),
    ("Google r46 fix2 #4: stale or mixed evidence never pollutes Gemini mapping or merged history",
        GoogleP4AndNoHideSpecs.StaleOrMixedEvidenceNeverPollutesGeminiMappingOrMergedHistoryAsync),
    ("Google r46 fix2 #5: multibyte long lines and short-vs-long token gates match r45 behavior",
        GoogleP4AndNoHideSpecs.MultibyteLongLinesAndShortLongTokenGateMatchR45Async),
    ("Google r46 fix2 #6: skewed future readings survive cards, QuickLook and subsequent failures",
        GoogleP4AndNoHideSpecs.SkewedFutureReadingsSurviveCardsQuickLookAndSubsequentFailureAsync),
    ("Google r46 fix2 #7: signed-out, disabled, mismatched or re-added instances never regenerate old Gemini cards",
        GoogleP4AndNoHideSpecs.InvalidatedOrReaddedInstanceDoesNotRegenerateOldGeminiCardAsync),
    ("Google r46 fix3 #7b: revoked instance never revives on unchanged cache, same-timestamp, earlier-timestamp or stale hot book",
        GoogleP4AndNoHideSpecs.RevokedInstanceUnchangedCacheSameTimestampOutOfOrderAndHotBookIsolationAsync),
    ("active-file incremental backfill preserves append-only ledger and monotonic fence",
        ActiveBackfillSpecs.RunAsync),
    ("Claude Scheme B side-by-side native pools, unified resolver and 5-component write evidence",
        ClaudeSchemeBSpecs.RunAsync),
    ("Claude scheme-b usage starts from its two days and P1 read-only connections set mmap_size",
        ClaudeSchemeBReadSpecs.RunAsync),
    ("T3 Antigravity append-only observations",
        AntigravityObservationSpecs.RunAsync),
    ("Claude ledger tracks message changes across independent quota writes", ClaudeLedgerReuseSpecs.RunAsync),
    ("Claude periods of all accounts add up to the overview", ClaudePeriodSpecs.AccountsAddUpToTheOverviewAsync),
    ("Claude periods: logs that were not read make the last two days partial everywhere", ClaudePeriodSpecs.UnreadLogsMakeTheLastTwoDaysPartialEverywhereAsync),
    ("Claude overview book equals a read from the start through random histories", ClaudeOverviewBookSpecs.RandomHistoriesAsync),
    ("Claude overview book pays for one response when one is new", ClaudeOverviewBookSpecs.OneResponseCostsOneResponseAsync),
    ("Claude overview book leaves a line that was stored twice with its first response", ClaudeOverviewBookSpecs.RepeatedLineKeepsItsFirstResponseAsync),
    ("Claude overview book finds a line that T3 names again", ClaudeOverviewBookSpecs.NamedLineIsFoundAgainAsync),
    ("Claude overview book leaves the writer alone", ClaudeOverviewBookSpecs.WriterIsLeftAloneAsync),
    ("Claude overview book reads an unprovable ledger in full", ClaudeOverviewBookSpecs.UnprovableLedgerIsReadInFullAsync),
    ("Claude page ledger answers like all rows through random histories", ClaudePageBookSpecs.RandomHistoriesAsync),
    ("Claude page ledger pays for one response when one is new", ClaudePageBookSpecs.OneResponseCostsOneResponseAsync),
    ("Claude page ledger leaves the writer alone", ClaudePageBookSpecs.WriterIsLeftAloneAsync),
    ("Claude page ledger reads an unprovable ledger in full", ClaudePageBookSpecs.UnprovableLedgerIsReadInFullAsync),
    ("Claude page review: the same as r39h over transcripts", ClaudePageReviewSpecs.SameAsTheDailyVersionAsync),
    ("Claude page review: answers while it is written", ClaudePageReviewSpecs.WhileItIsWrittenAsync),
    ("Claude page review: where it cannot follow", ClaudePageReviewSpecs.WhereItCannotFollowAsync),
    ("Claude page review: a real ledger that grows", ClaudePageReviewSpecs.RealLedgerAsync),
    ("Claude page review: a ledger that begins with nothing", ClaudePageReviewSpecs.FromNothingAsync),
    ("Claude page review: the daily version goes on", ClaudePageRollbackSpecs.TheDailyVersionGoesOnAsync),
    ("usage ends read from a small window equal those of the whole history", UsageEndsSpecs.EndsEqualWholeHistoryAsync),
    ("Claude usage of the last day equals all evidence through random histories", ClaudeRecordedUsageSpecs.RandomHistoriesAsync),
    ("Claude usage of the last day pays for one response when one is new", ClaudeRecordedUsageSpecs.OneResponseCostsOneResponseAsync),
    ("Claude usage of the last day leaves unreadable evidence to the original", ClaudeRecordedUsageSpecs.UnreadableEvidenceIsLeftToTheOriginalAsync),
    ("Claude usage of the last day follows what the application stores", ClaudeRecordedUsageSpecs.AsTheApplicationStoresItAsync),
    ("Claude usage through days keeps the plans when a directory turns up later", ClaudeUsageDaysSpecs.DirectoryThatTurnsUpLaterAsync),
    ("Claude usage through days is not changed by an old directory added to T3", ClaudeUsageDaysSpecs.OldDirectoryIsAddedToT3Async),
    ("Claude usage through days reads what is uncertain in full", ClaudeUsageDaysSpecs.UncertainIsReadInFullAsync),
    ("Claude usage through days equals all evidence", ClaudeUsageDaysSpecs.RandomDaysAsync),
    ("aged Claude figures answer the glance that finds them and are replaced in the background",
        HeroKeptFiguresSpecs.AgedRatesAnswerAtOnceAsync),
    ("an answer that contains an aged Claude figure says that its successor is on the way",
        HeroKeptFiguresSpecs.AgedAnswerSaysSoAsync),
    ("the first glance after a start is answered with the Claude figures of the last run",
        HeroKeptFiguresSpecs.SavedFiguresAnswerTheFirstGlanceAsync),
    ("Claude figures of the last visit are renewed every quarter of an hour while nobody looks, for a day",
        HeroKeptFiguresSpecs.RenewedWhileNobodyLooksAsync),
    ("a Claude figure round is worked out again when its account has a new settled reading",
        HeroKeptFiguresSpecs.CalibrationFollowsReadingsAsync),
    ("official offer: the table says when, in every clock", OfficialOfferSpecs.TimesAsync),
    ("official offer: the second before and after each edge", OfficialOfferSpecs.TheSecondBeforeAndAfterAsync),
    ("official offer: a round and a step across an edge", OfficialOfferSpecs.ARoundAcrossTheEdgeAsync),
    ("official offer: a meter that changes later than announced", OfficialOfferSpecs.ALateEdgeAsync),
    ("official offer: only for an account whose meter or plan shows it", OfficialOfferSpecs.OnlyWhereTheMeterShowsItAsync),
    ("official offer: a limit first seen during it", OfficialOfferSpecs.ALimitFirstSeenDuringItAsync),
    ("official offer: a plan taken after the end", OfficialOfferSpecs.APlanTakenAfterwardsAsync),
    ("official offer: one right after another", OfficialOfferSpecs.OneOfferAfterAnotherAsync),
    ("official offer: a kept figure changes at the edge without being read again", OfficialOfferSpecs.KeptFiguresChangeAtTheEdgeAsync),
    ("official offer: a kept figure is asked again after a beginning that only the meter shows", OfficialOfferSpecs.AKeptFigureIsAskedAgainAfterTheBeginningAsync),
    ("official offer: a listed plan holds whatever is missing here", OfficialOfferSpecs.AListedPlanHoldsWhateverIsMissingAsync),
    ("official offer: what is missing days later moves no other model", OfficialOfferSpecs.WhatIsMissingLaterAsync),
    ("official offer: what is stored late gives the same answer as a new start", OfficialOfferSpecs.WhatIsStoredLateAsync),
    ("official offer: a saved answer from before an edge does not come first", OfficialOfferSpecs.ASavedAnswerFromBeforeTheEdgeAsync),
    ("official offer: OpenAI and Google need one more row", OfficialOfferSpecs.OtherSuppliersAsync),
    ("use after the last reading: Claude, by account, model and price", SinceReadingSpecs.ClaudeAsync),
    ("use after the last reading: Claude with a round that was saved with an earlier one", SinceReadingSpecs.ClaudeSavedAsync),
    ("use after the last reading: Claude while an offer runs, begins or ends", SinceReadingSpecs.ClaudeOfferAsync),
    ("use after the last reading: hours of it are read once and no call is lost", SinceReadingSpecs.LongAgoAsync),
    ("use after the last reading: Google", SinceReadingSpecs.GoogleAsync),
    ("Claude token price: accounts stay apart", ClaudeTokenPriceSpecs.AccountsStayApartAsync),
    ("Claude token price: a new way of working takes over within a day", ClaudeTokenPriceSpecs.NewUseTakesOverWithinADayAsync),
    ("Claude token price: the first call after three weeks does not decide alone", ClaudeTokenPriceSpecs.FirstCallAfterAPauseAsync),
    ("Claude token price: Fast has its own", ClaudeTokenPriceSpecs.FastHasItsOwnPriceAsync),
    ("Claude token price: what a model lacks to a hundred calls is its account's mix", ClaudeTokenPriceSpecs.FewCallsAreFilledUpAsync),
    ("Claude token price: weeks of messages are read once a day, not at every renewal", ClaudeTokenPriceSpecs.OlderMessagesAreReadOnceADayAsync),
    ("Claude token price: what is stored late counts at the next renewal", ClaudeTokenPriceSpecs.StoredLateCountsSoonAsync),
    ("Claude token price: a restart does not change it", ClaudeTokenPriceSpecs.RestartChangesNothingAsync),
    ("overview bootstrap dedup, timezone boundaries and monotonic prewarm",
        OverviewBootstrapSpecs.RunAsync),
    ("a program that takes the place of an earlier one goes on under its address and key", KeptAddressSpecs.RestartAsync),
    ("an address that another program has taken is given up together with its key", KeptAddressSpecs.TakenAsync),
    ("an address that Windows has set aside does not keep the service from starting", KeptAddressSpecs.SetAsideAsync),
    ("only an address and a key of this program are taken over", KeptAddressSpecs.ForeignAsync),
    ("token flow: the overview has the gaps of the OpenAI page and shows them as no zero", FlowGridSpecs.GapsAsOnTheOpenAiPageAsync),
    ("token flow: finished points stand still for every provider and range", FlowGridSpecs.FinishedPointsStandStillAsync),
    ("overview projection keeps its days equal to one from the start through random histories", OverviewProjectionSpecs.RandomHistoriesAsync),
    ("overview projection DeepSeek slices follow the current inputs and clock", OverviewProjectionSpecs.DeepSeekSlicesAsync),
    ("overview projection DeepSeek skips unrelated turns", OverviewProjectionSpecs.DeepSeekCostAsync),
    ("overview projection charges a new response the same on a month and on a year", OverviewProjectionSpecs.CostFollowsTheNewRowAsync),
    ("overview projection follows plain arrays that keep their rows", OverviewProjectionSpecs.PlainArraysAreFollowedAsync),
    ("page files are kept by browsers under addresses of their own build", PageFilesSpecs.AddressesAsync),
    ("page files of an older program are never used after an upgrade", PageFilesSpecs.UpgradeAsync),
    ("page files replaced under a running service do not reach its page", PageFilesSpecs.ReplacedWhileRunningAsync),
    ("page files that the plain handler hides stay hidden", PageFilesSpecs.HiddenFilesAsync),
    ("page files leave a service without a page unchanged", PageFilesSpecs.WithoutPageAsync),
    ("page files review: no address below a build leaves the page folder", PageFilesReviewSpecs.OutsideAsync),
    ("page files review: a held file at start costs the kept addresses only", PageFilesReviewSpecs.LockedAsync),
    ("page files review: many browsers at once get whole files", PageFilesReviewSpecs.ManyAtOnceAsync),
    ("overview quick look shares provider clocks, scopes and the published snapshot", QuickLookSpecs.RunAsync),
    ("quota figure states follow the table the page is held to", QuotaFigureSpecs.StatesAsync),
    ("quota figures name every pool once and keep what was read last", QuotaFigureSpecs.PoolsAsync),
    ("quota figures that nobody has confirmed are not the current ones", QuotaFigureSpecs.UnconfirmedAsync),
    ("quota figures of two pools have two names", QuotaFigureSpecs.NamesAsync),
    ("quota figures: a Claude reading that a newer one puts in doubt is the last one", QuotaFigureResetSpecs.ClaudeWaitsAsync),
    ("quota figures: a Codex reading that a newer one puts in doubt is the last one", QuotaFigureResetSpecs.CodexWaitsAsync),
    ("quota figures: a Claude reading that was withdrawn does not stay", QuotaFigureResetSpecs.ClaudeIsWithdrawnAsync),
    ("quota resets are counted once when their first readings wait or are withdrawn", QuotaFigureResetSpecs.CountsAsync),
    ("quota figures: a Claude pool that has been used is never out of effect", QuotaUsedPoolSpecs.UsedAsync),
    ("quota figures: Claude reading precision across events, restarts and resets", QuotaUsedPoolSpecs.PrecisionAsync),
    ("quota figures: a used pool keeps its number when only its flag is reported", QuotaUsedPoolSpecs.BookAsync),
    ("quota figures: an overdrawn pool is one that is used up", QuotaUsedPoolSpecs.OverdrawnAsync),
    ("quota figures: a clock a little off hides no number", QuotaUsedPoolSpecs.ClocksAsync),
    ("quota figures: Claude publication, overview and capacity agree at 30, 60 and 61 seconds ahead", QuotaUsedPoolSpecs.NativeClocksAsync),
    ("quota figures: an unconfirmed plan is not an unconfirmed account", QuotaUsedPoolSpecs.WordsAsync),
    ("quota figures: used and overdrawn Claude pools through files, ledger and page", QuotaUsedPoolSpecs.NativeAsync),
    ("quota figures stay while a login file cannot be read, and go with a sign-out", QuotaFigureLoginSpecs.UnreadableAsync),
    ("quota figures of an unreadable login go by the clock and by who else signs in", QuotaFigureLoginSpecs.TimeGoesOnAsync),
    ("quota figures of an unreadable login cannot be replaced by a label alone", QuotaFigureLoginSpecs.LabelledAsync),
    ("quota figures of an unreadable login are kept over a start", QuotaFigureLoginSpecs.RestartAsync),
    ("quota figures on the page stay until their account has gone", OverviewHostSpecs.FiguresAsync),
    ("quota book has what was known in the first packet after a start", QuotaBookSpecs.RestartAsync),
    ("quota book gives a number up for a newer reading alone", QuotaBookSpecs.ReadingsAsync),
    ("quota book has no number for a limit that does not count", QuotaBookSpecs.InactiveAsync),
    ("quota book does not take a number back for a reading without an account", QuotaBookSpecs.UnnamedAsync),
    ("quota book keeps the Google accounts apart", QuotaBookSpecs.GoogleNamesAsync),
    ("quota book gives the tray and the small windows the same numbers", QuotaBookSpecs.TrayAsync),
    ("overview account change keeps all other numbers", OverviewAccountSpecs.AnotherAccountEmptiesNothingElseAsync),
    ("overview account change elsewhere leaves OpenAI's small windows alone", OverviewAccountSpecs.SmallWindowsGoOnAsync),
    ("overview range is never answered with an empty shape", OverviewAccountSpecs.RangeIsNotAnsweredWithNothingAsync),
    ("cold start overview rebuild does not block on pending read-ahead", ColdStartNonBlockingSpecs.ColdStartOverviewDoesNotBlockOnReadAheadAsync),
    ("overview transient claude null preserves last figure as unconfirmed while sign-out withdraws it", ColdStartNonBlockingSpecs.TransientClaudeNullPreservesLastFigureAsync),
    ("cold start repository queries succeed concurrently without blocking StartupReadAhead", ColdStartNonBlockingSpecs.ColdStartRepositoryReadsWithoutBlockingGateAsync),
    ("overview host takes back the windows of the account that changed and no others", OverviewHostSpecs.AccountsAsync),
    ("overview pacing spaces routine rebuilds while nobody is viewing",
        OverviewPacingSpecs.IdleAsync),
    ("overview pacing spaces routine rebuilds while someone is viewing",
        OverviewPacingSpecs.ViewedAsync),
    ("overview pacing rebuilds immediately when a viewer returns after idle",
        OverviewPacingSpecs.AfterIdleAsync),
    ("overview pacing lets urgent rebuilds bypass the interval",
        OverviewPacingSpecs.UrgentAsync),
    ("overview pacing publishes without immediately chaining another rebuild",
        OverviewPacingSpecs.NoChainingAsync),
    ("overview pacing keeps the original behavior when disabled",
        OverviewPacingSpecs.DisabledAsync),
    ("overview pacing rebuilds once more when display changes during a read",
        OverviewPacingSpecs.DisplayChangeDuringReadAsync),
    ("overview pacing applies no interval during the startup grace",
        OverviewPacingSpecs.StartupGraceAsync),
    ("overview pacing catches up a source arriving during startup",
        OverviewPacingSpecs.StartupSourceArrivalAsync),
    ("overview pacing keeps rebuilding after a backward clock step",
        OverviewPacingSpecs.ClockBackAsync),
    ("overview pacing retries a failed rebuild after RetryAt without the routine interval",
        OverviewPacingSpecs.FailureRetryAsync),
    ("overview pacing marks a lagging viewer response pending when a rebuild is running",
        OverviewPacingSpecs.ViewerPendingAsync),
    ("overview pacing marks a viewer response pending while a prewarm rebuild is running",
        OverviewPacingSpecs.ViewerPendingDuringPrewarmAsync),
    ("overview pacing leaves a lagging viewer response ready when no rebuild is running",
        OverviewPacingSpecs.ViewerNotPendingWithoutRebuildAsync),
    ("overview pacing does not mark a non-viewer response pending",
        OverviewPacingSpecs.PrewarmNotPendingAsync),
    ("overview pacing keeps the unpaced viewer response unchanged",
        OverviewPacingSpecs.DisabledViewerNotPendingAsync),
    ("overview pacing reports whether a page request was seen within the window",
        OverviewPacingSpecs.ViewerSeenWithinAsync),
    ("overview pacing paces the T3 turn scan as viewed, idle or due after a clock step back",
        OverviewPacingSpecs.OverviewTurnsRefreshDueAsync),
    ("overview follow keeps up while a rebuild is cheap and keeps a dear one to its share", OverviewFollowSpecs.CheapRebuildsKeepUpAsync),
    ("overview follow gives a returning page what was written before it came", OverviewFollowSpecs.ReturningPageIsShownWhatWasWrittenAsync),
    ("overview follow reads nothing when there is nothing new", OverviewFollowSpecs.NothingNewReadsNothingAsync),
    ("overview follow does not hold the others back for a slow source", OverviewFollowSpecs.SlowSourceIsNotWaitedForAsync),
    ("overview follow shows what the ledger has before the sources are through", OverviewFollowSpecs.LedgerNewsComesFirstAsync),
    ("overview follow does not keep an older page asking", OverviewFollowSpecs.OlderPageIsNotKeptAskingAsync),
    ("overview follow does not pace a returning page", OverviewFollowSpecs.ReturningPageIsNotPacedAsync),
    ("overview follow reads a withdrawn balance again", OverviewFollowSpecs.WithdrawnBalanceIsReadAgainAsync),
    ("overview follow asks Codex and T3 in the running service", OverviewFollowSpecs.ServiceAsksCodexAndT3Async),
    ("forecast prewarm follows input changes while viewed and at most every five minutes otherwise",
        OverviewPacingSpecs.ForecastRefreshDueAsync),
    ("shared read survives the page that started it",
        SharedReadSpecs.ClosedPageAsync),
    ("shared read never answers with input older than a commit the caller has seen",
        SharedReadSpecs.NewerCommitAsync),
    ("shared read failure leaves a joined caller one attempt of its own",
        SharedReadSpecs.FailedReadAsync),
    ("shared read leaves the database before the host stops",
        SharedReadSpecs.HostStopAsync),
    ("sqlite session applies temp_store=MEMORY to memory connections",
        SqliteTempStoreSpecs.MemoryAsync),
    ("sqlite session applies temp_store=MEMORY to read-only file connections",
        SqliteTempStoreSpecs.ReadOnlyFileAsync),
    ("sqlite session applies a positive mmap_size to file connections",
        SqliteTempStoreSpecs.MmapSizeAsync),
    ("T3 usage distinguishes mixed models, missing counters, partial counters, and exact zero",
        T3CodeSpecs.MissingMixedPartialAndZeroStayDistinctAsync),
    ("T3 ranges conserve model and timeline usage and follow new committed turns",
        T3CodeSpecs.RangesAndLiveProjectionUpdatesStayConsistentAsync),
    ("T3 per-model curves preserve UTC buckets, native deduplication, zero, and missing evidence",
        T3CodeSpecs.ModelTimelinesConserveBucketsAndMissingEvidenceAsync),
    ("T3 Claude native UUID evidence fills missing fields without recounting projection usage",
        T3CodeNativeEvidenceSpecs.ClaudeUuidEvidenceFillsOnlyMissingFieldsAsync),
    ("T3 Codex overlap confirms only identical projected turns and isolates missing or mismatched usage",
        T3CodeSpecs.CodexOverlapOnlyConfirmsIdenticalTurnsAsync),
    ("T3 Codex native evidence accepts matched deltas only and follows running appends",
        T3CodeNativeEvidenceSpecs.CodexUsesOnlyMatchedDeltasAndFollowsAppendsAsync),
    ("T3 native evidence cannot select files through unsafe reference paths",
        T3CodeNativeEvidenceSpecs.UnsafeReferencesCannotSelectNativeFilesAsync),
    ("T3 Codex native evidence rejects foreign sessions, child events, and unanchored contexts",
        T3CodeNativeEvidenceSpecs.CodexRejectsForeignSessionsAndUnanchoredContextsAsync),
    ("T3 native oversized records preserve valid neighbors and ownership boundaries",
        T3CodeNativeEvidenceSpecs.CodexOversizedRecordsPreserveValidNeighborsAsync),
    ("T3 source failures remain distinct from accessible recorded zero",
        T3CodeSpecs.SourceFailuresRemainDifferentFromRecordedZeroAsync),
    ("T3 empty readable sources cannot hide locked or unsupported sibling sources",
        T3CodeSpecs.EmptyReadableSourceCannotHideAnUnavailableSourceAsync),
    ("T3 main-agent totals exclude the broader SDK ledger's otherUsage",
        T3CodeSpecs.MainAgentDoesNotAddBroaderOtherUsageAsync),
    ("T3 copied sources and UTC boundaries conserve one native turn",
        T3CodeSpecs.CopiesAndUtcBoundariesConserveOneNativeTurnAsync),
    ("T3 last state: every number comes back, a damaged file gives nothing",
        T3LastTurnsSpecs.EveryNumberComesBackAsync),
    ("T3 last state: the next start begins with it and the first reading takes its place",
        T3LastTurnsSpecs.TheNextStartBeginsWithItAsync),
    ("T3 last state: before the first reading a part of DeepSeek is not shown as the whole",
        T3LastTurnsSpecs.PartOfDeepSeekIsNotTheWholeAsync),
    ("T3 last state: a new Google quota is not priced with the calls of the last run",
        T3LastTurnsGoogleSpecs.NewQuotaIsNotPricedWithOldCallsAsync),
    ("T3 file signatures follow WAL changes and reject torn shared-memory headers",
        T3CodeSignatureReuseSpecs.SignatureFollowsWalChangesAndRejectsTornHeadersAsync),
    ("T3 background projection keeps fallback attribution and complete detail",
        T3CodeSignatureReuseSpecs.BackgroundProjectionPreservesFallbackAndDetailAsync),
    ("T3 unchanged database reuses the last read and refreshes on real changes",
        T3CodeSignatureReuseSpecs.UnchangedDatabaseSkipsReadAndChangesRefreshAsync),
    ("T3 failed database read is neither reused nor cached",
        T3CodeSignatureReuseSpecs.FailedDatabaseReadIsNeitherReusedNorCachedAsync),
    ("T3 follow keeps every turn identical to a full read through random histories",
        T3TurnFollowSpecs.RandomHistoryAsync),
    ("T3 follow reads in full whatever the event log cannot prove",
        T3TurnFollowSpecs.UnprovableHistoryIsReadInFullAsync),
    ("T3 follow is checked by a full read that corrects an unlogged change",
        T3TurnFollowSpecs.FullReadCorrectsAnUnloggedChangeAsync),
    ("T3 follow leaves a quiet database and unmoved turns alone",
        T3TurnFollowSpecs.QuietDatabaseIsNotReadAgainAsync),
    ("T3 follow keeps copies in order and turns that look the same", T3TurnFollowSpecs.CopiesAndRewritesAsync),
    ("T3 follow keeps its pace and its trust whatever happens to the settings", T3TurnFollowSpecs.SettingsDoNotDisturbAsync),
    ("quota history book equals a full read through random ledgers", QuotaHistoryBookSpecs.RandomLedgerAsync),
    ("quota history book reads only what changed", QuotaHistoryBookSpecs.OnlyWhatChangedIsReadAsync),
    ("quota history book follows later decisions", QuotaHistoryBookSpecs.DecisionsArriveLaterAsync),
    ("quota history book shows the best of a minute cut by the range", QuotaHistoryBookSpecs.EdgesCutAMinuteAsync),
    ("quota history book reads an unprovable ledger in full", QuotaHistoryBookSpecs.UnprovableLedgerIsReadInFullAsync),
    ("quota history book reads an older epoch in full", QuotaHistoryBookSpecs.OlderEpochIsReadInFullAsync),
    ("quota history book guards protect the ledger", QuotaHistoryBookSpecs.GuardsProtectTheLedgerAsync),
    ("overview host notices an older copy of the OpenAI ledger", OverviewLedgerHostSpecs.LedgerPutBackAsync),
    ("overview host notices whatever is written to the OpenAI ledger", OverviewLedgerHostSpecs.RandomLedgerAsync),
    ("overview host reads by conversation while something is stored", OverviewLedgerHostSpecs.CommitUnderWayAsync),
    ("overview host reads by conversation with a clock a little behind", OverviewLedgerHostSpecs.ClockALittleBehindAsync),
    ("overview host reads every response once while one writes and one reads", OverviewLedgerHostSpecs.ReadWhileWrittenAsync),
    ("content analytics aggregates project model role session and keyword counts", AggregatesContentAsync),
    ("content analytics uses canonical session identity and one unknown aggregate", CanonicalIdentityAndUnknownAggregateAsync),
    ("disabled capture returns an explicit non-leaking response", DisabledCaptureDoesNotLeakAsync),
    ("content analytics bounds keywords windows and result limits", BoundsQueriesAsync),
    ("local analytics API requires auth and honors the capture gate", AnalyticsApiHonorsGateAsync),
    ("content analytics honors project and repository aliases",
        AdvancedTokenAnalyticsSpecs.ContentAnalyticsHonorsProjectAliasesAsync),
    ("explicit aliases keep anonymous sessions distinct across every analytics surface",
        AdvancedTokenAnalyticsSpecs.UnknownAliasSurvivesAggregateDimensionsAsync),
    ("nested manifest projects keep project worktree and repository identity across analytics",
        AdvancedTokenAnalyticsSpecs.NestedManifestIdentityIsConsistentAcrossAnalyticsAsync),
    ("advanced token flow groups filters and bounds points",
        AdvancedTokenAnalyticsSpecs.AdvancedFlowGroupsFiltersAndBoundsAsync),
    ("burn and runway respect evidence thresholds",
        AdvancedTokenAnalyticsSpecs.BurnAndRunwayRespectEvidenceThresholdsAsync),
    ("context runway retains observed growth and remaining tokens without projecting time", AdvancedTokenAnalyticsSpecs.ContextRunwayShortSegments),
    ("runway isolates source cycles and calibrates confidence",
        AdvancedTokenAnalyticsSpecs.RunwayIsolatesSourceCyclesAndCalibratesConfidenceAsync),
    ("reports export exact rows with cost provenance",
        AdvancedTokenAnalyticsSpecs.ReportsExportExactRowsAndCostProvenanceAsync),
    ("named calendar reports honor DST and ignore the deprecated offset", AdvancedTokenAnalyticsSpecs.ReportNamedCalendarAsync),
    ("named calendar T3 keeps both fall-back hours and exact midnight", T3CodeSpecs.NamedCalendarAsync),
    ("reports honor local boundaries and project aliases",
        AdvancedTokenAnalyticsSpecs.ReportsHonorLocalBoundariesAndAliasesAsync),
    ("usage reports conserve exact deltas across day project and session dimensions",
        AdvancedTokenAnalyticsSpecs.UsageReportsConserveExactDeltasAcrossDimensionsAsync),
    ("task bundles preserve tokens while collapsing technical descendants",
        AdvancedTokenAnalyticsSpecs.TaskBundlesPreserveTokensAndCollapseTechnicalDescendantsAsync),
    ("official credit rates fail closed and report partial coverage",
        AdvancedTokenAnalyticsSpecs.OfficialCreditsFailClosedAndReportCoverageAsync),
    ("reports price each response at its own time and service tier before grouping",
        AdvancedTokenAnalyticsSpecs.ReportPricesEventsBeforeAggregationAsync),
    ("capacity estimates align exact tokens to one long quota reset cycle",
        AdvancedTokenAnalyticsSpecs.UsageCapacityAlignsOneResetCycleAsync),
    ("overview ledger names the conversations a stored batch can change", OverviewLedgerNamesSpecs.RunAsync),
    ("quota resets are counted by one rule for every provider", QuotaResetSpecs.RunAsync),
    ("quota resets are the same number on the OpenAI page and the overview", QuotaResetSpecs.OpenAiPageAsync),
    ("quota history continuity distinguishes a skipped reading from a missing one", QuotaHistoryContinuitySpecs.SampledAsync),
    ("quota history continuity keeps gaps and local breaks separate", QuotaHistoryContinuitySpecs.BoundariesAsync),
    ("quota history continuity preserves official resets when gap endpoints exceed the cap", QuotaHistoryContinuitySpecs.ResetAsync),
    ("quota history continuity carries confirmed resets through overview sampling", QuotaHistoryContinuitySpecs.OverviewResetAsync),
    ("quota history continuity restores resets omitted by the point cap", QuotaHistoryContinuitySpecs.ResetOverflowAsync),
    ("quota history continuity separates account switches from resets in one day", QuotaHistoryContinuitySpecs.AccountSwitchAsync),
    ("quota history continuity separates account switches from resets after sampling", QuotaHistoryContinuitySpecs.SampledAccountSwitchAsync),
    ("quota history continuity keeps the next account's reset across day and week views", QuotaHistoryContinuitySpecs.IndependentAccountResetAsync),
    ("quota history continuity keeps the next account's reset after sampling", QuotaHistoryContinuitySpecs.SampledIndependentAccountResetAsync),
    ("quota history continuity keeps B's reset when the first account returns", QuotaHistoryContinuitySpecs.AccountReturnResetAsync),
    ("quota history continuity keeps B's same-cycle readings when the first account returns", QuotaHistoryContinuitySpecs.AccountReturnDipAsync),
    ("quota history continuity keeps another login's unscoped poll off the local line", QuotaHistoryContinuitySpecs.LegacyForeignPollAsync),
    ("quota history continuity keeps legacy local resets with an unscoped verified poll", QuotaHistoryContinuitySpecs.LegacyUnscopedPollAsync),
    ("quota history continuity keeps legacy local resets with an unscoped verified poll after sampling", QuotaHistoryContinuitySpecs.SampledLegacyUnscopedPollAsync),
    ("quota history marks observed reset events",
        AdvancedTokenAnalyticsSpecs.QuotaHistoryMarksObservedResetsAsync),
    ("quota history suppresses only proven transient drops",
        AdvancedTokenAnalyticsSpecs.QuotaHistorySuppressesOnlyProvenTransientDropsAsync),
    ("advanced analytics API is authenticated and exports CSV",
        AdvancedTokenAnalyticsSpecs.AdvancedAnalyticsApiIsAuthenticatedAndExportsCsvAsync),
    ("codex capacity v1 current pool and historical input/output mix", CodexCapacitySpecs.RunAsync),
    ("codex capacity v1 keeps the time of a verified reading that later ones repeat", () => { CodexCapacitySpecs.RepeatedReadingKeepsItsTime(); return Task.CompletedTask; }),
    ("codex capacity v1 answers after a round first seen when it was over", CodexCapacitySpecs.LateRound),
    ("Claude capacity v1 non-personalized", ClaudeCapacitySpecs.ObjectiveAsync),
    ("Claude balance returns after a login was switched in two steps", ClaudePlanSwitchSpecs.HalfWrittenLoginAsync),
    ("Claude plan switch: S1 rate limit events before, between and after two-step switch", ClaudePlanSwitchSpecs.S1BeforeBetweenAfterAsync),
    ("Claude plan switch: right then wrong at same fetch stays unverified across and within directories", ClaudePlanSwitchSpecs.RightThenWrongStaysUnverifiedAsync),
    ("Claude plan switch: three-step flip A-B-A stays safe on identical fields and recovers on distinct fields", ClaudePlanSwitchSpecs.ThreeStepFlipAsync),
    ("Claude plan switch: two directories with inverted fetch order stay safe and isolated", ClaudePlanSwitchSpecs.TwoDirectoriesInvertedOrderAsync),
    ("Claude plan switch: account switch B and return to A isolates accounts and recovers", ClaudePlanSwitchSpecs.AccountSwitchAndReturnAsync),
    ("Claude plan switch: replay cutoff, incremental usage parity and same-batch resolve agree", ClaudePlanSwitchSpecs.ReplayIncrementalAndSameBatchResolveAsync),
    ("Claude plan switch: usage under another name in between is a gap, not nothing", ClaudePlanIslandSpecs.RunAsync),
    ("quota v2 joint projection identifies mixed histories without standalone observations", CodexJointMeterSpecs.Concurrent),
    ("quota v2 joint clocks preserve ambiguous snapshots and freeze sensitivity assumptions", CodexJointMeterSpecs.Clocks),
    ("quota v2 clock keeps late closing evidence without changing the effective end", QuotaScoreClockSpecs.ClosedMeter),
    ("quota v2 C3 carries only available opening debits through closure and restart", QuotaA28ScoringSpecs.Opening),
    ("quota v2 C3 uses one revised target per horizon across live refresh cadences", QuotaA28ScoringSpecs.Revisions),
    ("quota v2 C3 restores the closed version visible at each replay origin", QuotaA28ScoringSpecs.ColdReplay),
    ("quota v2 C3 withdraws only invalidated targets and restores them after positive evidence", QuotaA28ScoringSpecs.Withdrawals),
    ("quota v2 A29a keeps late unassigned debits in the same target evidence across restart", QuotaA28ScoringSpecs.MixedEvidence),
    ("quota v2 A29a isolates overlapping debits from confirmed neighboring targets", QuotaA28ScoringSpecs.TargetMembership),
    ("quota v2 clock freezes only visible evidence and never signs a late crossing", QuotaScoreClockSpecs.Origins),
    ("quota v2 clock compares exact card edges with full, partial and censored labels", QuotaScoreClockSpecs.Boundaries),
    ("quota v2 clock waits for target and closure evidence across restart", QuotaScoreClockSpecs.Maturity),
    ("quota v2 clock separates issued forecasts from replays in the service", QuotaScoreClockSpecs.Service),
    ("quota v2 calibration resolves overlapping captures at each origin", QuotaWindowEvidenceSpecs.ReplayedWindows),
    ("quota v2 calibration promotes and demotes against matched origins", QuotaCalibrationSpecs.Promotion),
    ("quota v2 calibration isolates regimes and preserves original forecasts", QuotaCalibrationSpecs.Regimes),
    ("quota v2 calibration is persistent, revisioned and append-only", QuotaCalibrationSpecs.AppendOnly),
    ("quota v2 integrates high-water crossings and checks round versus floor", QuotaForecastV2Specs.Integral),
    ("quota v2 S11 budgets an unclosed same-account tail once and releases it on a new crossing", QuotaForecastV2Specs.LocalReserve),
    ("quota v2 collapses legacy path duplicates without losing independent evidence", QuotaForecastV2Specs.LegacyDuplicates),
    ("quota v2 isolates gaps and unknown tiers, retains unpriced rows", QuotaForecastV2Specs.Exclusions),
    ("quota v2 separates accounts and resets, carries only the matching ruler", QuotaForecastV2Specs.Windows),
    ("quota v2 labels only the displayed native account observation", QuotaForecastV2Specs.AccountKeySource),
    ("quota v2 distinguishes candidates, rapid confirmation and retraction", QuotaForecastV2Specs.Change),
    ("quota v2 H1 H2 H3 and append-only retractions", QuotaForecastV2Specs.HardChanges),
    ("quota v2 order statistics, horizons and no future leakage", QuotaForecastV2Specs.Intervals),
    ("quota v2 A27 L orders snapshots by effective time without backdating their availability", QuotaA27Clocks.Effective),
    ("quota v2 A27 H keeps both the earlier rise and later fall boundary", QuotaA27Clocks.Both),
    ("quota v2 A27 X distinguishes crossing debits, an unknown split and a genuinely fast shift", QuotaA27Settlements.Cross),
    ("quota v2 A27 X freezes at known arrival and carries responses across an H2 reading split", QuotaA27Settlements.Visibility),
    ("quota v2 A27 Q covers every mixed and single-model budget and duration independently of the trial estimate", QuotaA27Targets.Cover),
    ("quota v2 A27 Q preserves zero, fractional, censored and saturated faces", QuotaA27Targets.Faces),
    ("quota v2 A27 Q reads official observations and the effective ledger through the ordinary service", QuotaA27Targets.Service),
    ("quota v2 H2 boundary propagates independent budgets and strongest prefix clocks", QuotaFallBoundarySpecs.Limits),
    ("quota v2 H2 boundary isolates missing evidence, clocks, rates and exhaustion", QuotaFallBoundarySpecs.Gaps),
    ("quota v2 H2 separates unconfirmed contrasts from post-fall crossing pairs", QuotaChangeScenarioSpecs.Drop),
    ("quota v2 H3 prices the entire gap and distinguishes coincident calls from settlements", QuotaChangeScenarioSpecs.Rise),
    ("quota v2 A33 preserves the L2 candidate and earlier H3 beside unresolved H2 budgets", QuotaChangeScenarioSpecs.CandidateAndFall),
    ("quota v2 compatibility separates 60m, 12h and 24h pace sources", QuotaForecastV2Specs.CompatibilityPace),
    ("quota v2 A27 scopes missing resets and preserves expired capacity", QuotaForecastV2Specs.IndependentSlots),
    ("quota v2 waits for the witness before resolving a sparse plan", QuotaForecastV2Specs.SparsePlanClock),
    ("quota v2 excludes post-limit usage from the next plan across reset", QuotaForecastV2Specs.PaidAcrossReset),
    ("quota v2 A28 freezes the displayed cross-reset pace and scores it after restart", QuotaWallActivitySpecs.Issued),
    ("quota v2 A28 replays only calls and cap evidence visible at each origin", QuotaWallActivitySpecs.Prefix),
    ("quota v2 A28 changing issue time shifts workload but not settled targets", QuotaWallActivitySpecs.Settled),
    ("quota v2 A28 a late unpriced response cannot leave an earlier hit in training", QuotaWallActivitySpecs.Unpriced),
    ("quota v2 separates per-model hourly usage, missing prices and point estimates", QuotaForecastV2Specs.ModelPace),
    ("quota v2 binds simultaneous windows and separates reset clocks", QuotaForecastV2Specs.MultiWindow),
    ("quota v2 distinguishes paid, included and API speed schedules", QuotaForecastV2Specs.Pricing),
    ("quota v2 reprices both sides of the 6.3 scenario", QuotaForecastV2Specs.Scenarios),
    ("quota v2 separates exhausted plan, paid balance, idle and no window", QuotaForecastV2Specs.States),
    ("quota v2 single-pass rows keep every group, offset, tie and input order", QuotaRowsSpecs.Order),
    ("quota v2 single-pass reset clusters and sparse plans match the plain expressions", QuotaRowsSpecs.Windows),
    ("quota v2 shares a price card only within an unchanged UTC day", QuotaRowsSpecs.Cards),
    ("quota v2 skips the joint meter only where it has no bound", QuotaRowsSpecs.Unbounded),
    ("Claude Code transcripts replay idempotently across appends and rewrites",
        ProviderExtensionSpecs.ClaudeTranscriptsReplayIdempotentlyAsync),
    ("Claude Desktop model totals distinguish owned and cross-account sessions",
        ProviderExtensionSpecs.ClaudeModelsSeparateAccountsAsync),
    ("Claude Code separates local budgets from recorded refusals",
        ProviderExtensionSpecs.ClaudeSeparatesBudgetsFromNoticesAsync),
    ("Claude five-hour windows retain official resets and dated observations",
        ProviderExtensionSpecs.ClaudeWindowsFollowOfficialResetsAsync),
    ("Claude windows follow request time and keep dated refusals across rescans",
        ProviderExtensionSpecs.ClaudeWindowsOpenWhenTheRequestWasSentAsync),
    ("Claude timeline counts exactly the hours it names and shortens its first bar",
        ProviderExtensionSpecs.ClaudeTimelineCountsItsHoursAsync),
    ("Claude transcripts longer than one read are read to the end in one pass",
        ProviderExtensionSpecs.ClaudeCollectorReadsPastOneChunkAsync),
    ("Claude prompts exclude compaction summaries and interrupt markers",
        ProviderExtensionSpecs.ClaudePromptsExcludeCompactionAndInterruptsAsync),
    ("Claude budget keeps current and weekly token mixes separate",
        ProviderExtensionSpecs.ClaudeBudgetsKeepTheWindowMixAsync),
    ("Claude capacity counts cache reads at their API price without a fitted weight",
        ProviderExtensionSpecs.ClaudeCapacityCountsCacheReadsAtApiPriceAsync),
    ("Claude limit notices yield their printed reset time",
        ProviderExtensionSpecs.ClaudeLimitResetTextParsesAsync),
    ("Claude model ids normalize to the pricing card",
        ProviderExtensionSpecs.ClaudeModelIdsNormalizeForPricingAsync),
    ("Claude roots are a union and an inherited CLAUDE_CONFIG_DIR only adds",
        ClaudeProvenanceSpecs.RootsAreAUnionAndInheritedConfigOnlyAddsAsync),
    ("Claude copies across roots are stored once and never rewrite the stored row",
        ClaudeProvenanceSpecs.CopiesAcrossRootsAreStoredOnceAndNeverRewriteAsync),
    ("Claude repeated evidence only writes changed provenance",
        ClaudeProvenanceSpecs.RepeatedEvidenceDoesNotRewriteSourcesAsync),
    ("Claude streaming merge never invents a usage tuple",
        ClaudeProvenanceSpecs.StreamingMergeNeverInventsATupleAsync),
    ("Claude finished copies of an older ledger count as if this version had read them", ClaudeProvenanceSpecs.FinishedCopiesOfAnOlderLedgerAsync),
    ("Claude workflow agents five folders down are read",
        ClaudeProvenanceSpecs.WorkflowAgentsFiveLevelsDownAreReadAsync),
    ("Claude session-owner applies from its position onward",
        ClaudeProvenanceSpecs.SessionOwnerAppliesFromItsPositionAsync),
    ("Claude session-owner excludes foreign replays without resolving real conflicts",
        ClaudeProvenanceSpecs.ReplayedSessionAsync),
    ("Claude instance-directory attribution keeps its guards",
        ClaudeProvenanceSpecs.InstanceDirectoryAttributionKeepsItsGuardsAsync),
    ("Claude seven_day_overage_included counts as weekly and keeps its type",
        ClaudeProvenanceSpecs.OverageWeeklyLimitIsUnifiedAndKeepsItsTypeAsync),
    ("Claude collector cold-file tiering keeps full and hot rounds equivalent",
        ClaudeCollectorTieringSpecs.RunAsync),
    ("Claude quiet rounds: every change of a transcript or its folder is found by the next full round",
        ClaudeQuietRoundSpecs.EveryChangeIsFoundAsync),
    ("Claude quiet rounds: random changes leave the ledger of a collector that remembers nothing",
        ClaudeQuietRoundSpecs.RandomChangesAsync),
    ("Claude quiet rounds: folder times that prove nothing are not relied on",
        ClaudeQuietRoundSpecs.TimesThatSayNothingAsync),
    ("Claude quiet rounds: kept quota readings give the verdicts of a full read",
        ClaudeQuietRoundSpecs.KeptReadingsAsync),
    ("Claude quiet rounds: the numbers of the directories are those of a full count",
        ClaudeQuietRoundSpecs.DirectoryNumbersAsync),
    ("Claude quota signal collector cold-file tiering keeps full and hot log rounds",
        ClaudeQuotaSignalTieringSpecs.RunAsync),
    ("Claude overlap uses message spans and the exact T3 main-agent counters on both pages",
        ClaudeOverlapSpecs.BothPagesUseTheSameEvidenceAsync),
    ("Claude overlap distinguishes T3-only, native-only, and missing evidence",
        ClaudeOverlapSpecs.OneSidedAndMissingEvidenceAreDifferentAsync),
    ("Claude overlap keeps missing, mismatched, and near-matched usage out of confirmed and both single-sided totals",
        ClaudeOverlapSpecs.LinkedSpansRequireFullAgreementAsync),
    ("Claude legacy limit resets are derived or supplemented without editing ledger rows",
        ClaudeOverlapSpecs.RefusalLedgerDoesNotChangeAsync),
    ("Claude side calls are counted separately, replayed once, and contain no raw session ID",
        ClaudeOverlapSpecs.SideCallsStaySeparateAsync),
    ("Claude side usage: searches sent in one millisecond are all kept, also after an upgrade and back in r54",
        ClaudeSideUsageSpecs.ParallelSearchesAsync),
    ("Claude side usage: every turn adds up to what it has reported and reading again changes nothing",
        ClaudeSideUsageSpecs.EveryTurnAddsUpAsync),
    ("Claude side usage: a turn waits for a response the ledger does not have yet",
        ClaudeSideUsageSpecs.IncompleteLedgerWaitsAsync),
    ("Claude side usage: after a turn that was missed an agent's response does not count twice", ClaudeSideUsageSpecs.AMissedTurnAsync),
    ("Claude side usage: the turns of a round are found without reading all others", ClaudeSideUsageSpecs.TurnsAreFoundByTimeAsync),
    ("Claude side usage: one percent is worth the messages and the side calls that are known",
        ClaudeSideUsageSpecs.ConversionCountsSettledCallsAsync),
    ("Claude side usage: every page counts it, and all of them the same while the lines arrive", ClaudeSideUsageSpecs.EveryPageCountsThemAsync),
    ("Claude side usage: what is followed is what a read of everything finds", ClaudeSideUsageSpecs.FollowedEqualsReadAtOnceAsync),
    ("Claude side usage: a figure asked for while the lines still arrive is in the end that of a ledger read at once",
        ClaudeSideUsageSpecs.LateLinesLeaveNothingBehindAsync),
    ("Claude price card matches the official cache-read prices",
        ClaudeQuotaSignalSpecs.PriceCardMatchesOfficialCacheReadsAsync),
    ("Claude price card upgrades only unpriced Opus 5.6 rows and retries atomically",
        ClaudeQuotaSignalSpecs.Opus56UpgradeAsync),
    ("Claude quota forecast keeps native evidence times and verifies the active account bridge",
        ClaudeForecastNativeSpecs.StorageAndBridgesAsync),
    ("Claude quota forecast reads actual pool evidence at one visible cutoff",
        ClaudeForecastNativeSpecs.ReadNativeEvidenceAsync),
    ("Claude quota forecast excludes foreign replay claims before binding a pool",
        ClaudeForecastNativeSpecs.ReplayedOwnerAsync),
    ("Claude capacity HTTP isolates two logins and recovers from unavailable metadata",
        ClaudeForecastHostSpecs.RouteAndCacheAsync),
    ("Claude capacity HTTP uses the verified native pools and tracks new readings",
        ClaudeForecastHostSpecs.IntegratedCapacityAsync),
    ("Claude archived engine issues and deduplicates captures only in an isolated fixture",
        ClaudeForecastHostSpecs.IsolatedCaptureAsync),
    ("Claude quota forecast preserves evidence across confirmed and competing charge paths",
        ClaudeQuotaForecastSpecs.EvidenceAsync),
    ("Claude quota forecast compares only applicable pools for each model",
        ClaudeQuotaForecastSpecs.ModelRoutingAsync),
    ("Claude quota forecast respects source visibility and keeps paid calls separate",
        ClaudeQuotaForecastSpecs.VisibilityAsync),
    ("Claude quota forecast route invalidates at the hour and at reset without replaying live scores",
        ClaudeForecastHostSpecs.BackgroundAndResetAsync),
    ("Claude quota forecast separates possible and proven settlements across pools",
        ClaudeCalibrationSpecs.SettlementAsync),
    ("Claude quota forecast keeps issuance and target clocks distinct",
        ClaudeCalibrationSpecs.ClocksAsync),
    ("Claude quota forecast preserves calibration evidence across restart",
        ClaudeCalibrationSpecs.PersistenceAsync),
    ("Claude quota forecast requires matched windows and explicit approval for promotion",
        ClaudeCalibrationSpecs.PromotionAsync),
    ("Claude quota forecast checks candidate gains over the whole measurement band",
        ClaudeCalibrationSpecs.SensitivityAsync),
    ("Claude quota forecast isolates replay and omits private evidence from public responses",
        ClaudeCalibrationSpecs.IsolationAsync),
    ("Claude quota signals keep scale, precision and rounding as the source wrote them",
        ClaudeQuotaSignalSpecs.ParsersKeepScalePrecisionAndRoundingAsync),
    ("Claude config snapshots keep only numbers, hashes and plan enums",
        ClaudeQuotaSignalSpecs.ClaudeConfigParserReadsOnlyNumbersAndHashesAsync),
    ("Claude quota identities, collisions, account switches and phase conflicts stay isolated",
        ClaudeQuotaSignalSpecs.IdentityAndIntervalEvidenceAsync),
    ("Claude quota uses native owner intervals without counting side calls or copies",
        ClaudeQuotaSignalSpecs.NativeEvidenceLinksRefusalsAndSeparatesSideCallsAsync),
    ("Claude quota signal store is append-only and idempotent",
        ClaudeQuotaSignalSpecs.StoreIsAppendOnlyAndIdempotentAsync),
    ("Claude quota signals are kept once across rotation, seeds, restarts and account checks",
        ClaudeQuotaSignalSpecs.CollectorKeepsEverySourceOnceAcrossRotationAndSeedsAsync),
    ("Claude history book equals a full read through random ledgers", ClaudeHistoryBookSpecs.RandomLedgerAsync),
    ("Claude history book reads only new rows", ClaudeHistoryBookSpecs.OnlyNewRowsAreReadAsync),
    ("Claude history book ends a range where the database ends it", ClaudeHistoryBookSpecs.RangeEndsWithinAMillisecondAsync),
    ("Claude history book reads an unprovable ledger in full", ClaudeHistoryBookSpecs.UnprovableLedgerIsReadInFullAsync),
    ("Claude config readings and account links are flushed when they are stored", ClaudeSignalDurabilitySpecs.RunAsync),
    ("Claude early reset: a new weekly schedule counts at once", ClaudeEarlyResetSpecs.NewScheduleCountsAtOnceAsync),
    ("Claude early reset: the week in the same answer vouches for a new five-hour window", ClaudeEarlyResetSpecs.FiveHourResetIsVouchedForByTheWeekAsync),
    ("Claude early reset: the next event confirms once the login is proven", ClaudeEarlyResetSpecs.TheNextEventConfirmsAsync),
    ("Claude early reset: a reset seen late counts with the next reading", ClaudeEarlyResetSpecs.ResetSeenLateAsync),
    ("Claude early reset: a new schedule without a drop needs ten minutes and says so", ClaudeEarlyResetSpecs.ScheduleWithoutADropAsync),
    ("Claude early reset: the readings of another account stay out and are named", ClaudeEarlyResetSpecs.SomebodyElsesReadingsStayOutAsync),
    ("Claude early reset: an unknown login between own readings stays out", ClaudeEarlyResetSpecs.UnknownLoginBetweenOwnReadingsAsync),
    ("Claude early reset: an answer has one owner", ClaudeEarlyResetSpecs.AnAnswerHasOneOwnerAsync),
    ("Claude early reset: a doubt about one window goes for the whole answer", ClaudeEarlyResetSpecs.ADoubtGoesForTheWholeAnswerAsync),
    ("Claude early reset: a five-hour window that was fresh before does not hold up the reset", ClaudeEarlyResetSpecs.FreshFiveHourWindowBeforeTheResetAsync),
    ("Claude early reset: a wrong reset is withdrawn", ClaudeEarlyResetSpecs.WrongResetIsWithdrawnAsync),
    ("Claude early reset: two owners that take turns", ClaudeEarlyResetSpecs.TwoOwnersTakeTurnsAsync),
    ("Claude early reset: one file of the account ends a wrong guess", ClaudeEarlyResetSpecs.OneOwnFileEndsAWrongGuessAsync),
    ("Claude early reset: two accounts may share a new schedule", ClaudeEarlyResetSpecs.TwoAccountsWithTheSameNewScheduleAsync),
    ("Claude early reset: the reset of another account is not one of this", ClaudeEarlyResetSpecs.ResetOfAnotherAccountAsync),
    ("Claude early reset: two accounts may begin to work together", ClaudeEarlyResetSpecs.TwoAccountsBeginTogetherAsync),
    ("Claude early reset: old readings do not return", ClaudeEarlyResetSpecs.OldReadingsDoNotReturnAsync),
    ("Claude early reset: events after a change of login do not reset the login before it", ClaudeEarlyResetSpecs.EventsAfterALoginChangeAsync),
    ("Claude early reset: an event has to fit the files of the account", ClaudeEarlyResetSpecs.AnEventHasToFitTheFilesAsync),
    ("Claude early reset: stored readings recover, and restarts agree", ClaudeEarlyResetSpecs.StoredReadingsRecoverAsync),
    ("Claude early reset: the first event keeps what was true before the reset", ClaudeEarlyResetSpecs.FirstEventKeepsWhatWasTrueBeforeTheResetAsync),
    ("Claude early reset: random strings of readings", ClaudeResetComparisonSpecs.RunAsync),
    ("Codex early reset: random strings of readings", CodexResetComparisonSpecs.RunAsync),
    ("Antigravity early reset: the newest reading counts at once", AntigravityEarlyResetSpecs.RunAsync),
    ("OpenAI meter segments keep confirmed jumps apart from gaps and clipped usage", () =>
    {
        OpenAiMeterSegmentsSpecs.Run();
        return Task.CompletedTask;
    }),
    ("OpenAI off-ledger hints require a sustained gap and complete local evidence", OpenAiOffLedgerSpecs.RunAsync),
    ("OpenAI model estimates never mix two rounds, two accounts or refused calls", OpenAiMeterRoundSpecs.RunAsync),
    ("OpenAI projection chooses the right billing schedule and withdraws stale quotes", OpenAiProjectionSpecs.RunAsync),
    ("OpenAI separation respects the meter resolution and independent columns", () =>
    {
        OpenAiSeparationSpecs.Run();
        return Task.CompletedTask;
    }),
    ("Antigravity hero calibration resists bounce-backs, polling lag, non-Gemini turns and external usage",
        AntigravityHeroCalibrationSpecs.RunAllAsync),
    ("UnifiedForecast Hero hemostasis: Claude skips high-cost side-call contaminated segments",
        UnifiedForecastSpecs.HeroClaudeSideCallsSkipContaminatedSegmentsAsync),
    ("UnifiedForecast Hero hemostasis: Google identifies mid-cycle rollback to zero",
        UnifiedForecastSpecs.HeroGoogleMidCycleRollbackToZeroAsync),
    ("UnifiedForecast Hero hemostasis: Google persisted cache survives restart via stable Owner",
        UnifiedForecastSpecs.HeroGooglePersistedCacheSurvivesRestartAsync),
    ("UnifiedForecast pricing: Claude webSearchRequests fee and fast-mode isolation",
        UnifiedForecastSpecs.ClaudePricingWebSearchFeeAsync),
    ("UnifiedForecast registry: three-tier degradation, Google Gemini card and custom onboarding",
        UnifiedForecastSpecs.RateCardRegistryThreeTierAndGoogleCardAsync),
    ("UnifiedForecast engine: strict asOf causality, AvailableAt isolation and schema v4 contract",
        UnifiedForecastSpecs.EngineStrictCausalityAndContractAsync),
    ("UnifiedForecast engine: multi-model, asymmetric multiplier, dynamic shift, cache collapse, rollback and unknown models",
        UnifiedForecastSpecs.EngineCoreScenariosCoverageAsync),
    ("UnifiedForecast engine: PR-2 adversarial readiness (widened rollback, conflict gap propagation, >100% clamp, SideChargeUsd)",
        UnifiedForecastSpecs.EngineAdversarialEdgeCasesAsync),
    ("UnifiedForecast engine: Google 1% + 0.9% spikes 100-seed accuracy, coverage and latency gate",
        UnifiedForecastSpecs.EngineGoogleSpikes100SeedGateAsync),
    ("UnifiedForecast fix2 P1-1: foreign account ultrafast calls never pollute own account price tier, prior or 90% CI",
        UnifiedForecastSpecs.Fix2ForeignAccountDoesNotPollutePriceTierOrPriorAsync),
    ("UnifiedForecast fix2 P1-2: Claude zero-token positive webSearchRequests enters pricing without distorting workload UsdPerMillion",
        UnifiedForecastSpecs.Fix2ClaudeZeroTokenWebSearchPricingAndWorkloadAsync),
    ("UnifiedForecast fix2 P1-3: same-instant readings with conflicting or jittered ResetAt stay order-invariant",
        UnifiedForecastSpecs.Fix2SameInstantResetConflictOrderInvariantAsync),
    ("UnifiedForecast fix2 P2-1: Pass-3 refits when external glitch set shifts position with equal count",
        UnifiedForecastSpecs.Fix2Pass3RefitsOnEqualCountGlitchPositionShiftAsync),
    ("Google hero fix2 P2-2: dual-window cold restart preserves Owner weekly cache over default 4x ratio",
        UnifiedForecastSpecs.Fix2GoogleHeroDualWindowColdRestartPreservesWeeklyCacheAsync),
    ("UnifiedForecast fix2 P2-3: GLS solver recomputes Laplace curvature at final parameter when hitting maxIter",
        UnifiedForecastSpecs.Fix2GlsCurvatureMatchesFinalParameterAtMaxIterAsync),
    ("UnifiedForecast r49 F1: cross-cycle multiplier survival, Pseudo-Huber 2.5x separation and gauge recentering",
        UnifiedForecastSpecs.R49CrossCycleMultiplierSurvivalAndGaugeRecenteringAsync),
    ("UnifiedForecast r49 F2: continuous Step=0.0001 meter self-calibrates async boundary dipoles without hiding cuts",
        UnifiedForecastSpecs.R49ContinuousMeterAsyncBoundaryDipolesAsync),
    ("UnifiedForecast r49 F3: Claude CurrentPlanStart resolves superseded dual-plan glitch causally",
        UnifiedForecastSpecs.R49ClaudeSupersededPlanGlitchPreservesFableHistoryAsync),
    ("UnifiedForecast r49 F4: fast pricing cache preserves 2027-03-01 intraday UltraChange and Claude long-prompt parity",
        UnifiedForecastSpecs.R49PricingCacheIntradayAndLongPromptParityAsync),
    ("UnifiedForecast r49 review-fix: Haiku 100k threshold, halving+switch, 80/20 mix dipole, -then+ rebound, Claude gap",
        UnifiedForecastSpecs.R49ReviewFixCounterexamplesAsync),
    ("UnifiedForecast workload meter: the last day of use sets the price of a million tokens",
        AdaptiveWorkloadMeterSpecs.LastDayOfUseAsync),
    ("UnifiedForecast workload meter: isolation, and capacity untouched by the price of tokens",
        AdaptiveWorkloadMeterSpecs.IsolationAndCapacityAsync),
    ("UnifiedForecast workload meter: rate-card doubling and CodexRateLedger 2027-03-01 ultrafast path",
        AdaptiveWorkloadMeterSpecs.RateCardRestatementAndCodexLedgerAsync),
    ("UnifiedForecast workload meter: extremes (wild prices, 1 vs 1e9 tokens, huge amounts, nothing at all)",
        AdaptiveWorkloadMeterSpecs.ExtremesAsync),
    ("UnifiedForecast PR2: UnifiedPoolBuilder and OpenAiQuotaAdapter",
        OpenAiQuotaAdapterSpecs.RunAllAsync),
    ("UnifiedForecast PR2: ClaudeQuotaAdapter and side-charge reconciler",
        ClaudeQuotaAdapterSpecs.RunAllAsync),
    ("UnifiedForecast PR2: Claude cc_cost_state_snapshots persistence and reconciliation",
        ClaudeCostStateSnapshotSpecs.RunAllAsync),
    ("UnifiedForecast PR2: GoogleQuotaAdapter multi-instance SHA-256 attribution",
        GoogleQuotaAdapterSpecs.RunAllAsync),
    ("UnifiedForecast wire: redacted v4 DTO, privacy sentinels and rollout policy",
        UnifiedForecastWireSpecs.RunAllAsync),
    ("UnifiedForecast serving disabled bytes, idle activity and save frequency", UnifiedForecastHostSpecs.DisabledAndPersistenceAsync),
    ("an old official reading keeps its Tokens for a page opened again and after a start", UnifiedForecastHostSpecs.OldReadingKeepsItsWorthAsync),
    ("an old official reading keeps its Tokens while a later one repeats it without a name", UnifiedForecastHostSpecs.RepeatedReadingKeepsItsWorthAsync),
    ("an old official reading loses its Tokens with its round, its account or its source", UnifiedForecastHostSpecs.OldReadingEndsWithItsRoundAsync),
    ("UnifiedForecast serving background pacing", UnifiedForecastHostSpecs.WorkerPacingAsync),
    ("UnifiedForecast serving under continuous usage", UnifiedForecastHostSpecs.ContinuousUsageAsync),
    ("UnifiedForecast serving after restart and account switch", UnifiedForecastHostSpecs.RestartAndSwitchAsync),
    ("UnifiedForecast serving live balances across reset", UnifiedForecastHostSpecs.LiveBalanceAsync),
    ("UnifiedForecast host: loopback HTTP auth, per-provider rollout, redacted v4 E2E",
        UnifiedForecastHostSpecs.AuthStrictQueryDefaultRolloutAndThreeProvidersEndToEndAsync),
    ("UnifiedForecast host: 0% and official-only compatibility",
        UnifiedForecastHostSpecs.RealZeroPercentT4SemanticsAndR45CoexistenceAsync),
    ("UnifiedForecast host: background readers and provider failures",
        UnifiedForecastHostSpecs.IndependentReadersAndFailuresAsync),
    ("UnifiedForecast host: OpenAI attribution and isolation",
        UnifiedForecastHostSpecs.OpenAiPerWindowAttributionAndIsolationSpecsAsync),
    ("UnifiedForecast host: a finer Claude reading on show is no conflict", UnifiedForecastHostSpecs.FinerReadingIsNoConflictAsync),
    ("UnifiedForecast host: Claude native state and selected slot",
        UnifiedForecastHostSpecs.ClaudeNativeStateAndSelectedSlotSpecsAsync),
    ("UnifiedForecast host: Google grouping, isolation, read failure and model names",
        UnifiedForecastHostSpecs.GoogleGroupingBorrowingSingleSolveReadFailedAndModelNeutralizationSpecsAsync),
    ("UnifiedForecast host: scope, reset, rollout and shutdown",
        UnifiedForecastHostSpecs.FenceCrossResetCacheGenerationIsolationWithdrawalAndShutdownSpecsAsync),
    ("Claude Scheme B history refs match the day and week when the native answer arrives first", OverviewHostSpecs.ClaudeSchemeHistoryRefsAsync),
    ("Claude Scheme B history refs require both opt-in and a verified login in that slot", OverviewHostSpecs.ClaudeSchemeHistoryOmissionsAsync),
    ("R46 P6 ClaudeScanPasses consolidates connections and preserves per-pass isolation", R46P6ClaudeAndOverviewSpecs.ClaudeScanPassesConsolidatesConnectionsAndPreservesIsolationAsync),
    ("R46 P6 OverviewUsage eliminates dual retention with exact read-path equivalence", R46P6ClaudeAndOverviewSpecs.OverviewUsageEliminatesDualRetentionWithExactEquivalenceAsync),
    ("HarnessOverviewApiSpecs", HarnessOverviewApiSpecs.RunAllAsync)
};

var filters = args.Where(argument => argument.StartsWith("--filter=", StringComparison.Ordinal))
    .Select(argument => argument["--filter=".Length..]).ToArray();
if (filters.Length > 0)
    specs = specs.Where(spec => filters.Any(filter => spec.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
// Side by side in several processes: --part=2/4 runs every fourth one, from the second on.
if (args.FirstOrDefault(argument => argument.StartsWith("--part=", StringComparison.Ordinal))?["--part=".Length..].Split('/') is [var k, var n])
    specs = specs.Where((_, i) => i % int.Parse(n) == int.Parse(k) - 1).ToList();
if (specs.Count == 0)
{
    Console.Error.WriteLine("No specifications matched the requested filter.");
    return 2;
}

var took = new List<(TimeSpan Time, string Name)>();
var failures = new List<string>();
foreach (var spec in specs)
{
    var begun = System.Diagnostics.Stopwatch.GetTimestamp();
    try
    {
        await spec.Run();
        Console.WriteLine($"PASS {spec.Name}");
    }
    catch (Exception exception)
    {
        failures.Add(spec.Name + ": " + exception.Message);
        Console.WriteLine($"FAIL {spec.Name}");
        Console.WriteLine(exception);
    }
    took.Add((System.Diagnostics.Stopwatch.GetElapsedTime(begun), spec.Name));
}

foreach (var (time, name) in took.OrderByDescending(x => x.Time).Take(5))
    Console.WriteLine($"  slowest: {time.TotalSeconds,6:F1} s  {name}");

Console.WriteLine($"RESULT total={specs.Count} passed={specs.Count - failures.Count} failed={failures.Count}");
return failures.Count == 0 ? 0 : 1;

static async Task AggregatesContentAsync()
{
    await WithFixtureAsync(
        captureEnabled: true,
        async (repository, settings, secret, _) =>
        {
            await repository.UpsertOfficialSessionTitlesAsync(
                [
                    new SessionTitleMetadata(
                        "codex",
                        "session-a",
                        "Official session title",
                        CodexSessionTitleIndex.OfficialSource,
                        DateTimeOffset.UtcNow,
                        1)
                ],
                CodexSessionTitleIndex.OfficialSource,
                replaceSourceSnapshot: false);
            await repository.SetSessionManualAliasAsync(
                "codex",
                "session-a",
                "Manual session title");
            var service = new ContentAnalyticsService(repository, settings);
            var snapshot = await service.GetSnapshotAsync(
                hours: 24,
                dimensionLimit: 12,
                sessionLimit: 12,
                keywords: "alpha;不存在");

            Expect(snapshot.State == "available", "Expected available analytics.");
            Expect(snapshot.MessageCount == 4, "Wrong total message count.");
            Expect(snapshot.SessionCount == 2, "Wrong distinct session count.");
            var projectA = snapshot.Projects.Single(
                item => item.Project?.DisplayName == "project-a");
            Expect(
                projectA.Key.StartsWith("p1:", StringComparison.Ordinal)
                && projectA.MessageCount == 3
                && projectA.Project?.Source == ProjectIdentityResolver.ObservedCwdSource
                && projectA.Project.Confidence == ProjectIdentityResolver.LowConfidence,
                "Project aggregation does not use the unified project identity.");
            Expect(snapshot.Models.Any(item => item.Key == "gpt-test-a" && item.MessageCount == 3),
                "Model aggregation is wrong.");
            Expect(snapshot.Roles.Any(item => item.Key == "user" && item.MessageCount == 2),
                "Role aggregation is wrong.");
            var firstSession = snapshot.Sessions.Single(item => item.SessionId == "session-a");
            Expect(firstSession.UserMessageCount == 2, "Session user count is wrong.");
            Expect(firstSession.AssistantMessageCount == 1, "Session assistant count is wrong.");
            Expect(
                firstSession.ProjectName == "project-a"
                && firstSession.Project?.DisplayName == "project-a"
                && firstSession.ProjectPath == Rooted("workspace", "project-a"),
                "Session content output did not preserve path detail behind the unified display.");
            Expect(
                firstSession.DisplayTitle == "Manual session title"
                && firstSession.OfficialTitle == "Official session title"
                && firstSession.OfficialTitleProvenance
                    == CodexSessionTitleIndex.OfficialSource
                && firstSession.OfficialTitleUpdatedAt is not null
                && firstSession.PromptPreview == "alpha first user task title"
                && firstSession.DerivedTitle == "Manual session title"
                && firstSession.TitleProvenance == "manual_alias",
                "Content analytics did not keep manual, official, and prompt titles separate.");
            Expect(snapshot.Search?.MessageCount == 2, "Keyword match count is wrong.");
            Expect(snapshot.Search?.SessionCount == 1, "Keyword session count is wrong.");
            var cjkSnapshot = await service.GetSnapshotAsync(keywords: "你好;不存在");
            Expect(cjkSnapshot.Search?.MessageCount == 1,
                "CJK keyword fallback did not count the matching message.");
            Expect(cjkSnapshot.Search?.Roles.Any(
                    item => item.Key == "assistant" && item.MessageCount == 1) == true,
                "CJK keyword role aggregation is wrong.");

            var serialized = JsonSerializer.Serialize(snapshot);
            Expect(!serialized.Contains(secret, StringComparison.Ordinal),
                "Analytics response leaked non-title message content.");
            Expect(
                !serialized.Contains("\"content\"", StringComparison.OrdinalIgnoreCase)
                && !serialized.Contains("\"snippet\"", StringComparison.OrdinalIgnoreCase),
                "Analytics response exposed raw-content or snippet fields.");
        });
}

static async Task DisabledCaptureDoesNotLeakAsync()
{
    await WithFixtureAsync(
        captureEnabled: false,
        async (repository, settings, secret, _) =>
        {
            var service = new ContentAnalyticsService(repository, settings);
            var snapshot = await service.GetSnapshotAsync(keywords: "alpha");
            Expect(!snapshot.CaptureEnabled, "Capture should be reported as disabled.");
            Expect(snapshot.State == "disabled", "Disabled state is not explicit.");
            Expect(snapshot.MessageCount == 0, "Disabled analytics reported stored content.");
            Expect(snapshot.Projects.Count == 0 && snapshot.Sessions.Count == 0,
                "Disabled analytics returned aggregate content.");
            Expect(snapshot.Search is null, "Disabled analytics executed keyword search.");

            var sessions = await service.GetSessionSummariesAsync();
            Expect(sessions.State == "disabled" && sessions.Sessions.Count == 0,
                "Disabled session analytics leaked data.");
            var serialized = JsonSerializer.Serialize(new { snapshot, sessions });
            Expect(!serialized.Contains(secret, StringComparison.Ordinal),
                "Disabled response leaked a stored message body.");
        });
}

static async Task CanonicalIdentityAndUnknownAggregateAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-content-identity-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "analytics.db"));
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        const string canonicalSessionId = "content-canonical";
        const string unknownSessionA = "content-unknown-a";
        const string unknownSessionB = "content-unknown-b";
        const string title = "Build the canonical TokenScope dashboard";
        const string searchTerm = "unattributedmarker";
        await repository.UpsertSessionAsync(
            CreateSession(
                canonicalSessionId,
                "focused-project",
                Rooted("workspace", "focused-project"),
                "gpt-canonical",
                now));
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = unknownSessionA,
                SourcePath = unknownSessionA + ".jsonl",
                LastEventAt = now.AddSeconds(-2),
                Coverage = "test",
                Provenance = ProvenanceGrade.LocalExact
            });
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = unknownSessionB,
                SourcePath = unknownSessionB + ".jsonl",
                LastEventAt = now.AddSeconds(-1),
                Coverage = "test",
                Provenance = ProvenanceGrade.LocalExact
            });

        foreach (var observation in new[]
                 {
                     new MessageObservation(
                         "content-canonical-title",
                         "codex",
                         canonicalSessionId,
                         now.AddMinutes(-5),
                         "user",
                         title,
                         Rooted("workspace")),
                     new MessageObservation(
                         "content-canonical-response",
                         "codex",
                         canonicalSessionId,
                         now.AddMinutes(-4),
                         "assistant",
                         "canonical response body",
                         Rooted("workspace", "focused-project", "src")),
                     new MessageObservation(
                         "content-unknown-a-message",
                         "codex",
                         unknownSessionA,
                         now.AddMinutes(-3),
                         "user",
                         $"{searchTerm} first",
                         null),
                     new MessageObservation(
                         "content-unknown-b-message",
                         "codex",
                         unknownSessionB,
                         now.AddMinutes(-2),
                         "user",
                         $"{searchTerm} second",
                         null)
                 })
        {
            Expect(
                await repository.InsertMessageAsync(observation),
                $"Message fixture {observation.EventKey} was not inserted.");
        }

        var settings = new SettingsStore(Path.Combine(directory, "settings.json"));
        await settings.SaveAsync(settings.Current with { CaptureMessageContent = true });
        var service = new ContentAnalyticsService(repository, settings);
        var snapshot = await service.GetSnapshotAsync(
            hours: 24,
            dimensionLimit: 20,
            sessionLimit: 20,
            keywords: searchTerm);

        var canonicalRows = snapshot.Sessions
            .Where(item => item.SessionId == canonicalSessionId)
            .ToArray();
        Expect(
            canonicalRows.Length == 1,
            "One content session was split by message-level project paths.");
        var canonical = canonicalRows[0];
        Expect(
            canonical.ProjectPath == Rooted("workspace", "focused-project")
            && canonical.ProjectName == "focused-project"
            && canonical.Project?.ObservedPath == canonical.ProjectPath,
            "Content session identity did not prefer canonical session metadata.");
        Expect(
            canonical.MessageCount == 2
            && canonical.DerivedTitle == title,
            "Canonical content aggregation lost its count or first-user title.");

        var canonicalProject = snapshot.Projects.Single(
            item => item.Project?.DisplayName == "focused-project");
        Expect(
            canonicalProject.MessageCount == 2
            && canonicalProject.Project?.ObservedPath == Rooted("workspace", "focused-project"),
            "Project content aggregation used message-local paths instead of canonical metadata.");

        var unknownAggregate = snapshot.Projects.Single(
            item => item.Key == "unknown:all");
        Expect(
            unknownAggregate.MessageCount == 2
            && unknownAggregate.Detail is null
            && unknownAggregate.Project?.Source == ProjectIdentityResolver.UnknownSource,
            "Unattributed content did not use one explicit unknown:all aggregate.");
        var unknownSessions = snapshot.Sessions
            .Where(item => item.SessionId is unknownSessionA or unknownSessionB)
            .ToArray();
        Expect(
            unknownSessions.Length == 2
            && unknownSessions.Select(item => item.Project?.ProjectId)
                .Where(static id => id is not null)
                .Distinct(StringComparer.Ordinal)
                .Count() == 2,
            "Session-level unattributed identities were incorrectly merged.");
        Expect(
            snapshot.Search?.MessageCount == 2
            && snapshot.Search.SessionCount == 2
            && snapshot.Search.ProjectCount == 1,
            "Keyword project counts did not collapse unattributed sessions into unknown:all.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task BoundsQueriesAsync()
{
    await WithFixtureAsync(
        captureEnabled: true,
        async (repository, settings, _, _) =>
        {
            var service = new ContentAnalyticsService(repository, settings);
            var rawKeywords = string.Join(
                ",",
                Enumerable.Range(0, 20).Select(index => $"keyword-{index}-{new string('x', 80)}"));
            var normalized = ContentAnalyticsService.NormalizeKeywords(rawKeywords);
            Expect(normalized.Count == ContentAnalyticsService.MaximumKeywordCount,
                "Keyword count was not bounded.");
            Expect(normalized.All(item => item.Length <= ContentAnalyticsService.MaximumKeywordLength),
                "Keyword length was not bounded.");
            Expect(normalized.All(item => !item.Contains('-', StringComparison.Ordinal)),
                "Unsupported FTS punctuation was retained.");

            var snapshot = await service.GetSnapshotAsync(
                hours: int.MaxValue,
                dimensionLimit: int.MaxValue,
                sessionLimit: 1,
                keywords: "\"alpha\" OR *");
            Expect(snapshot.WindowHours == ContentAnalyticsService.MaximumWindowHours,
                "History window was not bounded.");
            Expect(snapshot.Sessions.Count <= 1, "Session result limit was not enforced.");
            Expect(snapshot.Search is not null, "Sanitized keyword search did not execute.");
        });
}

static async Task AnalyticsApiHonorsGateAsync()
{
    await WithFixtureAsync(
        captureEnabled: false,
        async (repository, settings, secret, root) =>
        {
            var sessionsRoot = Path.Combine(root, "sessions");
            var webRoot = Path.Combine(root, "web");
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(webRoot);
            var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = sessionsRoot,
                    CaptureMessageContent = false
                },
                ingestor,
                repository);
            var runtimeMetrics = new RuntimeOperationMetrics();
            await using var host = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                runtimeMetrics: runtimeMetrics);
            await host.StartAsync();
            using var client = new HttpClient();

            var unauthorized = await client.GetAsync(new Uri(host.BaseUri!, "api/v1/analytics/content"));
            Expect(
                unauthorized.StatusCode == System.Net.HttpStatusCode.Unauthorized,
                "Analytics API accepted an unauthenticated request.");

            var tokenField = typeof(LocalDashboardHost).GetField(
                "_accessToken",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var accessToken = (string?)tokenField?.GetValue(host)
                ?? throw new InvalidOperationException("Local API access token was not available.");
            client.DefaultRequestHeaders.Add("X-TokenScope-Token", accessToken);
            var analyticsUri = new Uri(
                host.BaseUri!,
                "api/v1/analytics/content?keywords=alpha");
            var legacyAnalytics = await client.GetAsync(analyticsUri);
            Expect(
                legacyAnalytics.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed,
                "Sensitive analytics keywords were still accepted through GET.");
            Expect(
                legacyAnalytics.Headers.CacheControl?.NoStore == true,
                "Rejected analytics GET was cacheable.");
            var analyticsResponse = await client.PostAsJsonAsync(
                new Uri(host.BaseUri!, "api/v1/analytics/content"),
                new { keywords = "alpha" });
            analyticsResponse.EnsureSuccessStatusCode();
            Expect(
                analyticsResponse.Headers.CacheControl?.NoStore == true,
                "Analytics POST response was cacheable.");
            var analyticsJson = await analyticsResponse.Content.ReadAsStringAsync();
            Expect(analyticsJson.Contains("\"state\":\"disabled\"", StringComparison.Ordinal),
                "Analytics API did not expose the disabled state.");
            Expect(!analyticsJson.Contains(secret, StringComparison.Ordinal),
                "Analytics API leaked stored content while disabled.");

            async Task<ContentAnalyticsSnapshot> ReadUnfilteredContentAsync(
                bool refresh = false)
            {
                using var response = await client.PostAsJsonAsync(
                    new Uri(host.BaseUri!, "api/v1/analytics/content"),
                    new
                    {
                        hours = 24 * 30,
                        limit = 8,
                        sessionLimit = 8,
                        keywords = (string?)null,
                        refresh
                    });
                response.EnsureSuccessStatusCode();
                return await response.Content
                    .ReadFromJsonAsync<ContentAnalyticsSnapshot>()
                    ?? throw new InvalidOperationException(
                        "Content analytics response was empty.");
            }

            var firstDisabled = await ReadUnfilteredContentAsync();
            var secondDisabled = await ReadUnfilteredContentAsync();
            Expect(
                firstDisabled.GeneratedAt == secondDisabled.GeneratedAt
                && runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.content_analytics").Count == 1,
                "Repeated automatic content analytics did not reuse the active dashboard snapshot.");

            var searchUri = new Uri(host.BaseUri!, "api/v1/messages/search?q=alpha");
            var legacySearch = await client.GetAsync(searchUri);
            Expect(
                legacySearch.StatusCode == System.Net.HttpStatusCode.MethodNotAllowed,
                "Sensitive message search was still accepted through GET.");
            Expect(
                legacySearch.Headers.CacheControl?.NoStore == true,
                "Rejected search GET was cacheable.");
            var searchResponse = await client.PostAsJsonAsync(
                new Uri(host.BaseUri!, "api/v1/messages/search"),
                new { query = "alpha", limit = 50 });
            searchResponse.EnsureSuccessStatusCode();
            var searchJson = await searchResponse.Content.ReadAsStringAsync();
            Expect(searchJson == "[]", "Legacy message search leaked content while disabled.");

            await settings.SaveAsync(settings.Current with { CaptureMessageContent = true });
            var enabledContent = await ReadUnfilteredContentAsync();
            Expect(
                enabledContent.CaptureEnabled
                && runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.content_analytics").Count == 2,
                "Changing the content capture gate did not regenerate the cached aggregate.");
            _ = await ReadUnfilteredContentAsync(refresh: true);
            Expect(
                runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.content_analytics").Count == 3,
                "An explicit content analytics refresh did not regenerate the snapshot.");
            var latinSearch = await client.PostAsJsonAsync(
                new Uri(host.BaseUri!, "api/v1/messages/search"),
                new { query = "alpha response", limit = 50 });
            latinSearch.EnsureSuccessStatusCode();
            var latinResults = await latinSearch.Content
                .ReadFromJsonAsync<List<MessageSearchResult>>();
            Expect(latinResults?.Count == 1,
                "Multi-term Latin HTTP search was changed by double normalization.");

            var cjkSearch = await client.PostAsJsonAsync(
                new Uri(host.BaseUri!, "api/v1/messages/search"),
                new { query = "你好 世界", limit = 50 });
            cjkSearch.EnsureSuccessStatusCode();
            var cjkResults = await cjkSearch.Content
                .ReadFromJsonAsync<List<MessageSearchResult>>();
            Expect(cjkResults?.Count == 1,
                "Multi-term CJK HTTP search fallback did not match continuous text.");

            var cjkAnalytics = await client.PostAsJsonAsync(
                new Uri(host.BaseUri!, "api/v1/analytics/content"),
                new { keywords = "你好" });
            cjkAnalytics.EnsureSuccessStatusCode();
            var cjkAnalyticsSnapshot = await cjkAnalytics.Content
                .ReadFromJsonAsync<ContentAnalyticsSnapshot>();
            Expect(cjkAnalyticsSnapshot?.Search?.MessageCount == 1,
                "CJK HTTP analytics fallback returned a false zero.");
            Expect(cjkAnalyticsSnapshot?.Search?.Roles.Any(
                    item => item.Key == "assistant" && item.MessageCount == 1) == true,
                "CJK HTTP analytics role counts are wrong.");

            var purgeResponse = await client.PostAsJsonAsync(
                new Uri(host.BaseUri!, "api/v1/content/purge"),
                new { confirmation = ContentPurgeRequest.RequiredConfirmation });
            purgeResponse.EnsureSuccessStatusCode();
            var postPurge = await ReadUnfilteredContentAsync();
            Expect(
                postPurge.MessageCount == 0
                && runtimeMetrics.Snapshot().Operations.Single(
                    static item => item.Operation
                        == "dashboard.query.content_analytics").Count == 4,
                "Content purge left the pre-purge aggregate available from the active cache.");
        });
}

static async Task WithFixtureAsync(
    bool captureEnabled,
    Func<TelemetryRepository, SettingsStore, string, string, Task> run)
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-analytics-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "analytics.db");
    var settingsPath = Path.Combine(directory, "settings.json");
    const string secret = "do-not-leak-body-8675309";
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertSessionAsync(
            CreateSession("session-a", "project-a", Rooted("workspace", "project-a"), "gpt-test-a", now));
        await repository.UpsertSessionAsync(
            CreateSession("session-b", "project-b", Rooted("workspace", "project-b"), "gpt-test-b", now));
        await repository.RecordCodexServiceTiersAsync(
            "content-fixture", 0, 1,
            [new CodexServiceTierEvent("session-a", now.AddMinutes(-5), "", "gpt-test-a")]);
        await repository.InsertMessageAsync(
            new MessageObservation(
                "message-a-1",
                "codex",
                "session-a",
                now.AddMinutes(-4),
                "user",
                "alpha first user task title",
                Rooted("workspace", "project-a")));
        await repository.InsertMessageAsync(
            new MessageObservation(
                "message-a-2",
                "codex",
                "session-a",
                now.AddMinutes(-3),
                "assistant",
                $"alpha response 你好世界 research dashboard {secret}",
                Rooted("workspace", "project-a")));
        await repository.InsertMessageAsync(
            new MessageObservation(
                "message-a-3",
                "codex",
                "session-a",
                now.AddMinutes(-2),
                "user",
                "unrelated request",
                Rooted("workspace", "project-a")));
        await repository.InsertMessageAsync(
            new MessageObservation(
                "message-b-1",
                "codex",
                "session-b",
                now.AddMinutes(-1),
                "assistant",
                "different response",
                Rooted("workspace", "project-b")));

        var settings = new SettingsStore(settingsPath);
        await settings.SaveAsync(
            settings.Current with { CaptureMessageContent = captureEnabled });
        await run(repository, settings, secret, directory);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }
}

// Absolute on every system: C:\workspace\a on Windows, /workspace/a elsewhere. Only the words count, nothing is created there.
static string Rooted(params string[] parts) =>
    Path.Combine([Path.GetPathRoot(Path.GetTempPath())!, .. parts]);

static SessionSnapshot CreateSession(
    string sessionId,
    string projectName,
    string projectPath,
    string model,
    DateTimeOffset observedAt)
{
    return new SessionSnapshot
    {
        Provider = "codex",
        SessionId = sessionId,
        SourcePath = sessionId + ".jsonl",
        ProjectName = projectName,
        ProjectPath = projectPath,
        Model = model,
        StartedAt = observedAt.AddMinutes(-5),
        LastEventAt = observedAt,
        Coverage = "test",
        Provenance = ProvenanceGrade.LocalExact
    };
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
