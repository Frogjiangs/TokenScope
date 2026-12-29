using System.Diagnostics;
using System.Text.Json;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.History;

public sealed record QuotaHistoryBackfillResult(
    bool Complete, long BytesInspected, int FilesTouched, int QuotaSamples,
    int ParseErrors, int SkippedOversizedLines)
{
    public long CommittedCompleteLines { get; init; }
    public bool CanContinue { get; init; }
    public int SourceFailures { get; init; }
    public int ObservedFiles { get; init; }
    public int CompletedFiles { get; init; }
    public double CoveragePercent { get; init; }
}

/// <summary>
/// Replays independent rate-limit observations, including files whose token
/// replay already completed. It shares parsing and event keys with live intake
/// and never writes token samples or invents percentages from token usage.
/// The caller uses the same maintenance lease as token history and live intake.
/// </summary>
public sealed class CodexQuotaHistoryBackfill
{
    public const string ContinuityScope = "quota-history";
    internal const string DiscardScope = "quota-history-discard";
    internal const string NonTokenDiscardScope = "quota-history-discard-non-token";
    private readonly CodexEventParser _parser;
    private readonly TelemetryRepository _repository;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SourcePathStatusRegistry _statuses;
    private readonly SafeSourceTreeScanner _scanner;
    private readonly FixtureSources? _fixture;
    private readonly Dictionary<string, long> _stalled = new(StringComparer.Ordinal);
    private long _attempt;
    private DiagnosticSignature? _lastPublishedDiagnostic;

    private readonly record struct DiagnosticSignature(
        string State,
        int CompleteFiles,
        int ObservedFiles,
        double CoveragePercent,
        bool RestoredAny,
        int Failures,
        int Errors,
        int Oversized);

    public CodexQuotaHistoryBackfill(CodexEventParser parser,
        TelemetryRepository repository, SourcePathStatusRegistry? statuses = null,
        FixtureSources? fixture = null)
    {
        _parser = parser;
        _repository = repository;
        _statuses = statuses ?? new SourcePathStatusRegistry();
        _fixture = fixture;
        _scanner = new SafeSourceTreeScanner(_statuses, fixture?.SourceTreeAccess);
    }

    public async Task<QuotaHistoryBackfillResult> RunBatchAsync(
        HistoryBackfillOptions options, bool isSystemIdle,
        CancellationToken cancellationToken = default)
    {
        options = options.Normalize();
        if (!options.Enabled)
            return new(false, 0, 0, 0, 0, 0);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return options.ActiveLane || options.OnlyWhenIdle && !isSystemIdle
                ? await RunActiveBatchAsync(options, cancellationToken)
                : await RunExclusiveBatchAsync(options, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    // The physical scanner stats every file directly, never through the cached
    // length of a directory listing. A scheduled sweep may reuse that stat only
    // to skip a source already at its committed boundary, only while it is
    // younger than 100 ms, and only until the batch verifies, reads or fails.
    // Batch-end coverage still refreshes every file.
    internal static bool CanReuseScanStat(bool uninterrupted, TimeSpan elapsed) =>
        uninterrupted && elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMilliseconds(100);

    private static bool AtCommittedBoundary(FileInfo file, SourceContinuityMarker? marker) =>
        marker is not null && marker.ByteOffset == file.Length
        && file.LastWriteTimeUtc <= marker.UpdatedAt.UtcDateTime;

    private async Task<QuotaHistoryBackfillResult> RunExclusiveBatchAsync(
        HistoryBackfillOptions options, CancellationToken cancellationToken)
    {
        // Taken just before the scanner's own stat of each file, so the elapsed
        // time bounds that stat's age. Fixtures and unscheduled batches keep a
        // live stat for every file.
        Dictionary<string, long>? statStarted = null;
        Func<string, bool>? stampBeforeStat = null;
        if (options.ScheduledSweep && _fixture is null)
        {
            var stamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            statStarted = stamps;
            stampBeforeStat = path =>
            {
                stamps.TryAdd(path, Stopwatch.GetTimestamp());
                return true;
            };
        }
        var scans = new[] { options.SessionsRoot }.Concat(options.AdditionalSessionsRoots)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(root => _scanner.Scan(root, "*.jsonl", ContinuityScope, cancellationToken, stampBeforeStat))
            .ToArray();
        var failures = scans.Sum(static scan => scan.Failures);
        var files = scans.SelectMany(static scan => scan.Files)
            .DistinctBy(static file => file.FullName, StringComparer.OrdinalIgnoreCase).ToArray();
        var paths = files.Select(static f => f.FullName).ToHashSet(StringComparer.Ordinal);
        var savedMarkers = await _repository.GetQuotaHistoryMarkersAsync(paths, cancellationToken);
        var markers = new Dictionary<string, SourceContinuityMarker?>(files.Length, StringComparer.OrdinalIgnoreCase);
        var discards = new Dictionary<string, SourceContinuityMarker?>(files.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = file.FullName;
            markers[path] = savedMarkers.GetValueOrDefault((ContinuityScope, path));
            discards[path] = savedMarkers.GetValueOrDefault((NonTokenDiscardScope, path))
                ?? savedMarkers.GetValueOrDefault((DiscardScope, path));
        }
        long bytes = 0;
        var touched = 0;
        var quotaSamples = 0;
        var errors = 0;
        var oversized = 0;
        var uninterrupted = failures == 0;
        // Batch-local, as in the token sweep: never kept for a later batch.
        var checkedDirectories = new HashSet<string>(StringComparer.Ordinal);
        // A file with no complete record has no durable marker and would sort first on
        // every one-file batch. Give other files their turn without moving that offset.
        DateTimeOffset LastCommit(FileInfo f) => markers[f.FullName]?.UpdatedAt ?? DateTimeOffset.MinValue;
        foreach (var path in _stalled.Keys.Where(path => !paths.Contains(path)).ToArray())
            _stalled.Remove(path);
        var ordered = _stalled.Count == 0 ? files.OrderBy(LastCommit)
            : files.OrderBy(f => _stalled.GetValueOrDefault(f.FullName)).ThenBy(LastCommit);
        foreach (var file in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes >= options.MaxBytesPerBatch || touched >= options.MaxFilesPerBatch) break;
            try
            {
                _fixture?.RequireSourcePath(file.FullName);
                if (options.ScheduledSweep && _repository.ActiveQuota.Owns(file.FullName, options, checkedDirectories))
                {
                    if (_repository.ActiveQuota.IsParked(file.FullName))
                    {
                        // The wakeup compares the parked length and time with a live stat.
                        file.RefreshLive();
                        _repository.ActiveQuota.QueueIfChanged(file);
                    }
                    continue;
                }
                var expected = markers[file.FullName];
                // A reused scan stat can only confirm the committed boundary.
                // Every other decision below is made on a live stat.
                if (statStarted is not null && statStarted.TryGetValue(file.FullName, out var statAt)
                    && CanReuseScanStat(uninterrupted, Stopwatch.GetElapsedTime(statAt))
                    && AtCommittedBoundary(file, expected)) continue;
                file.RefreshLive();
                if (DateTimeOffset.UtcNow - new DateTimeOffset(file.LastWriteTimeUtc) < options.MinimumFileAge) continue;
                if (AtCommittedBoundary(file, expected)) continue;
                // This batch now verifies or reads: later files take a live stat.
                uninterrupted = false;
                if (expected is not null && (expected.ByteOffset > file.Length
                    || !(await SourceContinuityFingerprint.VerifyAsync(_fixture?.RequireSourcePath(file.FullName) ?? file.FullName,
                        expected.ByteOffset, expected.Fingerprint,
                        verifyAllBlocks: file.Length == expected.ByteOffset,
                        cancellationToken)).IsMatch))
                {
                    failures++;
                    _statuses.RecordFailure(ContinuityScope, file.FullName,
                        "verify_continuity", new IOException("Quota history source changed behind its durable boundary."));
                    continue;
                }
                var discardMarker = discards[file.FullName];
                var discard = expected is not null && discardMarker?.ByteOffset == expected.ByteOffset;
                var offset = expected?.ByteOffset ?? 0;
                var sessionId = CanonicalSessionIdentity.ExtractFromPath(file.FullName);
                touched++;
                do
                {
                    var requested = checked((int)Math.Min(options.ReadChunkBytes, options.MaxBytesPerBatch - bytes));
                    var read = await SharedJsonlReader.ReadCompleteLinesAsync(
                        _fixture?.RequireSourcePath(file.FullName) ?? file.FullName, offset,
                        requested,
                        options.MaxLineBytes, discard, cancellationToken,
                        captureContinuityProof: true,
                        previousContinuityFingerprint: expected?.Fingerprint,
                        leadingOversizedLineIsNonToken: discard && discardMarker?.Scope == NonTokenDiscardScope);
                    var samples = ParseQuotaLines(file, sessionId, read, ref errors);
                    oversized += read.SkippedOversizedLines;
                    if (read.NextOffset == offset && offset != file.Length)
                    {
                        // A short remaining budget can cut a complete record. Only
                        // demote a source when we actually reached its unterminated end.
                        if (read.FileLength - offset <= requested)
                            _stalled[file.FullName] = ++_attempt;
                        else
                            _stalled.Remove(file.FullName);
                        break;
                    }
                    var marker = new SourceContinuityMarker(ContinuityScope, file.FullName,
                        read.NextOffset, read.ContinuityFingerprint!, DateTimeOffset.UtcNow);
                    quotaSamples += await _repository.PublishQuotaHistoryChunkAsync(samples, marker,
                        expected, read.IsDiscardingOversizedLine,
                        read.IsDiscardingNonTokenOversizedLine, cancellationToken);
                    bytes += read.NextOffset - offset;
                    offset = read.NextOffset;
                    expected = marker;
                    markers[file.FullName] = marker;
                    _stalled.Remove(file.FullName);
                    discard = read.IsDiscardingOversizedLine;
                    discardMarker = discard ? marker with { Scope = read.IsDiscardingNonTokenOversizedLine ? NonTokenDiscardScope : DiscardScope } : null;
                    discards[file.FullName] = discardMarker;
                    if (offset >= read.FileLength || read.HasIncompleteTail && !discard) break;
                } while (bytes < options.MaxBytesPerBatch);
                _statuses.RecordSuccess(ContinuityScope, file.FullName, "read_content");
            }
            catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                uninterrupted = false;
                failures++;
                _statuses.RecordFailure(ContinuityScope, file.FullName, "read_content", exception);
            }
        }
        // Always a live stat, even for files the loop just skipped: growth during
        // the batch must not be reported as complete.
        long total = 0, covered = 0;
        var completeFiles = 0;
        foreach (var file in files)
        {
            try
            {
                file.RefreshLive();
                total += file.Length;
                var offset = markers[file.FullName]?.ByteOffset ?? 0;
                covered += Math.Clamp(offset, 0, file.Length);
                if (markers[file.FullName] is { } committed && offset == file.Length
                    && file.LastWriteTimeUtc <= committed.UpdatedAt.UtcDateTime
                    && discards[file.FullName]?.ByteOffset != offset) completeFiles++;
            }
            catch (Exception exception) when (SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            { failures++; }
        }
        if (options.ScheduledSweep)
            _repository.ActiveQuota.Discover(files.Where(f => f.Exists).Select(file =>
            {
                var saved = markers[file.FullName];
                var done = saved is not null && saved.ByteOffset == file.Length
                    && file.LastWriteTimeUtc <= saved.UpdatedAt.UtcDateTime
                    && discards[file.FullName]?.ByteOffset != saved.ByteOffset;
                return (file.FullName, new ActiveFileProgress(file.Length, saved?.ByteOffset ?? 0,
                    done ? null : "waiting", Complete: done));
            }), options, checkedDirectories);
        var complete = completeFiles == files.Length && failures == 0;
        var coverage = total == 0 ? 100 : Math.Clamp(covered * 100d / total, 0, 100);
        var state = failures > 0 || errors > 0 || oversized > 0 ? "partial" : "healthy";
        var signature = new DiagnosticSignature(
            state, completeFiles, files.Length, coverage, quotaSamples > 0, failures, errors, oversized);
        var skipDiagnosticWrite = bytes == 0 && touched == 0 && quotaSamples == 0
            && failures == 0 && errors == 0 && oversized == 0
            && _lastPublishedDiagnostic == signature;
        if (!skipDiagnosticWrite)
        {
            await _repository.UpsertSourceDiagnosticAsync(new SourceDiagnostic("codex-quota-history", "codex",
                state,
                $"Quota history: {completeFiles}/{files.Length} sources at the observed record boundary; restored {quotaSamples} actual rate-limit observations in this batch.",
                DateTimeOffset.UtcNow, quotaSamples, errors, oversized, coverage), cancellationToken);
            _lastPublishedDiagnostic = signature;
        }
        return new(complete, bytes, touched, quotaSamples, errors, oversized)
        { SourceFailures = failures, ObservedFiles = files.Length, CompletedFiles = completeFiles, CoveragePercent = coverage };
    }

    private List<QuotaSampleWrite> ParseQuotaLines(FileInfo file, string? sessionId,
        JsonlReadResult read, ref int errors)
    {
        var samples = new List<QuotaSampleWrite>();
        foreach (var line in read.Lines)
        {
            if (!line.Contains("\"token_count\"", StringComparison.Ordinal)) continue;
            ParsedTelemetryEvent? parsed;
            try { parsed = _parser.Parse(file.FullName, line, includeContent: false); }
            catch (Exception exception) when (exception is JsonException or FormatException)
            { errors++; continue; }
            if (parsed?.Kind != "token_count") continue;
            errors += parsed.CompatibilityWarnings.Count(warning => warning.FieldPath.StartsWith("payload.rate_limits", StringComparison.Ordinal));
            foreach (var quota in new[] { parsed.PrimaryQuota, parsed.SecondaryQuota }.OfType<QuotaWindow>())
                samples.Add(new QuotaSampleWrite(quota.WindowName == "primary" ? parsed.EventKey
                    : EventKeyFactory.Create(parsed.EventKey, "quota:" + quota.WindowName),
                    "codex", sessionId, parsed.Timestamp, quota));
        }
        return samples;
    }

    private async Task<QuotaHistoryBackfillResult> RunActiveBatchAsync(
        HistoryBackfillOptions options, CancellationToken token)
    {
        var lane = _repository.ActiveQuota;
        await _repository.RestoreActiveSourcesAsync(lane, options, token);
        var path = lane.Take();
        if (path is null || _fixture is not null && !_fixture.AllowsSourcePath(path)
            || !CodexHistoryBackfill.IsActivePath(path, options, checkReparse: false))
        {
            if (path is not null) lane.Forget(path);
            return new(false, 0, 0, 0, 0, 0);
        }
        var file = new FileInfo(path);
        var expected = await _repository.GetSourceContinuityMarkerAsync(ContinuityScope, path, token);
        var offset = expected?.ByteOffset ?? 0;
        QuotaHistoryBackfillResult Stop(string reason)
        {
            lane.Record(file, new(file.Exists ? file.Length : offset, offset, reason));
            return new(false, 0, 0, 0, 0, 0) { CanContinue = lane.CanContinue, SourceFailures = 1 };
        }
        try
        {
            if (!CodexHistoryBackfill.IsActivePath(path, options))
            {
                lane.Forget(path);
                return new(false, 0, 0, 0, 0, 0) { SourceFailures = 1 };
            }
            if (!file.Exists) return Stop("source_unavailable");
            await using var source = new ActivePrefixRead(_fixture?.RequireSourcePath(path) ?? path,
                _repository.ActiveVerifiedPrefixes, ContinuityScope);
            if (!await _repository.ActiveIdentityMatchesAsync(ContinuityScope, path,
                    expected, source.Identity, token)) throw new InvalidDataException("invalidated");
            if (lane.Unchanged(file, source.Identity, expected))
                return new(false, 0, 0, 0, 0, 0) { CanContinue = lane.CanContinue };
            var discardMarker = await _repository.GetSourceContinuityMarkerAsync(NonTokenDiscardScope, path, token)
                ?? await _repository.GetSourceContinuityMarkerAsync(DiscardScope, path, token);
            var discard = expected is not null && discardMarker?.ByteOffset == offset;
            var read = await source.ReadAsync(offset, source.Length, options, expected, discard,
                discard && discardMarker?.Scope == NonTokenDiscardScope, token);
            var end = source.End;
            var errors = 0;
            var samples = ParseQuotaLines(file, CanonicalSessionIdentity.ExtractFromPath(path), read, ref errors);
            var progress = ActivePrefixRead.Progress(read, end, source.Length, source.CurrentLength);
            if (source.CurrentLength > source.Length && progress.Reason == "incomplete_tail")
                progress = progress with { Reason = "budget_paused" };
            var inserted = 0;
            if (read.NextOffset != offset)
            {
                var marker = new SourceContinuityMarker(ContinuityScope, path, read.NextOffset,
                    read.ContinuityFingerprint!, DateTimeOffset.UtcNow);
                inserted = await _repository.PublishQuotaHistoryChunkAsync(samples, marker, expected,
                    read.IsDiscardingOversizedLine, read.IsDiscardingNonTokenOversizedLine, token,
                    source);
                expected = marker;
            }
            else if (expected is not null)
                await source.VerifyAsync(offset, expected.Fingerprint, discard, token);
            if (source.CurrentLength > progress.Length)
                progress = progress with { Length = source.CurrentLength, Complete = false, Reason = "budget_paused" };
            lane.Record(file, progress, read.CompleteLines, expected, source.Identity);
            return new(progress.Complete && !lane.HasWork, end - offset, 1, inserted,
                errors, read.SkippedOversizedLines)
            {
                ObservedFiles = 1, CompletedFiles = progress.Complete ? 1 : 0,
                CommittedCompleteLines = read.CompleteLines, CanContinue = lane.CanContinue,
                CoveragePercent = lane.Snapshot(null).ScannedPercent ?? 0
            };
        }
        catch (HistoryCandidateChangedException) { return Stop("budget_paused"); }
        catch (InvalidDataException)
        {
            await _repository.InvalidateActiveSourceAsync(ContinuityScope, path, offset, expected, token);
            return Stop("invalidated");
        }
        catch (Exception error) when (SourcePathStatusRegistry.IsRecoverableSourceException(error))
        {
            _statuses.RecordFailure(ContinuityScope, path, "active_prefix", error);
            return Stop("source_unavailable");
        }
        catch
        {
            lane.Queue(path);
            throw;
        }
    }
}
