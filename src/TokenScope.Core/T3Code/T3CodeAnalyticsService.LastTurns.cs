using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using TokenScope.Core.Analytics;
using TokenScope.Core.Hosting;

namespace TokenScope.Core.T3Code;

public sealed partial class T3CodeAnalyticsService
{
    /// <summary>
    /// What the overview knew of T3, OpenCode and Antigravity, for the next start. The first reading after a start goes
    /// through a T3 database of many gigabytes which the PC does not have in its memory yet; on 2026-12-22 that took 80
    /// seconds. Until then DeepSeek and Google had no numbers and the overview a total without them.
    /// </summary>
    internal const string LastTurnsFile = "t3-turns-last.json.gz";

    private const int LastTurnsFormat = 1;
    private const long LastTurnsIntervalMilliseconds = 3_600_000;

    private static readonly JsonSerializerOptions LastTurnsJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        IgnoreReadOnlyProperties = true
    };

    private readonly object _lastTurnsGate = new();
    private (OverviewT3 Turns, AntigravityLedgerSnapshot Ag)? _lastTurnsWritten;
    private long? _lastTurnsWrittenAt;
    private bool _standsIn;
    private DateTimeOffset _standsInThrough;

    /// <summary>
    /// The last Google call that what stands in knows of, null once the sources have been read. The quota of Google is
    /// read anew within seconds of a start: what it lost after this moment has no calls beside it yet.
    /// </summary>
    internal DateTimeOffset? GoogleCallsThrough
    {
        get { lock (_overviewGate) return _standsIn ? _standsInThrough : null; }
    }

    /// <summary>Only this PC's own sources are kept. A spec that names its sources asks for it.</summary>
    internal bool KeepsLastTurns { get; init; }

    internal bool KeepsTurns => KeepsLastTurns || _fixture is null && _sourceRoots is null;

    // Only times, models, counters and the keys that keep a turn from being counted twice. OpenCode marks the turns by place.
    private sealed record LastTurns(int Format, OverviewTurn[] Turns, int[] OpenCodeTurns, DeepSeekReading[] OpenCode,
        string[] Covered, AntigravityStepUsage[] Steps);

    /// <summary>
    /// Publishes what the last run knew, unless this one has read its sources already. It is never called complete:
    /// what was used since then is missing until the first reading is done.
    /// </summary>
    internal void StandInLastTurns(string directory, ISnapshotRevisionTracker revisions)
    {
        if (!KeepsTurns || ReadLastTurns(Path.Combine(directory, LastTurnsFile)) is not { } last) return;
        lock (_overviewGate)
        {
            if (_overviewTurns is not null) return;
            revisions.Advance(SnapshotSource.T3, false);
            (_overviewTurns, _agSnapshot) = last;
            _standsIn = true;
            _standsInThrough = last.Turns.Turns.Where(turn => turn.Provider == "google" && turn.At.HasValue)
                .Select(turn => turn.At!.Value).Concat(last.Ag.Steps.Select(step => step.At))
                .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        }
    }

    /// <summary>
    /// Writes what the overview knows for the next start: when the program ends, and at most once an hour for the case
    /// that it cannot end in order.
    /// </summary>
    internal void KeepLastTurns(string directory, bool ending)
    {
        if (!KeepsTurns) return;
        OverviewT3 turns;
        AntigravityLedgerSnapshot ag;
        lock (_overviewGate)
        {
            // Never replace what is on the disk by less: what stands in came from there, and a source that could not be
            // read has nothing to say.
            if (_standsIn || _overviewTurns is not { Complete: true } current) return;
            if (current.OpenCode is { Complete: false, Rows.Length: 0 } && current.Turns.Any(turn => turn.OpenCode)) return;
            turns = current;
            ag = _agSnapshot;
        }

        lock (_lastTurnsGate)
        {
            if (_lastTurnsWritten is { } written && ReferenceEquals(written.Turns, turns) && ReferenceEquals(written.Ag, ag)) return;
            var now = MonotonicMilliseconds();
            if (!ending && _lastTurnsWrittenAt is { } before && now - before < LastTurnsIntervalMilliseconds) return;
            _lastTurnsWrittenAt = now;
            try
            {
                WriteLastTurns(Path.Combine(directory, LastTurnsFile), turns, ag.Steps);
                _lastTurnsWritten = (turns, ag);
            }
            catch (Exception)
            {
                // The next start is then slow again. Nothing that was counted is lost.
            }
        }
    }

    internal static void WriteLastTurns(string path, OverviewT3 turns, AntigravityStepUsage[] steps)
    {
        var next = path + ".tmp";
        using (var file = File.Create(next))
        using (var text = new GZipStream(file, CompressionLevel.Fastest))
        {
            JsonSerializer.Serialize(text, new LastTurns(LastTurnsFormat, turns.Turns,
                Enumerable.Range(0, turns.Turns.Length).Where(index => turns.Turns[index].OpenCode).ToArray(),
                turns.OpenCode.Rows, [.. turns.OpenCode.Covered], steps), LastTurnsJson);
        }
        File.Move(next, path, overwrite: true);
    }

    /// <summary>A file that is missing, damaged or of another format gives nothing.</summary>
    internal static (OverviewT3 Turns, AntigravityLedgerSnapshot Ag)? ReadLastTurns(string path)
    {
        LastTurns? last;
        try
        {
            using var file = File.OpenRead(path);
            using var text = new GZipStream(file, CompressionMode.Decompress);
            last = JsonSerializer.Deserialize<LastTurns>(text, LastTurnsJson);
        }
        catch (Exception)
        {
            // Whatever is wrong with the file, the overview goes on without it.
            return null;
        }

        if (last is not { Format: LastTurnsFormat, Turns: { } turns, OpenCodeTurns: { } marked, OpenCode: { } rows,
                Covered: { } covered, Steps: { } steps }
            || turns.Any(turn => turn is not { Provider: not null, Identity: not null })
            || rows.Any(row => row is not { Session: not null, Model: not null })
            || steps.Any(step => step.ConversationId is null)
            || marked.Any(index => index < 0 || index >= turns.Length)
            || covered.Contains(null!))
        {
            return null;
        }

        foreach (var index in marked) turns[index] = turns[index] with { OpenCode = true };
        return (new OverviewT3(turns, false) { OpenCode = new(rows, [.. covered], false) },
            AntigravityTranscriptLedger.Snapshot(steps, complete: false, fingerprint: 0));
    }
}
